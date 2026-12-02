## Description

This is a simple C# harness for testing the Claude API. It allows you to run a conversation with the model, including tool calls, and tracks usage statistics. It also compacts the context to stay within the model's context window. Besides tool calls, it can also run arbitrary commands and has a basic permission system where it asks the user if they allow a certain command to be executed. It should be able to run on both Powershell and Bash, but I haven't tested it on Bash.

## How to get it running

It's meant to run against a Claude Foundry deployment. Open `launchSettings.json` and provide API key, resource name and deployment name. You can get these from the Foundry portal.

## Next steps

### Fixes and hardening
* Handle cut-off tool JSON: catch `JsonException` and return an error `tool_result`
* Improve the compaction summary prompt (don't treat the harness instruction as a user preference)
* `/reset` should also clear `alwaysAllowed`
* Never offer "always allow" for `run_command`
* Ctrl+C cancels the current call or stream (`CancellationToken`) instead of killing the harness

### Tools
* `edit_file` tool (`old_string` → `new_string`, must match exactly once), much cheaper than rewriting whole files
* Show a real diff in the approval prompt when overwriting a file
* `search_files` / grep tool
* Run independent read-only tool calls in parallel

### Model features
* Handle thinking blocks (stream `thinking_delta` / `signature_delta`, echo them back unchanged)
* Check `stop_reason` properly (`end_turn`, `tool_use`, `max_tokens`, `refusal`)
* Token-based trimming (instead of message count) and a size check inside the tool loop

### Architecture
* Split `Program.cs` into classes: `Agent`, `ToolRegistry`, `Conversation`, `ApprovalGate`
* Settings in `appsettings.json` (deployment, budgets, max tokens, prices)
* Save and resume sessions (serialize history to disk)
* Write a transcript log of each session

### Platform
* Microsoft Entra ID auth instead of an API key
* OpenTelemetry tracing (`AddSource("com.anthropic.sdk.csharp*")`)
* OS-level sandbox for `run_command` (container or restricted user)

### Going further
* Connect MCP servers as tools (MCP C# SDK)
* Subagents: delegate a subtask to a fresh conversation and return only its result
* Compare with the `IChatClient` / Microsoft.Extensions.AI approach
