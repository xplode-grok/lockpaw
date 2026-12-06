using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Xunit;

namespace Lockpaw.Tests;

public class HookConfigTests
{
    private const string Command = "\"$HOME/.local/bin/lockpaw\" ping";
    private static readonly Dictionary<string, string> Matchers = new()
    {
        ["Notification"] = "permission_prompt|agent_completed",
    };

    private static JsonObject Merged(JsonObject root) =>
        AgentHookConfig.MergingPingHook(root, ["Notification", "Stop"], Command, Matchers);

    private static JsonArray Groups(JsonObject root, string ev) =>
        (JsonArray?)root["hooks"]?[ev] ?? new JsonArray();

    private static string[] Commands(JsonNode? group) =>
        ((JsonArray?)group?["hooks"] ?? new JsonArray())
        .Select(hook => hook?["command"]?.GetValue<string>() ?? "")
        .ToArray();

    [Fact]
    public void EmptyConfig_getsOneGroupPerEvent_matcherOnlyWhereGiven()
    {
        var result = Merged(new JsonObject());
        var notification = Groups(result, "Notification");
        Assert.Single(notification);
        Assert.Equal([Command], Commands(notification[0]));
        Assert.Equal("permission_prompt|agent_completed", notification[0]!["matcher"]!.GetValue<string>());

        var stop = Groups(result, "Stop");
        Assert.Single(stop);
        Assert.Equal([Command], Commands(stop[0]));
        Assert.Null(stop[0]!["matcher"]);
    }

