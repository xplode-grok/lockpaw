using System.Text.Json.Nodes;
using Xunit;

namespace Lockpaw.Tests;

public class HookInstallerTests
{
    private static HookEnvironment Env(string home) => new()
    {
        Home = home,
        ExePath = @"C:\Program Files\Lockpaw\lockpaw.exe",
        MarkerPath = @"C:\Users\me\AppData\Local\Lockpaw\present",
        Variables = new Dictionary<string, string>(),
    };

    private static string TempHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "lockpaw-hooks-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(home);
        return home;
    }

    [Fact]
    public void ClaudeInstall_backsUp_andLeavesForeignHooks()
    {
        var home = TempHome();
        var env = Env(home);
        var settings = env.ClaudeSettings;
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        var original = """
            {
              "model": "opus",
              "hooks": {
                "Notification": [
                  { "matcher": "auth_success", "hooks": [ { "type": "command", "command": "say hi" } ] }
                ]
              }
            }
            """;
        File.WriteAllText(settings, original);

        var report = HookSetup.InstallHook(["claude"], env);
        Assert.Equal(0, report.ExitCode);
        Assert.Equal(original, File.ReadAllText(settings + ".bak"));

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(settings))!;
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        var groups = (JsonArray)root["hooks"]!["Notification"]!;
        Assert.Equal("say hi", groups[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Contains("lockpaw.exe", groups[1]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Contains("ping", groups[1]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Contains("Program Files", groups[1]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.NotNull(root["hooks"]!["Stop"]);
        Assert.NotNull(root["hooks"]!["StopFailure"]);

        var again = HookSetup.InstallHook(["claude"], env);
        Assert.Equal(0, again.ExitCode);
        var reread = (JsonObject)JsonNode.Parse(File.ReadAllText(settings))!;
        Assert.Single((JsonArray)reread["hooks"]!["Stop"]!);

        var printed = HookSetup.InstallHook(["claude", "--print"], env);
        Assert.Contains("Notification", printed.Stdout);
        Assert.DoesNotContain("--print", File.ReadAllText(settings), StringComparison.Ordinal);
        Directory.Delete(home, true);
    }

    [Fact]
    public void CodexInstall_chainsForeignNotify_andWritesPermissionHook()
    {
        var home = TempHome();
        var env = Env(home);
        var config = Path.Combine(env.CodexDirectory, "config.toml");
        Directory.CreateDirectory(env.CodexDirectory);
        File.WriteAllText(config, "model = \"o3\"\nnotify = [\"python3\", \"notify.py\"]\n\n[tui]\n");

        var report = HookSetup.InstallHook(["codex"], env);
        Assert.Equal(0, report.ExitCode);
        var rewritten = File.ReadAllText(config);
        Assert.Contains("lockpaw.exe", rewritten);
        Assert.Contains("python3", rewritten);
        Assert.Contains("[tui]", rewritten);
        Assert.Contains("notify.py", File.ReadAllText(config + ".bak"));
        Assert.True(File.Exists(Path.Combine(env.CodexDirectory, "hooks.json")));

        var second = HookSetup.InstallHook(["codex"], env);
        Assert.Contains("already routes", second.Stdout);
        Directory.Delete(home, true);
    }

    [Fact]
    public void Aider_doesNotClobberAForeignCommand_andCopilotOwnsItsFile()
    {
        var home = TempHome();
        var env = Env(home);
        Directory.CreateDirectory(home);
        File.WriteAllText(env.AiderConfig, "notifications-command: \"other-tool\"\n");
        var blocked = HookSetup.InstallHook(["aider"], env);
        Assert.Equal(0, blocked.ExitCode);
        Assert.Contains("⚠", blocked.Stdout);
        Assert.Equal("notifications-command: \"other-tool\"\n", File.ReadAllText(env.AiderConfig));
        Assert.False(File.Exists(env.AiderConfig + ".bak"));

        File.Delete(env.AiderConfig);
        var wrote = HookSetup.InstallHook(["aider"], env);
        Assert.Equal(0, wrote.ExitCode);
        var text = File.ReadAllText(env.AiderConfig);
        Assert.Contains("notifications: true", text);
        Assert.Contains("lockpaw.exe", text);
        Assert.Contains("--done", text);

        var copilot = HookSetup.InstallHook(["copilot"], env);
        Assert.Equal(0, copilot.ExitCode);
        var hooks = (JsonObject)JsonNode.Parse(File.ReadAllText(env.CopilotHooks))!;
        Assert.Contains("--done", hooks["hooks"]!["agentStop"]![0]!["command"]!.GetValue<string>());
        Assert.Contains("--waiting", hooks["hooks"]!["notification"]![0]!["command"]!.GetValue<string>());
        Assert.Contains("powershell", hooks["hooks"]!["agentStop"]![0]!.ToJsonString());
        Directory.Delete(home, true);
    }

    [Fact]
    public void Presence_isOptIn_andAForeignValueStays()
    {
        var home = TempHome();
        var env = Env(home);
        var plain = HookSetup.InstallHook(["claude"], env);
        Assert.Equal(0, plain.ExitCode);
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(env.ClaudeSettings))!;
        Assert.Null(root["env"]);

        var with = HookSetup.InstallHook(["claude", "--presence"], env);
        Assert.Equal(0, with.ExitCode);
        root = (JsonObject)JsonNode.Parse(File.ReadAllText(env.ClaudeSettings))!;
        Assert.Equal(env.MarkerPath, root["env"]![ClaudePresence.EnvironmentKey]!.GetValue<string>());

        root["env"]![ClaudePresence.EnvironmentKey] = "D:/someone-else";
        File.WriteAllText(env.ClaudeSettings, root.ToJsonString());
        var foreign = HookSetup.InstallHook(["claude", "--presence"], env);
        Assert.Contains("⚠", foreign.Stdout);
        var kept = (JsonObject)JsonNode.Parse(File.ReadAllText(env.ClaudeSettings))!;
        Assert.Equal("D:/someone-else", kept["env"]![ClaudePresence.EnvironmentKey]!.GetValue<string>());
        Directory.Delete(home, true);
    }

    [Fact]
    public void InstallCli_writesAShim_andUnknownToolsFail()
    {
        var home = TempHome();
        var env = Env(home);
        var report = HookSetup.InstallCli(env);
        Assert.Equal(0, report.ExitCode);
        var shim = File.ReadAllText(env.ShimPath);
        Assert.Contains(@"C:\Program Files\Lockpaw\lockpaw.exe", shim);
        Assert.Contains("%*", shim);

        var unknown = HookSetup.InstallHook(["nope"], env);
        Assert.Equal(1, unknown.ExitCode);
        Directory.Delete(home, true);
    }

    [Fact]
    public void QuotedCommand_roundTripsAPathWithSpaces()
    {
        var cmd = HookCommands.ForCmd(@"C:\Program Files\Lockpaw\lockpaw.exe", "claude");
        Assert.Equal("\"C:\\Program Files\\Lockpaw\\lockpaw.exe\" ping --agent claude", cmd);
        Assert.Equal("& 'C:\\Program Files\\Lockpaw\\lockpaw.exe' ping --agent claude", HookCommands.ForPowerShell(@"C:\Program Files\Lockpaw\lockpaw.exe", "claude"));
        Assert.Equal(["C:\\Tools\\lockpaw.exe", "ping", "--agent", "codex"], HookCommands.ForArgv(@"C:\Tools\lockpaw.exe", "codex"));
    }
}
