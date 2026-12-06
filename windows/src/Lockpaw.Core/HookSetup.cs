using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Lockpaw;

public sealed record HookReport(int ExitCode, string Stdout, string Stderr);

public sealed class HookEnvironment
{
    public required string Home { get; init; }
    public required string ExePath { get; init; }
    public required string MarkerPath { get; init; }
    public IReadOnlyDictionary<string, string> Variables { get; init; } =
        new Dictionary<string, string>();

    public string ClaudeSettings =>
        Path.Combine(ConfigDir("CLAUDE_CONFIG_DIR", Path.Combine(Home, ".claude")), "settings.json");

    public string CodexDirectory => CodexConfig.Directory(Variables, Home);

    public string GeminiSettings => Path.Combine(Home, ".gemini", "settings.json");

    public string CursorHooks => Path.Combine(Home, ".cursor", "hooks.json");

    public string CopilotHooks =>
        Path.Combine(ConfigDir("COPILOT_HOME", Path.Combine(Home, ".copilot")), "hooks", "lockpaw.json");

    public string AiderConfig => Path.Combine(Home, ".aider.conf.yml");

    public string ShimPath => Path.Combine(Home, ".local", "bin", "lockpaw.cmd");

    private string ConfigDir(string variable, string fallback)
    {
        if (Variables.TryGetValue(variable, out var value) && !string.IsNullOrWhiteSpace(value))
            return CodexConfig.ExpandHome(value, Home);
        return fallback;
    }
}

public static class HookCommands
{
    public static string ForCmd(string exe, string agent, string? flag = null)
    {
        var command = QuoteCmd(exe) + " ping --agent " + agent;
        if (!string.IsNullOrEmpty(flag)) command += " " + flag;
        return command;
    }

    public static string ForPowerShell(string exe, string agent, string? flag = null)
    {
        var command = "& " + QuotePowerShell(exe) + " ping --agent " + agent;
        if (!string.IsNullOrEmpty(flag)) command += " " + flag;
        return command;
    }

    public static string[] ForArgv(string exe, string agent) => [exe, "ping", "--agent", agent];

    public static string QuoteCmd(string path)
    {
        if (path.IndexOfAny([' ', '\t', '"']) < 0) return path;
        return "\"" + path.Replace("\"", "\\\"") + "\"";
    }

    public static string QuotePowerShell(string path) => "'" + path.Replace("'", "''") + "'";

    public static string YamlSingle(string text) => "'" + text.Replace("'", "''") + "'";
}