    [Fact]
    public void OlderLockpawHook_isUpgradedInPlace_andGainsTheMatcher()
    {
        var old = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["Notification"] = new JsonArray(new JsonObject
                {
                    ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "lockpaw ping" }),
                }),
            },
        };
        var notification = Groups(Merged(old), "Notification");
        Assert.Single(notification);
        Assert.Equal([Command], Commands(notification[0]));
        Assert.Equal("permission_prompt|agent_completed", notification[0]!["matcher"]!.GetValue<string>());
    }

    [Fact]
    public void ForeignGroups_areLeftUntouched()
    {
        var foreign = new JsonObject
        {
            ["matcher"] = "auth_success",
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "say hi" }),
        };
        var root = new JsonObject
        {
            ["hooks"] = new JsonObject { ["Notification"] = new JsonArray(foreign) },
        };
        var notification = Groups(Merged(root), "Notification");
        Assert.Equal(2, notification.Count);
        Assert.Equal("auth_success", notification[0]!["matcher"]!.GetValue<string>());
        Assert.Equal(["say hi"], Commands(notification[0]));
        Assert.Equal([Command], Commands(notification[1]));
    }

    [Fact]
    public void LockpawHookSharingAGroup_isUpgradedButTheGroupKeepsItsMatcher()
    {
        var shared = new JsonObject
        {
            ["hooks"] = new JsonArray(
                new JsonObject { ["type"] = "command", ["command"] = "say hi" },
                new JsonObject { ["type"] = "command", ["command"] = "lockpaw ping" }),
        };
        var root = new JsonObject
        {
            ["hooks"] = new JsonObject { ["Notification"] = new JsonArray(shared) },
        };
        var notification = Groups(Merged(root), "Notification");
        Assert.Single(notification);
        Assert.Equal(["say hi", Command], Commands(notification[0]));
        Assert.Null(notification[0]!["matcher"]);
    }

    [Fact]
    public void MergingTwice_changesNothing_andUnrelatedSettingsSurvive()
    {
        var once = Merged(new JsonObject());
        var twice = Merged(once);
        Assert.Equal(once.ToJsonString(), twice.ToJsonString());

        var result = Merged(new JsonObject
        {
            ["model"] = "opus",
            ["hooks"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray(new JsonObject { ["hooks"] = new JsonArray() }),
            },
        });
        Assert.Equal("opus", result["model"]!.GetValue<string>());
        Assert.Single(Groups(result, "PreToolUse"));
    }

    [Fact]
    public void IsLockpawPingCommand_andHookFields_andClaudeMatcher()
    {
        Assert.True(AgentHookConfig.IsLockpawPingCommand("lockpaw ping"));
        Assert.True(AgentHookConfig.IsLockpawPingCommand(Command));
        Assert.True(AgentHookConfig.IsLockpawPingCommand(@"C:\Tools\lockpaw.exe ping --agent claude"));
        Assert.False(AgentHookConfig.IsLockpawPingCommand("lockpaw install-cli"));
        Assert.False(AgentHookConfig.IsLockpawPingCommand("say hi"));

        var fields = new Dictionary<string, JsonNode?> { ["timeout"] = JsonValue.Create(5) };
        var fresh = AgentHookConfig.MergingPingHook(new JsonObject(), ["PermissionRequest"], Command, hookFields: fields);
        Assert.Equal(5, Groups(fresh, "PermissionRequest")[0]!["hooks"]![0]!["timeout"]!.GetValue<int>());

        var types = AgentHookConfig.ClaudeNotificationMatcher.Split('|');
        Assert.Contains("idle_prompt", types);
        Assert.Contains("permission_prompt", types);
        Assert.DoesNotContain("auth_success", types);
    }

    [Fact]
    public void CursorStop_upgradesInPlace()
    {
        var root = new JsonObject
        {
            ["version"] = 1,
            ["hooks"] = new JsonObject
            {
                ["stop"] = new JsonArray(new JsonObject { ["command"] = "lockpaw ping --agent cursor --done" }),
                ["beforeSubmit"] = new JsonArray(new JsonObject { ["command"] = "echo hi" }),
            },
        };
        var merged = AgentHookConfig.MergingCursorStop(root, @"C:\lp\lockpaw.exe ping --agent cursor --done");
        Assert.Equal(@"C:\lp\lockpaw.exe ping --agent cursor --done", merged["hooks"]!["stop"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("echo hi", merged["hooks"]!["beforeSubmit"]![0]!["command"]!.GetValue<string>());
        Assert.Single((JsonArray)merged["hooks"]!["stop"]!);
    }

    private static readonly string[] LockpawArgv = ["/Users/me/.local/bin/lockpaw", "ping", "--agent", "codex"];
    private static readonly string Notify = CodexConfig.NotifyLine(LockpawArgv);

    private static AgentHookConfig.CodexNotifyMerge Merge(string config) =>
        AgentHookConfig.MergingCodexNotify(config, LockpawArgv);

    [Fact]
    public void CodexNotifyLine_andPlacement()
    {
        Assert.Equal("notify = [\"/Users/me/.local/bin/lockpaw\", \"ping\", \"--agent\", \"codex\"]", Notify);
        Assert.Equal("\"say \\\"done\\\" \\\\ now\"", CodexConfig.Quoted("say \"done\" \\ now"));

        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Added($"model = \"gpt-5\"\n{Notify}\n\n[mcp_servers.github]\ncommand = \"gh\"\n"),
            Merge("model = \"gpt-5\"\n\n[mcp_servers.github]\ncommand = \"gh\"\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Added($"model = \"x\"\n{Notify}\n"), Merge("model = \"x\""));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Added(Notify + "\n"), Merge(""));

        var starts = Merge("[profiles.work]\nmodel = \"o3\"\n");
        var added = Assert.IsType<AgentHookConfig.CodexNotifyMerge.Added>(starts);
        Assert.StartsWith(Notify + "\n\n[profiles.work]", added.Text);

        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Added($"# Codex\nmodel = \"o3\" # fast\n{Notify}\n\n# MCP servers\n[mcp_servers.x]\ncommand = \"x\"\n"),
            Merge("# Codex\nmodel = \"o3\" # fast\n# MCP servers\n[mcp_servers.x]\ncommand = \"x\"\n"));
    }

    [Fact]
    public void CodexNotify_ignoresTables_brackets_andEmpty()
    {
        var inside = Merge("[profiles.work]\nnotify = [\"other\"]\n");
        var added = Assert.IsType<AgentHookConfig.CodexNotifyMerge.Added>(inside);
        Assert.StartsWith(Notify, added.Text);
        Assert.EndsWith("[profiles.work]\nnotify = [\"other\"]\n", added.Text);

        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Added("sandbox = [\n  \"a\",\n  \"[b]\",\n]\nmodel = \"[x]\"\n" + Notify + "\n\n[tui]\n"),
            Merge("sandbox = [\n  \"a\",\n  \"[b]\",\n]\nmodel = \"[x]\"\n[tui]\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Added(Notify + "\n[tui]\n"), Merge("notify = []\n[tui]\n"));
    }

    [Fact]
    public void CodexNotify_upgradesLockpaw_andChainsForeign()
    {
        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Upgraded(Notify + "\n[tui]\nnotifications = true\n"),
            Merge("notify = [\"/x/lockpaw\", \"ping\"]\n[tui]\nnotifications = true\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unchanged(), Merge(Notify + "\n"));
        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Unchanged(),
            Merge("notify = [\n  '/Users/me/.local/bin/lockpaw', # Lockpaw\n  \"ping\", \"--agent\", \"codex\",\n]\n"));

        var chainedLine = CodexConfig.NotifyLine(LockpawArgv.Concat(["--", "terminal-notifier", "-title", "Codex"]).ToArray());
        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Upgraded(chainedLine + "\n"),
            Merge("notify = [\"/x/lockpaw\", \"ping\", \"--\", \"terminal-notifier\", \"-title\", \"Codex\"]\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unchanged(), Merge(chainedLine + "\n"));

        var expected = CodexConfig.NotifyLine(LockpawArgv.Concat(["--", "python3", "/Users/me/notify.py"]).ToArray());
        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Chained(
                $"model = \"o3\"\n{expected}\n\n[tui]\n",
                ImmutableArray.Create("python3", "/Users/me/notify.py")),
            Merge("model = \"o3\"\nnotify = [\"python3\", \"/Users/me/notify.py\"]\n\n[tui]\n"));
        var once = Assert.IsType<AgentHookConfig.CodexNotifyMerge.Chained>(
            Merge("model = \"o3\"\nnotify = [\"python3\", \"/Users/me/notify.py\"]\n\n[tui]\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unchanged(), Merge(once.Text));
    }

    [Fact]
    public void CodexNotify_escapes_unreadable_andPreservesTheRest()
    {
        var config = "notify = ['C:\\odd path\\n.sh', \"say \\\"done\\\"\", \"tab\\there\"]\n";
        var original = ImmutableArray.Create("C:\\odd path\\n.sh", "say \"done\"", "tab\there");
        var chained = Assert.IsType<AgentHookConfig.CodexNotifyMerge.Chained>(Merge(config));
        Assert.Equal(original.ToArray(), chained.Original.ToArray());
        Assert.Equal(
            LockpawArgv.Concat(["--"]).Concat(original).ToArray(),
            CodexConfig.ScanFile(chained.Text)!.Value.Notify!.Value.Argv!.Value.ToArray());

        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unreadable(), Merge("notify = \"terminal-notifier\"\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unreadable(), Merge("notify = [\"a\", 1]\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unreadable(), Merge("model = \"unterminated\n[tui]\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unreadable(), Merge("notify = [\"a\"\n"));
        Assert.Equal(new AgentHookConfig.CodexNotifyMerge.Unreadable(), Merge("notify = [\"a\"]\nnotify = [\"b\"]\n"));

        var before = "# Codex settings\nmodel = \"gpt-5\" # default\ninstructions = \"\"\"\n[not a table]\nnotify = [\"fake\"]\n\"\"\"\nenv = { PATH = \"/bin\", list = [1, 2] }\n";
        var after = "\n# The notifier\n[mcp_servers.github] # tools\ncommand = \"gh\"\nnotify = [\"table-scoped\"]\n\n[profiles.work]\nmodel = \"o3\"\n\n";
        var full = before + "\nnotify = [\n  \"/usr/local/bin/notifier\", # mine\n  \"--quiet\",\n] # keep this\n" + after;
        var line = CodexConfig.NotifyLine(LockpawArgv.Concat(["--", "/usr/local/bin/notifier", "--quiet"]).ToArray());
        var expected = before + "\n" + line + " # keep this\n" + after;
        Assert.Equal(
            new AgentHookConfig.CodexNotifyMerge.Chained(expected, ImmutableArray.Create("/usr/local/bin/notifier", "--quiet")),
            Merge(full));
    }

    [Fact]
    public void CodexScan_findsTheTopLevelNotify()
    {
        var config = "a = 1\n# [comment]\nnotify = [\"x\"]\n  [tui]\nnotify = [\"y\"]\n";
        var scan = CodexConfig.ScanFile(config);
        Assert.Equal(["x"], scan!.Value.Notify!.Value.Argv!.Value.ToArray());
        Assert.Equal(config.IndexOf("  [tui]", StringComparison.Ordinal), scan.Value.FirstTable);
        Assert.Equal(["x"], CodexConfig.ScanFile("\"notify\" = [\"x\"]\r\n[tui]\r\n")!.Value.Notify!.Value.Argv!.Value.ToArray());
        Assert.Null(CodexConfig.ScanFile("notify.inner = [\"x\"]\n")!.Value.Notify);
    }
}
