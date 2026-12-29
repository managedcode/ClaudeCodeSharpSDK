# Feature: Microsoft.Extensions.AI Integration

Links:
Architecture: [docs/Architecture/Overview.md](../Architecture/Overview.md)
Modules: [ClaudeChatClient.cs](../../ClaudeCodeSharpSDK.Extensions.AI/ClaudeChatClient.cs), [ClaudeServiceCollectionExtensions.cs](../../ClaudeCodeSharpSDK.Extensions.AI/Extensions/ClaudeServiceCollectionExtensions.cs)
ADRs: [003-microsoft-extensions-ai-integration.md](../ADR/003-microsoft-extensions-ai-integration.md)

---

## Purpose

Enable `ManagedCode.ClaudeCodeSharpSDK` to participate as a first-class provider in the `Microsoft.Extensions.AI` ecosystem by implementing `IChatClient`, unlocking DI registration, middleware pipelines, and provider-agnostic consumer code.

---

## Scope

### In scope

- `IChatClient` implementation (`ClaudeChatClient`) adapting `ClaudeClient`/`ClaudeThread`
- Input mapping: `ChatMessage[]` -> single Claude prompt string
- Output mapping: `RunResult` -> `ChatResponse` with assistant text and `UsageDetails`
- Streaming: `ThreadEvent` -> `ChatResponseUpdate` mapping
- DI registration via `AddClaudeChatClient()` / `AddKeyedClaudeChatClient()`
- Claude-specific options via `ChatOptions.AdditionalProperties` with `claude:*` prefix

### Out of scope

- `IEmbeddingGenerator` (Claude Code CLI is not an embedding service)
- `IImageGenerator` (Claude Code CLI is not an image generator)
- Consumer-side `AITool` registration (Claude manages tools internally)
- Image/file prompt attachments in the current print-mode adapter

---

## Business Rules

- `ChatOptions.ModelId` maps to `ThreadOptions.Model`.
- `ChatOptions.ConversationId` triggers thread resume via `ResumeThread(id)`.
- Multiple `ChatMessage` entries are concatenated into a single prompt while preserving original message chronology (Claude Code CLI is single-prompt-per-turn).
- `DataContent` is rejected with `NotSupportedException` because current Claude print-mode support is text-only in this SDK.
- Nonempty `ChatOptions.Tools` and explicit non-Auto `ChatOptions.ToolMode` values fail with `NotSupportedException` before thread creation. The CLI owns its native tools internally; those controls are not MEAI `AITool` function calling.
- `GetService<ChatClientMetadata>()` currently returns provider name `"ClaudeCodeCLI"`.
- Streaming enables `--include-partial-messages` and maps root assistant `stream_event` text deltas immediately. Completed assistant snapshots contribute only the unstreamed suffix, so text is never repeated. Text blocks retain their native message identity: an assistant snapshot may arrive between blocks of that same message, so tool activity never closes the remaining text stream. Whitespace-only deltas are valid text. Nested-agent text and tool argument deltas are not rendered as assistant text. Native Claude `tool_use` blocks and `tool_result` blocks are surfaced as metadata-only `ChatResponseUpdate` values through the fixed `managedcode:activity` categories `claude_tool_use` and `claude_tool_result`; tool names, IDs, inputs, and outputs are not projected into MEAI updates.
- Once a streaming turn exposes a Claude thread ID, subsequent `ChatResponseUpdate` values keep that `ConversationId` so callers can resume the same session from streaming flows.
- Usage mapping preserves reported zero cached-token counts as `0`, not `null`.
- Turn failures (`TurnFailedEvent`) propagate as `InvalidOperationException`.
- `ChatOptions.AdditionalProperties` currently supports `claude:working_directory`, `claude:permission_mode`, `claude:allowed_tools`, `claude:disallowed_tools`, `claude:system_prompt`, `claude:append_system_prompt`, and `claude:max_budget_usd`.

---

## User Flows

### Primary flows

1. Basic chat completion
   - Actor: consumer code using `IChatClient`
   - Trigger: `client.GetResponseAsync([new ChatMessage(ChatRole.User, "prompt")])`
   - Steps: map messages -> create thread -> `RunAsync` -> map result
   - Result: `ChatResponse` with text, usage, and thread ID as `ConversationId`

2. Streaming
   - Trigger: `client.GetStreamingResponseAsync(messages)`
   - Steps: map messages -> create thread -> `RunStreamedAsync` -> stream events as `ChatResponseUpdate`
   - Result: `IAsyncEnumerable<ChatResponseUpdate>` with incremental content, usage, and resumable `ConversationId` once the thread starts

3. Multi-turn resume
   - Trigger: `client.GetResponseAsync(messages, new ChatOptions { ConversationId = "thread-123" })`
   - Steps: resume thread with ID -> `RunAsync` -> map result
   - Result: continuation in an existing Claude conversation

---

## Repository Layout

