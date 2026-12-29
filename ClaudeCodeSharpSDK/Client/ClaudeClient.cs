using ManagedCode.ClaudeCodeSharpSDK.Configuration;
using ManagedCode.ClaudeCodeSharpSDK.Execution;
using ManagedCode.ClaudeCodeSharpSDK.Internal;
using ManagedCode.ClaudeCodeSharpSDK.Models;

namespace ManagedCode.ClaudeCodeSharpSDK.Client;

public sealed class ClaudeClient : IDisposable
{
    private const string ClientNotConnectedMessagePrefix = "Client not connected. Call ";
    private const string ClientNotConnectedMessageSuffix = " first.";

    private readonly ClaudeOptions _options;
    private readonly bool _autoStart;
    private readonly ConnectionState _connectionState;

    public ClaudeClient(ClaudeClientOptions? options = null)
        : this(options, null)
    {
    }

    public ClaudeClient(ClaudeOptions options)
        : this(CreateClientOptions(options), null)
    {
    }

    internal ClaudeClient(ClaudeClientOptions? options, ClaudeExec? exec)
    {
        var resolvedOptions = options ?? new ClaudeClientOptions();
        _options = resolvedOptions.ClaudeOptions ?? new ClaudeOptions();
        _autoStart = resolvedOptions.AutoStart;
        _connectionState = new ConnectionState(exec);
    }

    public ClaudeClientState State => _connectionState.GetSnapshot();

