using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json;
using Anthropic.Models.Messages;

public static class Tools
{
    // Everything is confined to this folder.
    static readonly string Root = Path.GetFullPath(
        Environment.GetEnvironmentVariable("HARNESS_ROOT") ?? Directory.GetCurrentDirectory());

    static JsonElement Schema(object o) => JsonSerializer.SerializeToElement(o);

    public static readonly HashSet<string> NeedsApproval = ["write_file", "run_command"];

    public static readonly List<Tool> Definitions =
    [
        new Tool
        {
            Name = "list_directory",
            Description = "List files and folders in a directory, relative to the project root. Use '.' for the root.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["path"] = Schema(new { type = "string", description = "Relative directory path" }),
                },
                Required = ["path"],
            },
        },
        new Tool
        {
            Name = "read_file",
            Description = "Read a UTF-8 text file, relative to the project root. Returns at most 20,000 characters.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["path"] = Schema(new { type = "string", description = "Relative file path" }),
                },
                Required = ["path"],
            },
        },
        new Tool
        {
            Name = "get_time",
            Description = "Get the current local date and time.",
            InputSchema = new() { Properties = new Dictionary<string, JsonElement>() },
        },
        new Tool
        {
            Name = "write_file",
            Description = "Create or overwrite a UTF-8 text file, relative to the project root. " +
                  "Always write the COMPLETE file content. Parent folders are created automatically.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>()
                {
                    ["path"] = Schema(new { type = "string", description = "Relative file path" }),
                    ["content"] = Schema(new { type = "string", description = "Full file content" })
                },
                Required = [ "path", "content" ]
            },
        },
        new Tool
        {
            Name = "run_command",
            Description = "Run a shell command in the project root (cmd on Windows, bash elsewhere). " +
                  "Returns exit code, stdout and stderr. 60 second timeout. Not interactive — " +
                  "never run commands that wait for input.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>()
                {
                    ["command"] = Schema(new { type = "string", description = "The command line to run" })
                },
                Required = ["command"]
            }
        }

    ];

    public static (string Output, bool IsError) Execute(string name, IReadOnlyDictionary<string, JsonElement> input)
    {
        try
        {
            return name switch
            {
                "list_directory" => (ListDirectory(Arg(input, "path")), false),
                "read_file" => (ReadFile(Arg(input, "path")), false),
                "get_time" => (DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"), false),
                "write_file" => (Writefile(Arg(input, "path"), Arg(input, "content")), false),
                "run_command" => RunCommand(Arg(input, "command")),
                _ => ($"Unknown tool: {name}", true),
            };
        }
        catch (Exception ex)
        {
            // Errors go BACK TO CLAUDE, not to the console — it can recover (try another path, etc.).
            return ($"{ex.GetType().Name}: {ex.Message}", true);
        }
    }

    static string Arg(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        input.TryGetValue(key, out var v) ? v.GetString() ?? "" : throw new ArgumentException($"Missing '{key}'");

    // Sandbox: resolve the path and refuse anything outside Root (blocks "../../etc/passwd").
    static string Resolve(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Root, relative));
        if (!full.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Path is outside the project root.");
        return full;
    }

    static string ListDirectory(string path)
    {
        var dir = Resolve(path);
        var dirs = Directory.GetDirectories(dir).Select(d => Path.GetFileName(d) + "/");
        var files = Directory.GetFiles(dir).Select(Path.GetFileName);
        return string.Join("\n", dirs.Concat(files!));
    }

    static string ReadFile(string path)
    {
        var text = File.ReadAllText(Resolve(path));
        return text.Length > 20_000 ? text[..20_000] + "\n…[truncated]" : text;
    }

    static string Writefile(string path, string content)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var existed = File.Exists(full);
        File.WriteAllText(full, content);
        return $"{(existed ? "Overwrote" : "Created")} {path} ({content.Length} chars).";
    }

    static (string, bool) RunCommand(string command)
    {
        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo(isWindows ? "cmd.exe" : "/bin/bash")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // So a command waiting for input gets EOF instead of hanging.
            UseShellExecute = false
        };
        psi.ArgumentList.Add(isWindows ? "/c" : "-c");
        psi.ArgumentList.Add(command);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();

        // Read both streams concurrently — reading one then the other can deadlock on big output.
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            p.Kill(entireProcessTree: true);
            return ("Command timed out after 60 seconds and was killed.", true);
        }

        var output = $"exit code: {p.ExitCode}\n--- stdout ---\n{stdoutTask.Result}\n--- stderr ---\n{stderrTask.Result}";
        if (output.Length > 20_000) output = output[..20_000] + "\n…[truncated]";
        return (output, p.ExitCode != 0);   // non-zero exit → flagged as error so Claude notices
    }
}