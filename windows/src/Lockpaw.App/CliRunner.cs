using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lockpaw;

internal static class CliRunner
{
    public const string PipeName = "Lockpaw.Ping";

    public static int Run(string[] args)
    {
        try
        {
            return args[0] switch
            {
                "ping" or "notify" => Ping(args),
                "install-cli" => InstallCli(),
                "install-hook" => InstallHook(args.Skip(1).ToArray()),
                "help" or "--help" or "-h" => Help(),
                _ => Fail($"Unknown command '{args[0]}'. Run lockpaw --help."),
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int Help()
    {
        Console.WriteLine("""
            lockpaw: cover the screen, and tap Lockpaw when an agent needs you

            USAGE:
              lockpaw                         Start the tray app
              lockpaw ping                    Signal a running Lockpaw
              lockpaw notify                  Same as ping
                                              --agent <name> says who is pinging.
                                              --done | --waiting | --error say what happened.
                                              A hook payload on stdin adds the project and the reason.
                                              --print shows what would be sent.
                                              -- <command> runs that command next (keeps another Codex notify).
              lockpaw install-cli             Add lockpaw.cmd to %USERPROFILE%\.local\bin
              lockpaw install-hook <tool>     Wire up an agent. tool: claude | codex | gemini |
                                              cursor | copilot | aider
                                              --print shows the snippet. claude --presence also sets
                                              CLAUDE_CLIENT_PRESENCE_FILE.
              lockpaw --help

            The hook calls lockpaw.exe by its full path. Run install-hook again after you move it.
            A .bak file is written next to any config this edits.
            """);
        return 0;
    }

    private static int Ping(string[] args)
    {
        var (own, chained) = CodexConfig.SplitChain(args);
        var printOnly = own.Contains("--print");
        var info = AgentPing.UserInfo(own, printOnly ? ReadPayload(TimeSpan.Zero) : ReadPayload(TimeSpan.FromSeconds(2)));
        if (printOnly)
        {
            foreach (var key in info.Keys.OrderBy(k => k, StringComparer.Ordinal))
                Console.WriteLine($"{key}: {info[key]}");
            if (chained.Length > 0) Console.WriteLine("then runs: " + string.Join(' ', chained));
            return 0;
        }

        TrySend(info);
        if (chained.Length == 0) return 0;
        return RunChained(chained);
    }

    private static JsonObject? ReadPayload(TimeSpan timeout)
    {
        if (!Console.IsInputRedirected || timeout <= TimeSpan.Zero) return null;
        try
        {
            var read = Task.Run(Console.In.ReadToEnd);
            if (!read.Wait(timeout)) return null;
            if (string.IsNullOrWhiteSpace(read.Result)) return null;
            return JsonNode.Parse(read.Result) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or AggregateException)
        {
            return null;
        }
    }

    private static void TrySend(Dictionary<string, string> info)
    {
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.Out);
            pipe.Connect(400);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(info);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
        }
        catch (TimeoutException)
        {
            // Lockpaw is not running. A hook must not launch it, and must not fail the agent.
        }
        catch (IOException)
        {
        }
    }

    private static int RunChained(string[] chained)
    {
        try
        {
            var start = new ProcessStartInfo(chained[0])
            {
                UseShellExecute = false,
            };
            foreach (var arg in chained.Skip(1)) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return Fail($"Could not run the notify command after Lockpaw ({chained[0]}).");
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return Fail($"Could not run the notify command after Lockpaw ({chained[0]}): {ex.Message}");
        }
    }

    private static int InstallCli()
    {
        var env = AppPaths.Hooks();
        if (string.IsNullOrEmpty(env.ExePath)) return Fail("Could not determine the lockpaw.exe path.");
        var report = HookSetup.InstallCli(env);
        Console.Write(report.Stdout);
        Console.Error.Write(report.Stderr);
        if (report.ExitCode != 0) return report.ExitCode;
        var dir = Path.GetDirectoryName(env.ShimPath) ?? "";
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var listed = path.Split(Path.PathSeparator).Any(entry =>
            string.Equals(entry.TrimEnd('\\', '/'), dir, StringComparison.OrdinalIgnoreCase));
        if (!listed)
        {
            Console.WriteLine();
            Console.WriteLine($"{dir} is not on your PATH. Add it to run `lockpaw` from a terminal.");
            Console.WriteLine("Hooks do not need it: they call lockpaw.exe by its full path.");
        }
        return 0;
    }

    private static int InstallHook(string[] args)
    {
        var env = AppPaths.Hooks();
        if (string.IsNullOrEmpty(env.ExePath)) return Fail("Could not determine the lockpaw.exe path.");
        var report = HookSetup.InstallHook(args, env);
        Console.Write(report.Stdout);
        Console.Error.Write(report.Stderr);
        return report.ExitCode;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("Error: " + message);
        return 1;
    }
}