/// Writes the same hook entries as the Mac app, at Windows paths, and saves a `.bak` first.
public static class HookSetup
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static HookReport InstallCli(HookEnvironment env)
    {
        try
        {
            var directory = Path.GetDirectoryName(env.ShimPath)!;
            Directory.CreateDirectory(directory);
            var exe = env.ExePath.Replace("\"", "\"\"");
            File.WriteAllText(env.ShimPath, "@echo off\r\n\"" + exe + "\" %*\r\n");
            return new HookReport(0, $"Linked lockpaw -> {env.ShimPath}\n", "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HookReport(1, "", "Could not create the lockpaw command: " + ex.Message + "\n");
        }
    }

    public static HookReport InstallHook(IReadOnlyList<string> args, HookEnvironment env)
    {
        if (args.Count == 0)
            return new HookReport(1, "", "Usage: lockpaw install-hook <claude|codex|gemini|cursor|copilot|aider> [--print]\n");

        var printOnly = args.Contains("--print");
        var presence = args.Contains("--presence");
        try
        {
            return args[0] switch
            {
                "claude" => InstallClaude(env, printOnly, presence),
                "codex" => InstallCodex(env, printOnly),
                "gemini" => InstallGemini(env, printOnly),
                "cursor" => InstallCursor(env, printOnly),
                "copilot" => InstallCopilot(env, printOnly),
                "aider" => InstallAider(env, printOnly),
                _ => new HookReport(1, "", $"Unknown tool '{args[0]}'. Use claude, codex, gemini, cursor, copilot, or aider.\n"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HookReport(1, "", "Could not write the hook config: " + ex.Message + "\n");
        }
    }

    private static HookReport InstallClaude(HookEnvironment env, bool printOnly, bool presence)
    {
        var path = env.ClaudeSettings;
        var command = HookCommands.ForCmd(env.ExePath, "claude");
        var events = new[] { "Notification", "Stop", "StopFailure" };
        var matchers = new Dictionary<string, string> { ["Notification"] = AgentHookConfig.ClaudeNotificationMatcher };
        var stdout = new StringBuilder();
        if (printOnly)
        {
            stdout.AppendLine(Snippet(path, events, command, matchers));
            if (presence) stdout.AppendLine(ClaudePresence.SettingsSnippet(env.MarkerPath));
            return new HookReport(0, stdout.ToString(), "");
        }

        var root = AgentHookConfig.MergingPingHook(ReadObject(path), events, command, matchers);
        if (presence)
        {
            var merged = ClaudePresence.MergingEnv(root, env.MarkerPath);
            root = merged.Root;
            switch (merged.Result)
            {
                case EnvMerge.Added:
                case EnvMerge.Upgraded:
                case EnvMerge.Unchanged:
                    stdout.AppendLine($"Claude's phone pushes now only come while you're away ({ClaudePresence.EnvironmentKey}).");
                    break;
                case EnvMerge.Foreign:
                    stdout.AppendLine($"⚠ {path} already sets {ClaudePresence.EnvironmentKey} (or its env isn't an object), so it was left untouched.");
                    stdout.AppendLine(ClaudePresence.SettingsSnippet(env.MarkerPath));
                    break;
            }
        }
        WriteObject(path, root, "Claude Code", stdout);
        return new HookReport(0, stdout.ToString(), "");
    }

    private static HookReport InstallCodex(HookEnvironment env, bool printOnly)
    {
        var notify = InstallCodexNotify(env, printOnly);
        var permission = InstallCodexPermission(env, printOnly);
        return new HookReport(
            notify.ExitCode != 0 ? notify.ExitCode : permission.ExitCode,
            notify.Stdout + permission.Stdout,
            notify.Stderr + permission.Stderr);
    }

    private static HookReport InstallCodexNotify(HookEnvironment env, bool printOnly)
    {
        var path = Path.Combine(env.CodexDirectory, "config.toml");
        var command = HookCommands.ForArgv(env.ExePath, "codex");
        var line = CodexConfig.NotifyLine(command);
        if (printOnly)
        {
            return new HookReport(0, $"Add to {path}, at the top level, before any [section]:\n\n  {line}\n", "");
        }

        var contents = File.Exists(path) ? File.ReadAllText(path) : "";
        switch (AgentHookConfig.MergingCodexNotify(contents, command))
        {
            case AgentHookConfig.CodexNotifyMerge.Unchanged:
                return new HookReport(0, "Codex config already routes notify through Lockpaw.\n", "");
            case AgentHookConfig.CodexNotifyMerge.Unreadable:
                return new HookReport(0,
                    $"⚠ Lockpaw did not change {path}.\nIts notify setting, or the file around it, is in a form Lockpaw can't safely edit.\nPut this line at the top level, before any [section]:\n\n  {line}\n",
                    "");
            case AgentHookConfig.CodexNotifyMerge.Added added:
                WriteText(path, added.Text);
                return new HookReport(0, $"Set notify in Codex config at {path}\nA backup is at {path}.bak when the file already existed.\n", "");
            case AgentHookConfig.CodexNotifyMerge.Upgraded upgraded:
                WriteText(path, upgraded.Text);
                return new HookReport(0, $"Set notify in Codex config at {path}\n", "");
            case AgentHookConfig.CodexNotifyMerge.Chained chained:
                WriteText(path, chained.Text);
                return new HookReport(0,
                    $"Set notify in Codex config at {path}\nnotify already ran another command. It still runs, right after Lockpaw's ping.\nThe previous file is at {path}.bak.\n",
                    "");
            default:
                return new HookReport(1, "", "Could not update Codex config.\n");
        }
    }

    private static HookReport InstallCodexPermission(HookEnvironment env, bool printOnly)
    {
        var path = Path.Combine(env.CodexDirectory, "hooks.json");
        var command = HookCommands.ForCmd(env.ExePath, "codex");
        var events = new[] { "PermissionRequest" };
        if (printOnly)
        {
            return new HookReport(0, Snippet(path, events, command, null) + "Then run /hooks in Codex and trust the Lockpaw hook.\n", "");
        }
        var fields = new Dictionary<string, JsonNode?> { ["timeout"] = JsonValue.Create(5) };
        var root = AgentHookConfig.MergingPingHook(ReadObject(path), events, command, hookFields: fields);
        var stdout = new StringBuilder();
        WriteObject(path, root, "Codex hooks", stdout);
        stdout.AppendLine("One more step: Codex skips new hooks until you trust them. Run /hooks in Codex and trust the Lockpaw PermissionRequest hook.");
        return new HookReport(0, stdout.ToString(), "");
    }

    private static HookReport InstallGemini(HookEnvironment env, bool printOnly)
    {
        var path = env.GeminiSettings;
        var command = HookCommands.ForCmd(env.ExePath, "gemini");
        var events = new[] { "Notification", "AfterAgent" };
        if (printOnly) return new HookReport(0, Snippet(path, events, command, null), "");
        var stdout = new StringBuilder();
        WriteObject(path, AgentHookConfig.MergingPingHook(ReadObject(path), events, command), "Gemini CLI", stdout);
        return new HookReport(0, stdout.ToString(), "");
    }

    private static HookReport InstallCursor(HookEnvironment env, bool printOnly)
    {
        var path = env.CursorHooks;
        var command = HookCommands.ForCmd(env.ExePath, "cursor", "--done");
        if (printOnly)
            return new HookReport(0, $"Add to {path}:\n\n  {{ \"version\": 1, \"hooks\": {{ \"stop\": [{{ \"command\": \"{command.Replace("\"", "\\\"")}\" }}] }} }}\n", "");
        var stdout = new StringBuilder();
        WriteObject(path, AgentHookConfig.MergingCursorStop(ReadObject(path), command), "Cursor", stdout);
        return new HookReport(0, stdout.ToString(), "");
    }

    private static HookReport InstallCopilot(HookEnvironment env, bool printOnly)
    {
        var path = env.CopilotHooks;
        var done = HookCommands.ForCmd(env.ExePath, "copilot", "--done");
        var waiting = HookCommands.ForCmd(env.ExePath, "copilot", "--waiting");
        var donePs = HookCommands.ForPowerShell(env.ExePath, "copilot", "--done");
        var waitingPs = HookCommands.ForPowerShell(env.ExePath, "copilot", "--waiting");
        if (printOnly)
            return new HookReport(0, $"Write {path} with agentStop -> {done}\nand notification -> {waiting}\n", "");

        JsonObject Hook(string cmd, string powershell) => new()
        {
            ["type"] = "command",
            ["command"] = cmd,
            ["powershell"] = powershell,
        };

        var root = new JsonObject
        {
            ["version"] = 1,
            ["hooks"] = new JsonObject
            {
                ["agentStop"] = new JsonArray(Hook(done, donePs)),
                ["notification"] = new JsonArray(Hook(waiting, waitingPs)),
            },
        };
        var stdout = new StringBuilder();
        WriteObject(path, root, "Copilot CLI", stdout);
        return new HookReport(0, stdout.ToString(), "");
    }

    private static HookReport InstallAider(HookEnvironment env, bool printOnly)
    {
        var path = env.AiderConfig;
        var enableLine = "notifications: true";
        var commandLine = "notifications-command: " + HookCommands.YamlSingle(HookCommands.ForCmd(env.ExePath, "aider", "--done"));
        if (printOnly) return new HookReport(0, $"Add to {path}:\n\n  {enableLine}\n  {commandLine}\n", "");

        var contents = File.Exists(path) ? File.ReadAllText(path) : "";
        var changed = false;
        var commandPattern = new Regex(@"(?m)^\s*notifications-command\s*:.*$");
        var commandMatch = commandPattern.Match(contents);
        if (commandMatch.Success)
        {
            if (!AgentHookConfig.IsLockpawPingCommand(commandMatch.Value))
            {
                return new HookReport(0,
                    $"⚠ {path} already defines notifications-command, so it was left untouched.\nTo route Aider through Lockpaw, set it to:\n  {commandLine}\n",
                    "");
            }
            if (commandMatch.Value != commandLine)
            {
                contents = commandPattern.Replace(contents, commandLine, 1);
                changed = true;
            }
        }
        else
        {
            if (contents.Length > 0 && !contents.EndsWith('\n')) contents += "\n";
            contents += commandLine + "\n";
            changed = true;
        }

        var enablePattern = new Regex(@"(?m)^\s*notifications\s*:.*$");
        var enableMatch = enablePattern.Match(contents);
        if (enableMatch.Success)
        {
            if (enableMatch.Value != enableLine)
            {
                contents = enablePattern.Replace(contents, enableLine, 1);
                changed = true;
            }
        }
        else
        {
            contents = contents.Replace(commandLine, enableLine + "\n" + commandLine);
            changed = true;
        }

        if (!changed) return new HookReport(0, "Aider config already routes notifications through Lockpaw.\n", "");
        WriteText(path, contents);
        return new HookReport(0, $"Updated Aider config at {path}\n", "");
    }

    private static string Snippet(string path, IReadOnlyList<string> events, string command, IReadOnlyDictionary<string, string>? matchers)
    {
        var escaped = command.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var lines = events.Select(ev =>
        {
            var matcher = matchers is not null && matchers.TryGetValue(ev, out var value) ? $"\"matcher\": \"{value}\", " : "";
            return $"    \"{ev}\": [{{ {matcher}\"hooks\": [{{ \"type\": \"command\", \"command\": \"{escaped}\" }}] }}]";
        });
        return $"Add to {path}:\n\n  \"hooks\": {{\n{string.Join(",\n", lines)}\n  }}\n";
    }

    private static JsonObject ReadObject(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static void WriteObject(string path, JsonObject obj, string label, StringBuilder stdout)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        Backup(path);
        File.WriteAllText(path, obj.ToJsonString(JsonOptions) + "\n");
        stdout.AppendLine($"Updated {label} config at {path}");
    }

    private static void WriteText(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        Backup(path);
        File.WriteAllText(path, contents);
    }

    private static void Backup(string path)
    {
        if (!File.Exists(path)) return;
        File.Copy(path, path + ".bak", overwrite: true);
    }
}