- `ClaudeCodeSharpSDK.Extensions.AI/ClaudeCodeSharpSDK.Extensions.AI.csproj`
  - `ManagedCode.ClaudeCodeSharpSDK.Extensions.AI` package
  - `IChatClient` adapter (`ClaudeChatClient`) and DI extensions
- `ClaudeCodeSharpSDK.Tests/MEAI`
  - mapper and DI coverage for the adapter inside the shared TUnit test project

### Major artifacts

- Adapter entry points: `ClaudeChatClient`, `ClaudeChatClientOptions`, `ClaudeServiceCollectionExtensions`
- Mapping layer: `ChatMessageMapper`, `ChatOptionsMapper`, `ChatResponseMapper`, `StreamingEventMapper`
- Docs: ADR `003` and this feature specification

---

## How to Obtain `IChatClient`

### Option 1: Direct construction

```csharp
using Microsoft.Extensions.AI;
using ManagedCode.ClaudeCodeSharpSDK.Extensions.AI;

IChatClient client = new ClaudeChatClient();
```

### Option 2: Standard DI registration

```csharp
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ManagedCode.ClaudeCodeSharpSDK.Extensions.AI.Extensions;

var services = new ServiceCollection();
services.AddClaudeChatClient();

using var provider = services.BuildServiceProvider();
var chatClient = provider.GetRequiredService<IChatClient>();
```

### Option 3: Keyed DI registration

```csharp
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ManagedCode.ClaudeCodeSharpSDK.Extensions.AI.Extensions;

var services = new ServiceCollection();
services.AddKeyedClaudeChatClient("claude-main");

using var provider = services.BuildServiceProvider();
var keyedClient = provider.GetRequiredKeyedService<IChatClient>("claude-main");
```

---

## Diagrams

```mermaid
flowchart LR
  Input["IEnumerable<ChatMessage>"]
  MsgMapper["ChatMessageMapper"]
  OptMapper["ChatOptionsMapper"]
  Thread["ClaudeThread.RunAsync"]
  RespMapper["ChatResponseMapper"]
  Output["ChatResponse"]

  Input --> MsgMapper
  MsgMapper --> Thread
  OptMapper --> Thread
  Thread --> RespMapper
  RespMapper --> Output
```

---

## Verification

### Test commands

- build: `dotnet build ManagedCode.ClaudeCodeSharpSDK.slnx -c Release -warnaserror`
- test: `dotnet test --solution ManagedCode.ClaudeCodeSharpSDK.slnx -c Release`
- format: `dotnet format ManagedCode.ClaudeCodeSharpSDK.slnx`

### Test mapping

- Mapper tests: [ClaudeCodeSharpSDK.Tests/MEAI](../../ClaudeCodeSharpSDK.Tests/MEAI)
- DI tests: [ClaudeServiceCollectionExtensionsTests.cs](../../ClaudeCodeSharpSDK.Tests/MEAI/ClaudeServiceCollectionExtensionsTests.cs)

---

## Definition of Done

Native provider failures stop producing response updates, but the adapter continues consuming and discarding later native events until the core CLI iterator completes naturally. Only then does it emit `CliExecutionFailureException` (an `InvalidOperationException` subtype), exposing the CLI exit code when present. `RootProcessExitConfirmed` means the SDK confirmed root-process exit and natural redirected-stream EOF; it does not attest to detached descendants or external effects. Cancellation or uncertain iterator cleanup propagates instead, so no confirmed-failure marker is emitted.

- `ClaudeChatClient` implements `IChatClient` with mapper coverage for the currently supported text-first adapter surface.
- DI extensions register the client correctly.
- All mapper and DI tests pass.
- ADR and feature docs stay aligned with the adapter surface.

## Standard MEAI request options

`ChatOptions.Instructions` is included before the supplied messages using the adapter’s existing system-message mapping in both response modes. Existing system and user messages retain their order. Model selection remains supported through `ModelId`. Explicit temperature, nucleus/top-k sampling, maximum output tokens, seed, penalties, stop sequences and non-text response formats are rejected before any native thread/process starts because this adapter does not implement those generation controls. The core typed `OutputSchema` API remains separate; arbitrary MEAI JSON schemas are not silently approximated.

## Native voice dictation

Use `ClaudeClient.GetVoiceLaunchCommand("uk")` to resolve the configured executable and literal arguments for an interactive terminal. The command keeps native slash commands enabled, disables tools and MCP servers, and supplies a session language. It starts without an initial prompt. The terminal owner supplies its working directory, environment, TTY and process lifetime. Do not pipe this command into print mode.

Use [Claude Code voice dictation](https://code.claude.com/docs/en/voice-dictation) with a signed-in Claude account and microphone permission. Hold Space and release to review. Use `GetVoiceLaunchCommand("uk", autoSubmit: true)` for tap mode. Tap Space once to start and again to send at least three words. Shorter prompts wait for Enter. Explicit `ClaudeOptions.Settings` such as trusted prompt hooks are preserved without mutating the caller’s object. Dictation streams microphone audio to Anthropic. Ctrl+G opens the draft in the configured external editor for review or transfer before submission. The print-mode chat adapter rejects audio data before running the CLI.
