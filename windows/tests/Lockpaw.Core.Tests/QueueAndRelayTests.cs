using System.Text.Json;
using Xunit;

namespace Lockpaw.Tests;

public class QueueAndRelayTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    private static AgentPing Ping(string session, string hook = "Stop", long at = 0) =>
        AgentPing.From(new Dictionary<string, string>
        {
            ["agent"] = "claude",
            ["session_id"] = session,
            ["hook_event_name"] = hook,
        }, DateTimeOffset.FromUnixTimeSeconds(at));

    private static AgentPing Kind(AgentPingKind kind, string session, long at = 0) =>
        new("Claude Code", "client-x", kind, session, DateTimeOffset.FromUnixTimeSeconds(at));

    [Fact]
    public void Queue_keepsOneRowPerSession_andUrgentGlowWins()
    {
        var queue = new AgentPingQueue();
        Assert.True(queue.IsEmpty);
        Assert.Null(queue.GlowPing);
        Assert.Equal(GlowTone.Teal, queue.Tone);

        queue.Record(Ping("a"));
        queue.Record(Ping("b"));
        Assert.Equal(new[] { "a", "b" }, queue.Pings.Select(p => p.SessionId!).ToArray());

        queue.Record(Ping("a", "Notification", 0));
        queue.Record(Ping("b", "Stop", 1));
        queue.Record(Ping("a", "Stop", 2));
        Assert.Equal(new[] { "b", "a" }, queue.Pings.Select(p => p.SessionId!).ToArray());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2), queue.Latest!.ReceivedAt);

        var waits = new AgentPingQueue();
        waits.Record(Kind(AgentPingKind.Finished, "a", 0));
        waits.Record(Kind(AgentPingKind.Permission, "b", 10));
        waits.Record(Kind(AgentPingKind.Finished, "a", 60));
        Assert.Equal(new[] { "a", "b" }, waits.Pings.Select(p => p.SessionId!).ToArray());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(0), waits.Pings[0].ReceivedAt);

        waits.Clear();
        Assert.True(waits.IsEmpty);

        var glow = new AgentPingQueue();
        glow.Record(Kind(AgentPingKind.Permission, "a", 0));
        glow.Record(Kind(AgentPingKind.Finished, "b", 5));
        Assert.Equal("a", glow.GlowPing!.SessionId);
        Assert.Equal(GlowTone.Amber, glow.Tone);
        Assert.Equal(new[] { "a", "b" }, glow.Rows.Select(p => p.SessionId!).ToArray());

        var error = new AgentPingQueue();
        error.Record(Kind(AgentPingKind.Failed, "a"));
        Assert.Equal(GlowTone.Amber, error.Tone);
        Assert.Equal(AgentPingStatus.Error, AgentPingKinds.Status(error.Pings[0].Kind));

        var bare = new AgentPingQueue();
        bare.Record(AgentPing.From(null));
        bare.Record(AgentPing.From(null));
        Assert.Single(bare.Pings);
    }

    [Fact]
    public void Gate_recordsBeforeItAnnounces_andCollapsesRepeats()
    {
        Assert.False(PingDecision.Make(LockState.Unlocked, true).ShouldNotify);
        Assert.True(PingDecision.Make(LockState.Locked, false).ShouldPulse);
        Assert.False(PingDecision.Make(LockState.Locked, false).WithSound);
        Assert.True(PingDecision.Make(LockState.Locked, true).WithSound);

        var queue = new AgentPingQueue();
        var gate = new PingGate();
        var now = DateTimeOffset.FromUnixTimeSeconds(50);
        Assert.False(PingIntake.Receive(Kind(AgentPingKind.Finished, "a"), PingDecision.None, queue, gate, now));
        Assert.True(queue.IsEmpty);

        Assert.True(PingIntake.Receive(Kind(AgentPingKind.Finished, "a"), PingDecision.Make(LockState.Locked, false), queue, gate, now));
        Assert.False(PingIntake.Receive(Kind(AgentPingKind.Finished, "a"), PingDecision.Make(LockState.Locked, false), queue, gate, now.AddSeconds(1)));
        Assert.Single(queue.Pings);
        Assert.True(PingIntake.Receive(Kind(AgentPingKind.Permission, "a"), PingDecision.Make(LockState.Locked, false), queue, gate, now.AddSeconds(2)));
        Assert.Equal(AgentPingKind.Permission, queue.Latest!.Kind);

        var bareGate = new PingGate();
        var bareQueue = new AgentPingQueue();
        var first = AgentPing.From(new Dictionary<string, string> { ["agent"] = "claude" }, now);
        var second = AgentPing.From(new Dictionary<string, string> { ["agent"] = "codex" }, now);
        Assert.True(PingIntake.Receive(first, PingDecision.Make(LockState.Locked, false), bareQueue, bareGate, now));
        Assert.True(PingIntake.Receive(second, PingDecision.Make(LockState.Locked, false), bareQueue, bareGate, now.AddSeconds(1)));
        Assert.False(PingIntake.Receive(first, PingDecision.Make(LockState.Locked, false), bareQueue, bareGate, now.AddSeconds(1)));
        Assert.True(PingIntake.Receive(first, PingDecision.Make(LockState.Locked, false), bareQueue, bareGate, now.AddSeconds(2)));
    }

    [Fact]
    public void Relay_sendsOnlyTheAllowedFields()
    {
        AgentPing PingKind(AgentPingKind kind) => new("Claude Code", "client-x", kind, "s1", Now);

        var webhook = WebhookRelay.Build(PingKind(AgentPingKind.Permission), new RelayConfig
        {
            Provider = RelayProvider.Webhook,
            WebhookUrl = "https://example.com/hook",
        }, Now);
        var body = JsonSerializer.Deserialize<Dictionary<string, string>>(webhook.Body)!;
        Assert.Equal("lockpaw", body["source"]);
        Assert.Equal("Claude Code", body["agent"]);
        Assert.Equal("waiting", body["kind"]);
        Assert.Equal("Claude Code needs permission", body["message"]);
        Assert.Equal("2023-11-14T22:13:20Z", body["timestamp"]);
        Assert.False(body.ContainsKey("project"));
        Assert.False(body.ContainsKey("session_id"));
        Assert.Equal(["agent", "kind", "message", "source", "timestamp"], body.Keys.OrderBy(k => k).ToArray());

        var withProject = WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig
        {
            Provider = RelayProvider.Webhook,
            WebhookUrl = "https://example.com/hook",
            IncludeProject = true,
        }, Now);
        var projectBody = JsonSerializer.Deserialize<Dictionary<string, string>>(withProject.Body)!;
        Assert.Equal("client-x", projectBody["project"]);
        Assert.Equal("Claude Code finished in client-x", projectBody["message"]);

        var ntfy = WebhookRelay.Build(PingKind(AgentPingKind.Failed), new RelayConfig
        {
            Provider = RelayProvider.Ntfy,
            NtfyTopic = "lockpaw-abc",
        });
        Assert.Equal("https://ntfy.sh/lockpaw-abc", ntfy.Url);
        Assert.Equal("POST", ntfy.Method);
        Assert.Equal("error", ntfy.Headers["Tags"]);
        Assert.Equal("high", ntfy.Headers["Priority"]);
        Assert.False(ntfy.Headers.ContainsKey("Authorization"));
        Assert.Equal("Claude Code stopped on an error", System.Text.Encoding.UTF8.GetString(ntfy.Body));

        var authed = WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig
        {
            Provider = RelayProvider.Ntfy,
            NtfyTopic = "lockpaw-abc",
            NtfyToken = "secret",
        });
        Assert.Equal("Bearer secret", authed.Headers["Authorization"]);
        Assert.Equal("default", authed.Headers["Priority"]);

        foreach (var topic in new[] { "", "a/../b", "a b", "x?y=1" })
        {
            Assert.Throws<RelayNotConfiguredException>(() => WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig
            {
                Provider = RelayProvider.Ntfy,
                NtfyTopic = topic,
            }));
        }

        var pushover = WebhookRelay.Build(
            new AgentPing("Codex", "a+b&c", AgentPingKind.Finished, null, Now),
            new RelayConfig
            {
                Provider = RelayProvider.Pushover,
                PushoverUser = "u&x",
                PushoverToken = "t=1",
                IncludeProject = true,
            });
        Assert.Equal(
            "token=t%3D1&user=u%26x&title=Lockpaw&message=Codex%20finished%20in%20a%2Bb%26c&priority=0",
            System.Text.Encoding.UTF8.GetString(pushover.Body));

        Assert.Throws<RelayNotConfiguredException>(() => WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig()));
        Assert.Throws<RelayNotConfiguredException>(() => WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig { Provider = RelayProvider.Pushover }));
        Assert.Throws<RelayNotConfiguredException>(() => WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig { Provider = RelayProvider.Webhook, WebhookUrl = "notaurl" }));
        Assert.Throws<RelayNotConfiguredException>(() => WebhookRelay.Build(PingKind(AgentPingKind.Finished), new RelayConfig { Provider = RelayProvider.Webhook, WebhookUrl = "file:///etc/passwd" }));

        var topicName = WebhookRelay.RandomTopic();
        Assert.StartsWith("lockpaw-", topicName);
        Assert.Equal(28, topicName.Length);
        Assert.NotEqual(topicName, WebhookRelay.RandomTopic());

        var throttle = new RelayThrottle();
        var sample = PingKind(AgentPingKind.Finished);
        Assert.True(throttle.Allows(sample, Now));
        Assert.False(throttle.Allows(sample, Now.AddSeconds(10)));
        Assert.True(throttle.Allows(PingKind(AgentPingKind.Permission), Now.AddSeconds(1)));
        Assert.True(throttle.Allows(new AgentPing("Claude Code", null, AgentPingKind.Finished, "b", Now), Now));
        Assert.True(throttle.Allows(sample, Now.AddSeconds(31)));
    }
}
