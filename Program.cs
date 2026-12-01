using Anthropic.Exceptions;
using Anthropic.Foundry;
using Anthropic.Models.Messages;
using ClaudeHarness;

const string SystemPrompt =
    "You are a coding assistant inside a C# console harness. You can inspect and modify the " +
    "user's project with tools. Look before you change: read files before overwriting them. " +
    "The user approves every write and command; if they deny one, respect their reason and adapt.";
const int MaxIterations = 10; // safety cap so a confused model can't loop forever (and burn money)

var deployment = Environment.GetEnvironmentVariable("CLAUDE_DEPLOYMENT")!;
var client = new AnthropicFoundryClient(DefaultAnthropicFoundryCredentials.FromEnv()!);
List<MessageParam> history = [];
HashSet<string> alwaysAllowed = [];
List<int> turnStarts = [];          // index in history where each user turn begins
const long ContextBudget = 20_000;  // deliberately low so you can see it happen
var usage = new UsageTracker();

Console.WriteLine($"Chatting with {deployment}. Commands: /reset, /stats, /tokens, /compact, /exit\n");

while (true)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.Write("<you> ");
    Console.ResetColor();

    var input = Console.ReadLine();
    if (input is null || input.Trim() == "/exit")
    {
        break;
    }
    if (string.IsNullOrWhiteSpace(input))
    {
        continue;
    }
    if (input.Trim() == "/reset")
    {
        history.Clear();
        Console.WriteLine("Conversation history cleared.");
        continue;
    }
    if (input.Trim() == "/stats")
    {
        usage.PrintStats();
        continue;
    }
    if (input.Trim() == "/tokens")
    {
        var count = await client.Messages.CountTokens(new MessageCountTokensParams
        {
            Model = deployment,
            System = SystemPrompt,
            Messages = history,
            Tools = [.. Tools.Definitions],
        });
        Console.WriteLine($"History would cost {count.InputTokens:N0} input tokens.\n");
        continue;
    }
    if (input.Trim() == "/compact")
    {
        await CompactHistory();
        continue;
    }
    if (usage.LastContextSize > ContextBudget)
    {
        await CompactHistory();
    }
    var checkpoint = history.Count;
    turnStarts.Add(checkpoint);
    history.Add(new UserMessageParam { Content = input });
    try
    {
        await RunAgentTurn();
    }
    catch (AnthropicApiException ex)
    {
        // Roll back the WHOLE turn: the user message plus every assistant/tool_result pair the loop added.
        history.RemoveRange(checkpoint, history.Count - checkpoint);
        turnStarts.RemoveAt(turnStarts.Count - 1);
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n[API error: {ex.Message}]");
        Console.ResetColor();
    }
}

async Task RunAgentTurn()
{
    for (var i = 0; i < MaxIterations; i++)
    {
        var response = await client.Messages.Create(new MessageCreateParams
        {
            Model = deployment,
            MaxTokens = 4096,
            System = SystemPrompt,
            Messages = history,
            Tools = [.. Tools.Definitions],
            CacheControl = new CacheControlEphemeral()
        });

        // 1) Echo Claude's turn into history EXACTLY — text AND tool_use blocks.
        List<ContentBlockParam> assistantBlocks = [];
        List<ToolUseBlock> toolCalls = [];

        foreach (var block in response.Content)
        {
            if (block.TryPickText(out var text))
            {
                Console.WriteLine($"claude> {text.Text}");
                assistantBlocks.Add(new TextBlockParam { Text = text.Text });
            }
            else if (block.TryPickToolUse(out var toolUse))
            {
                toolCalls.Add(toolUse);
                assistantBlocks.Add(new ToolUseBlockParam
                {
                    ID = toolUse.ID,
                    Name = toolUse.Name,
                    Input = toolUse.Input,
                });
            }
        }
        history.Add(new AssistantMessageParam { Content = assistantBlocks });

        Console.WriteLine($"   [stop: {response.StopReason}]");
        usage.Record(response.Usage);

        // 2) No tool calls → Claude is done with this turn.
        if (toolCalls.Count == 0) { Console.WriteLine(); return; }

        // 3) Run every requested tool; send ALL results back in ONE user turn.
        List<ContentBlockParam> results = [];
        foreach (var call in toolCalls)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"   ⚙ {call.Name}({string.Join(", ", call.Input.Select(kv => $"{kv.Key}={kv.Value}"))})");
            Console.ResetColor();
            string output;
            bool isError;
            var (approved, reason) = Approve(call);
            if (approved)
            {
                (output, isError) = Tools.Execute(call.Name, call.Input);
            }
            else
            {
                output = "User denied this action." + (string.IsNullOrWhiteSpace(reason) ? "" : $" Reason: {reason}");
                isError = true;
                Console.WriteLine("   ✗ denied");
            }
            results.Add(new ToolResultBlockParam
            {
                ToolUseID = call.ID,   // must match the tool_use id
                Content = output,
                IsError = isError,
            });
        }
        history.Add(new UserMessageParam { Content = results });
        // loop → Claude sees the results and continues
    }

    Console.WriteLine($"[stopped after {MaxIterations} iterations]\n");
}

