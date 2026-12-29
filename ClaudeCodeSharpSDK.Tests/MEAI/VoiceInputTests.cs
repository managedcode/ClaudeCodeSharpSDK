using System.Text.Json;
using ManagedCode.ClaudeCodeSharpSDK.Client;
using ManagedCode.ClaudeCodeSharpSDK.Configuration;
using ManagedCode.ClaudeCodeSharpSDK.Extensions.AI.Internal;
using Microsoft.Extensions.AI;

namespace ManagedCode.ClaudeCodeSharpSDK.Extensions.AI.Tests;

public sealed class VoiceInputTests
{
    [Test]
    public async Task NativeVoicePreservesTheLauncherAndHasNoPrompt()
    {
        var native = new ClaudeOptions().GetCliLaunchCommand();
        using var client = new ClaudeClient(new ClaudeOptions { LaunchCommand = native });
        var voice = client.GetVoiceLaunchCommand("uk");
        await Assert.That(voice.ExecutablePath).IsEqualTo(native.ExecutablePath);
        var args = voice.PrefixArguments;
        await Assert.That(args.Take(native.PrefixArguments.Length).SequenceEqual(native.PrefixArguments)).IsTrue();
        await Assert.That(args.Contains("--print")).IsFalse();
        await Assert.That(args.Contains("--restricted")).IsTrue();
        await Assert.That(args.Contains("--tools=")).IsTrue();
        await Assert.That(args.Contains("--strict-mcp-config")).IsTrue();
        await Assert.That(args[^2]).IsEqualTo("--settings");
        using var settings = JsonDocument.Parse(args[^1]);
        await Assert.That(settings.RootElement.GetProperty("language").GetString()).IsEqualTo("uk");
        var voiceSettings = settings.RootElement.GetProperty("voice");
        await Assert.That(voiceSettings.GetProperty("mode").GetString()).IsEqualTo("hold");
        await Assert.That(voiceSettings.GetProperty("autoSubmit").GetBoolean()).IsFalse();
        await Assert.That(() => client.GetVoiceLaunchCommand("uk --print")).ThrowsException();
    }

    [Test]
    public async Task AutomaticVoiceEnablesNativeTapWithoutChangingCallerSettings()
    {
        var settings = new System.Text.Json.Nodes.JsonObject { ["hooks"] = new System.Text.Json.Nodes.JsonObject() };
        using var client = new ClaudeClient(new ClaudeOptions { Settings = settings });
        var command = client.GetVoiceLaunchCommand("uk", autoSubmit: true);
        using var json = JsonDocument.Parse(command.PrefixArguments[^1]);
        var voice = json.RootElement.GetProperty("voice");
        await Assert.That(voice.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(voice.GetProperty("mode").GetString()).IsEqualTo("tap");
        await Assert.That(voice.GetProperty("autoSubmit").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.TryGetProperty("hooks", out _)).IsTrue();
        await Assert.That(settings.ContainsKey("voice")).IsFalse();
    }

    [Test]
    public async Task MixedAudioDirectsTheUserToInteractiveDictationBeforePrint()
    {
        var input = new ChatMessage(ChatRole.User, [new TextContent("private"), new DataContent(new byte[] { 1, 2 }, "audio/wav")]);
        var failure = await Assert.That(() => ChatMessageMapper.ToClaudeInput([input])).ThrowsException();
        await Assert.That(failure).IsTypeOf<NotSupportedException>();
        await Assert.That(failure!.Message).Contains("/voice hold");
    }
}
