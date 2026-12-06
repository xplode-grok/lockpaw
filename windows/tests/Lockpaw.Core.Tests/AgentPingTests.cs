using System.Text.Json.Nodes;
using Xunit;

namespace Lockpaw.Tests;

public class AgentPingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_000);

    private static AgentPing Ping(Dictionary<string, string>? info) => AgentPing.From(info, Now);

    [Fact]
    public void BarePing_keepsTheOriginalWording()
    {
        var bare = Ping(null);
        Assert.Equal(AgentPingKind.Attention, bare.Kind);
        Assert.Null(bare.Agent);
        Assert.Null(bare.Project);
        Assert.Equal("Your agent needs you", bare.Summary());
        Assert.Equal(Now, bare.ReceivedAt);
    }

    [Fact]
    public void ClaudeStop_isFinishedInTheProject()
    {
        var stop = Ping(new Dictionary<string, string>
        {
            ["agent"] = "claude",
            ["hook_event_name"] = "Stop",
            ["cwd"] = "/Users/me/Desktop/croq-app",
            ["session_id"] = "abc",
        });
        Assert.Equal(AgentPingKind.Finished, stop.Kind);
        Assert.Equal("Claude Code", stop.Agent);
        Assert.Equal("croq-app", stop.Project);
        Assert.Equal("abc", stop.SessionId);
        Assert.Equal("Claude Code finished in croq-app", stop.Summary());
    }

    [Fact]
    public void EmptyFields_areTreatedAsAbsent()
    {
        var empty = Ping(new Dictionary<string, string> { ["agent"] = "", ["cwd"] = "", ["session_id"] = "" });
        Assert.Null(empty.Agent);
        Assert.Null(empty.Project);
        Assert.Null(empty.SessionId);
    }

    [Fact]
    public void KindsFollowTheHookProtocol()
    {
        Assert.Equal(AgentPingKind.Finished, AgentPing.ResolveKind(null, "Stop", null, null));
        Assert.Equal(AgentPingKind.Finished, AgentPing.ResolveKind(null, "AfterAgent", null, null));
        Assert.Equal(AgentPingKind.RateLimited, AgentPing.ResolveKind(null, "StopFailure", null, "rate_limit"));
        foreach (var error in new string?[] { "overloaded", "billing_error", "max_output_tokens", "unknown", null })
            Assert.Equal(AgentPingKind.Failed, AgentPing.ResolveKind(null, "StopFailure", null, error));

        var expected = new Dictionary<string, AgentPingKind>
        {
            ["permission_prompt"] = AgentPingKind.Permission,
            ["agent_needs_input"] = AgentPingKind.NeedsInput,
            ["elicitation_dialog"] = AgentPingKind.NeedsInput,
            ["quota_auto_resume_stale"] = AgentPingKind.NeedsInput,
            ["agent_completed"] = AgentPingKind.Finished,
            ["idle_prompt"] = AgentPingKind.Finished,
            ["ToolPermission"] = AgentPingKind.Permission,
        };
        foreach (var (type, kind) in expected)
            Assert.Equal(kind, AgentPing.ResolveKind(null, "Notification", type, null));

        Assert.Equal(AgentPingKind.Attention, AgentPing.ResolveKind(null, "Notification", null, null));
        Assert.Equal(AgentPingKind.Attention, AgentPing.ResolveKind(null, "SomethingNew", null, null));
        Assert.Equal(AgentPingKind.Permission, AgentPing.ResolveKind(null, "PermissionRequest", null, null));
        Assert.Equal(AgentPingKind.Finished, AgentPing.ResolveKind("done", "Notification", "permission_prompt", null));
        Assert.Equal(AgentPingKind.NeedsInput, AgentPing.ResolveKind("waiting", null, null, null));
        Assert.Equal(AgentPingKind.Failed, AgentPing.ResolveKind("error", null, null, null));
    }

    [Fact]
    public void NamesAndProjects()
    {
        Assert.Equal("Claude Code", AgentPing.DisplayName("claude"));
        Assert.Equal("Gemini CLI", AgentPing.DisplayName("Gemini"));
        Assert.Equal("my-bot", AgentPing.DisplayName("my-bot"));
        Assert.Equal("Pupitre", AgentPing.ProjectName("/Users/me/Desktop/Pupitre"));
        Assert.Equal("Pupitre", AgentPing.ProjectName("/Users/me/Desktop/Pupitre/"));
        Assert.Equal("billing", AgentPing.ProjectName(@"C:\Users\me\work\billing"));
        Assert.Equal("billing", AgentPing.ProjectName(@"C:\Users\me\work\billing\"));
        Assert.Null(AgentPing.ProjectName("/"));
        Assert.Equal("Codex needs you", Ping(new Dictionary<string, string> { ["agent"] = "codex" }).Summary());

        var stop = Ping(new Dictionary<string, string>
        {
            ["agent"] = "claude",
            ["hook_event_name"] = "Stop",
            ["project"] = "client-x",
        });
        Assert.Equal("Claude Code finished in client-x", stop.Summary());
        Assert.Equal("Claude Code finished", stop.Summary(false));
        Assert.Equal("Claude Code", stop.Name(false));
        Assert.Equal("Claude Code \u00B7 client-x", stop.Name(true));
        Assert.Equal("croq-app", Ping(new Dictionary<string, string> { ["cwd"] = "/Users/me/w/croq-app" }).Project);
    }

    [Fact]
    public void IdentitySeparatesAgentsAndSessions()
    {
        Assert.Equal("Claude Code/abc", Ping(new Dictionary<string, string> { ["agent"] = "claude", ["session_id"] = "abc" }).Id);
        Assert.NotEqual(
            Ping(new Dictionary<string, string> { ["agent"] = "claude", ["session_id"] = "abc" }).Id,
            Ping(new Dictionary<string, string> { ["agent"] = "gemini", ["session_id"] = "abc" }).Id);
        var one = Ping(new Dictionary<string, string> { ["agent"] = "aider", ["cwd"] = "/w/one" });
        var two = Ping(new Dictionary<string, string> { ["agent"] = "aider", ["cwd"] = "/w/two" });
        Assert.NotEqual(one.Id, two.Id);
    }

    [Fact]
    public void UserInfo_forwardsOnlyKnownFieldsAndTheBasename()
    {
        var payload = new JsonObject
        {
            ["hook_event_name"] = "StopFailure",
            ["error"] = "rate_limit",
            ["error_details"] = "429 Too Many Requests",
            ["cwd"] = "/Users/me/w/croq-app",
            ["session_id"] = "abc",
            ["last_assistant_message"] = "a long private message",
            ["transcript_path"] = "/somewhere.jsonl",
            ["stop_hook_active"] = false,
        };
        var info = AgentPing.UserInfo(["ping", "--agent", "claude"], payload);
        Assert.Equal(new Dictionary<string, string>
        {
            ["agent"] = "claude",
            ["hook_event_name"] = "StopFailure",
            ["error"] = "rate_limit",
            ["project"] = "croq-app",
            ["session_id"] = "abc",
        }, info);
        Assert.False(payload.ContainsKey("project"));
    }

    [Fact]
    public void UserInfo_roundTripsAndReadsCodexArgv()
    {
        Assert.Empty(AgentPing.UserInfo(["ping"], new JsonObject()));
        var info = AgentPing.UserInfo(["ping", "--agent", "claude"], new JsonObject
        {
            ["hook_event_name"] = "Notification",
            ["notification_type"] = "permission_prompt",
            ["cwd"] = "/w/Pupitre",
        });
        Assert.Equal("Claude Code needs permission in Pupitre", Ping(info).Summary());

        var payload = """{"type":"agent-turn-complete","thread-id":"t-1","turn-id":"9","cwd":"/Users/me/w/billing","input-messages":["secret"],"last-assistant-message":"secret"}""";
        var codex = AgentPing.UserInfo(["ping", "--agent", "codex", payload], new JsonObject());
        Assert.Equal(new Dictionary<string, string>
        {
            ["agent"] = "codex",
            ["kind"] = "done",
            ["project"] = "billing",
            ["session_id"] = "t-1",
        }, codex);
        Assert.Equal("Codex finished in billing", Ping(codex).Summary());

        Assert.Empty(AgentPing.UserInfo(["ping", "{not json"], new JsonObject()));
        Assert.Empty(AgentPing.UserInfo(["ping", """{"no":"type"}"""], new JsonObject()));
        Assert.Equal("done", AgentPing.UserInfo(["ping", "--agent", "cursor", "--done"], null)["kind"]);
        Assert.Equal("waiting", AgentPing.UserInfo(["ping", "--waiting"], null)["kind"]);
        Assert.Equal("error", AgentPing.UserInfo(["ping", "--error"], null)["kind"]);
    }

    [Fact]
    public void SplitChainKeepsTheirCommandAndPassesThePayloadToBoth()
    {
        var payload = """{"type":"agent-turn-complete","thread-id":"t1"}""";
        var split = CodexConfig.SplitChain(["ping", "--agent", "codex", "--", "notify.sh", "--done", payload]);
        Assert.Equal(["ping", "--agent", "codex", payload], split.Own);
        Assert.Equal(["notify.sh", "--done", payload], split.Chained);

        var theirs = CodexConfig.SplitChain(["ping", "--agent", "codex", "--", "notify.sh", "--error"]);
        Assert.False(AgentPing.UserInfo(theirs.Own, new JsonObject()).ContainsKey("kind"));
        Assert.Equal("t1", AgentPing.UserInfo(split.Own, new JsonObject())["session_id"]);

        var plain = CodexConfig.SplitChain(["ping", "--agent", "codex", """{"type":"x"}"""]);
        Assert.Equal(["ping", "--agent", "codex", """{"type":"x"}"""], plain.Own);
        Assert.Empty(plain.Chained);
    }
}