    /// <summary>Starts native sign-in and returns when instructions or cached-credential success are available.</summary>
    /// <remarks>The returned session owns its process independently of this client. Dispose it after use.</remarks>
    public Task<CliLoginSession> BeginLoginAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(State == ClaudeClientState.Disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var launchCommand = GetCliLaunchCommand();
        var exec = CreateExec();
        return CliLoginSession.StartAsync(launchCommand, exec.BuildEnvironment(_options.BaseUrl, _options.ApiKey),
            _options.Settings, _options.ProcessTerminationTimeout, _options.MaximumProcessOutputCharacters, cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _connectionState.Start(CreateExec);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _connectionState.Stop();
        return Task.CompletedTask;
    }

    public ClaudeThread StartThread(ThreadOptions? options = null)
    {
        var exec = GetOrCreateExec();
        return new ClaudeThread(exec, _options, options ?? new ThreadOptions());
    }

    public ClaudeThread ResumeThread(string id, ThreadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var exec = GetOrCreateExec();
        return new ClaudeThread(exec, _options, options ?? new ThreadOptions(), id);
    }

    public ClaudeCliMetadata GetCliMetadata()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.CliMetadataMaximumFileCharacters);
        var exec = CreateExec();
        return ClaudeCliMetadataReader.Read(exec.GetCliLaunchCommand(), exec.BuildEnvironment(_options.BaseUrl, _options.ApiKey),
            _options.InheritEnvironmentVariables, _options.CliMetadataProbeTimeout,
            _options.CliMetadataMaximumOutputCharacters, _options.CliMetadataMaximumFileCharacters,
            _options.CliMetadataProbeLeaseTimeout);
    }

    /// <summary>Builds a restricted interactive Claude Code command for native microphone dictation.</summary>
    /// <remarks>Run in a foreground terminal. Hold mode waits for review. In tap mode the CLI
    /// submits eligible utterances on the second tap. Explicit settings such as hooks are preserved.</remarks>
    public CliLaunchCommand GetVoiceLaunchCommand(string language, bool autoSubmit = false)
    {
        ObjectDisposedException.ThrowIf(State == ClaudeClientState.Disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        if (language.Length > 35 || !char.IsAsciiLetter(language[0]) ||
            language.Any(static ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-'))
        {
            throw new ArgumentException("Expected a language tag such as uk or en-US.", nameof(language));
        }

        var command = GetCliLaunchCommand();
        var settings = _options.Settings?.DeepClone().AsObject() ?? new System.Text.Json.Nodes.JsonObject();
        settings["language"] = language;
        settings["voice"] = new System.Text.Json.Nodes.JsonObject
        {
            ["enabled"] = true,
            ["mode"] = autoSubmit ? "tap" : "hold",
            ["autoSubmit"] = autoSubmit,
        };
        return command with
        {
            PrefixArguments = [.. command.PrefixArguments, "--restricted", "--strict-mcp-config",
                "--tools=", "--permission-mode", "dontAsk", "--settings", settings.ToJsonString()],
        };
    }

    public CliLaunchCommand GetCliLaunchCommand() => CreateExec().GetCliLaunchCommand();

    /// <summary>Installs or updates Claude Code in its SDK-owned isolated root at the exact compatibility target.</summary>
    public IAsyncEnumerable<CliInstallationUpdate> InstallOrUpdateCliAsync(
        CliInstallationOptions installationOptions,
        CancellationToken cancellationToken = default) =>
        ClaudeCliInstallation.InstallOrUpdateAsync(installationOptions,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), cancellationToken);

    public ClaudeCliUpdateStatus GetCliUpdateStatus()
    {
        var exec = CreateExec();
        return ClaudeCliMetadataReader.ReadUpdateStatus(exec.GetCliLaunchCommand(),
            exec.BuildEnvironment(_options.BaseUrl, _options.ApiKey), _options.InheritEnvironmentVariables,
            _options.CliMetadataProbeTimeout, _options.CliMetadataMaximumOutputCharacters,
            _options.CliMetadataProbeLeaseTimeout);
    }

    public void Dispose() => _connectionState.Dispose();

    private ClaudeExec GetOrCreateExec() => _connectionState.GetOrCreate(_autoStart, CreateExec);

    private ClaudeExec CreateExec()
    {
        return new ClaudeExec(
            processRunner: null,
            inheritEnvironmentVariables: _options.InheritEnvironmentVariables,
            processTerminationTimeout: _options.ProcessTerminationTimeout,
            maximumProcessOutputCharacters: _options.MaximumProcessOutputCharacters,
            cliMetadataMaximumFileCharacters: _options.CliMetadataMaximumFileCharacters,
            executablePath: _options.ClaudeExecutablePath,
            environmentOverride: _options.EnvironmentVariables,
            baseSettings: _options.Settings,
            logger: _options.Logger,
            launchCommand: _options.LaunchCommand);
    }

    private static ClaudeClientOptions CreateClientOptions(ClaudeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new ClaudeClientOptions
        {
            ClaudeOptions = options,
            AutoStart = true,
        };
    }

    private sealed class ConnectionState
    {
        private readonly Lock _gate = new();
        private ClaudeExec? _exec;
        private bool _disposed;

        internal ConnectionState(ClaudeExec? exec)
        {
            _exec = exec;
        }

        internal ClaudeClientState GetSnapshot()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return ClaudeClientState.Disposed;
                }

                return _exec is null
                    ? ClaudeClientState.Disconnected
                    : ClaudeClientState.Connected;
            }
        }

        internal void Start(Func<ClaudeExec> execFactory)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                _exec ??= execFactory();
            }
        }

        internal void Stop()
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                _exec = null;
            }
        }

        internal ClaudeExec GetOrCreate(bool autoStart, Func<ClaudeExec> execFactory)
        {
            lock (_gate)
            {
                ThrowIfDisposed();

                if (_exec is not null)
                {
                    return _exec;
                }

                if (!autoStart)
                {
                    throw new InvalidOperationException(
                        string.Concat(ClientNotConnectedMessagePrefix, nameof(StartAsync), ClientNotConnectedMessageSuffix));
                }

                _exec = execFactory();
                return _exec;
            }
        }

        internal void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _exec = null;
                _disposed = true;
            }
        }

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, nameof(ClaudeClient));
    }
}