(bool Approved, string? Reason) Approve(ToolUseBlock call)
{
    if (!Tools.NeedsApproval.Contains(call.Name) || alwaysAllowed.Contains(call.Name))
        return (true, null);

    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"\n   ⚠ Claude wants to run {call.Name}:");
    Console.ResetColor();

    if (call.Name == "write_file")
    {
        var path = call.Input["path"].GetString();
        var content = call.Input["content"].GetString() ?? "";
        var lines = content.Split('\n');
        Console.WriteLine($"     path: {path}  ({lines.Length} lines)");
        foreach (var line in lines.Take(15)) Console.WriteLine($"     │ {line}");
        if (lines.Length > 15) Console.WriteLine($"     │ … {lines.Length - 15} more lines");
    }
    else if (call.Name == "run_command")
    {
        Console.WriteLine($"     $ {call.Input["command"].GetString()}");
    }

    while (true)
    {
        Console.Write("   Allow? [y]es / [n]o / [a]lways for this tool: ");
        var answer = (Console.ReadLine() ?? "n").Trim().ToLowerInvariant();
        switch (answer)
        {
            case "y": return (true, null);
            case "a": alwaysAllowed.Add(call.Name); return (true, null);
            case "n":
                Console.Write("   Reason for Claude (optional): ");
                return (false, Console.ReadLine());
        }
    }
}

void TrimHistory()
{
    // First turn start at or past the midpoint = drop roughly the older half.
    var cut = turnStarts.FirstOrDefault(i => i >= history.Count / 2);
    if (cut <= 0) return;             // nothing safe to cut (e.g. one huge turn)

    history.RemoveRange(0, cut);
    turnStarts = turnStarts.Where(i => i >= cut).Select(i => i - cut).ToList();

    Console.ForegroundColor = ConsoleColor.Magenta;
    Console.WriteLine($"   [trimmed {cut} messages; history now {history.Count}]");
    Console.ResetColor();
}

async Task CompactHistory()
{
    var cut = turnStarts.FirstOrDefault(i => i >= history.Count / 2);
    if (cut <= 0) return;

    // Old part + a request to summarize it. (history[cut-1] is the end of a turn, so a user message fits next.)
    List<MessageParam> toSummarize = [.. history.Take(cut)];
    toSummarize.Add(new UserMessageParam
    {
        Content =
        "Summarize our conversation so far for your own future reference. Do not call any tools. " +
        "Keep: my goals and preferences, decisions made, files read or changed (with key facts about them), " +
        "commands run and their outcomes, and any unfinished tasks. Be concise but specific."
    });

    var response = await client.Messages.Create(new MessageCreateParams
    {
        Model = deployment,
        MaxTokens = 2048,
        System = SystemPrompt,
        Messages = toSummarize,
        Tools = [.. Tools.Definitions],          // same prefix → cache hit
        CacheControl = new CacheControlEphemeral(),
    });
    usage.Record(response.Usage);

    var summary = string.Join("\n", response.Content
        .Select(b => b.TryPickText(out var t) ? t.Text : null)
        .Where(t => t is not null));

    history.RemoveRange(0, cut);
    history.InsertRange(0,
    [
        new UserMessageParam { Content = $"[Summary of our earlier conversation]\n{summary}" },
        new AssistantMessageParam { Content = "Understood. I'll continue from that summary." },
    ]);
    // Shift turn indexes: removed `cut`, inserted 2. The summary pair is a valid cut point too.
    turnStarts = [0, .. turnStarts.Where(i => i >= cut).Select(i => i - cut + 2)];

    Console.ForegroundColor = ConsoleColor.Magenta;
    Console.WriteLine($"   [compacted {cut} messages into a summary]\n   {summary.Replace("\n", "\n   ")}\n");
    Console.ResetColor();
}
