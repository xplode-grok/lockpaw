using System.Text.Json.Nodes;

namespace Lockpaw;

public enum AgentPingKind
{
    Finished,
    Permission,
    NeedsInput,
    RateLimited,
    Failed,
    /// A bare ping, or an event this build does not recognise.
    Attention,
}

public enum AgentPingStatus
{
    Waiting,
    Error,
    Done,
    Attention,
}

public enum GlowTone
{
    Teal,
    Amber,
}

public static class AgentPingKinds
{
    public static AgentPingStatus Status(AgentPingKind kind) => kind switch
    {
        AgentPingKind.Finished => AgentPingStatus.Done,
        AgentPingKind.Permission or AgentPingKind.NeedsInput => AgentPingStatus.Waiting,
        AgentPingKind.RateLimited or AgentPingKind.Failed => AgentPingStatus.Error,
        _ => AgentPingStatus.Attention,
    };

    /// Waiting on the user, or stopped and needing a look. These outrank a finished turn.
    public static bool IsUrgent(AgentPingStatus status) =>
        status is AgentPingStatus.Waiting or AgentPingStatus.Error;

    /// Errors glow amber. Red is for a failed unlock, and a red full-screen bloom reads as an intrusion.
    public static GlowTone Glow(AgentPingStatus status) =>
        IsUrgent(status) ? GlowTone.Amber : GlowTone.Teal;

    public static string Verb(AgentPingKind kind) => kind switch
    {
        AgentPingKind.Finished => "finished",
        AgentPingKind.Permission => "needs permission",
        AgentPingKind.NeedsInput => "needs input",
        AgentPingKind.RateLimited => "hit a rate limit",
        AgentPingKind.Failed => "stopped on an error",
        _ => "needs you",
    };

    /// Wire word shared by every relay provider.
    public static string Word(AgentPingKind kind) => kind switch
    {
        AgentPingKind.Finished => "done",
        AgentPingKind.Permission or AgentPingKind.NeedsInput => "waiting",
        AgentPingKind.RateLimited or AgentPingKind.Failed => "error",
        _ => "attention",
    };
}

/// One agent's request for attention, decoded from what its hook handed to `lockpaw ping`.
public sealed record AgentPing(
    string? Agent,
    string? Project,
    AgentPingKind Kind,
    string? SessionId,
    DateTimeOffset ReceivedAt)
{
    public static class Key
    {
        public const string Agent = "agent";
        public const string Project = "project";
        public const string Kind = "kind";
        public const string HookEvent = "hook_event_name";
        public const string NotificationType = "notification_type";
        public const string Error = "error";
        public const string SessionId = "session_id";
        public const string LegacyCwd = "cwd";

        public static readonly string[] ForwardedFromPayload = [HookEvent, NotificationType, Error, SessionId];
    }

    /// One row per session. Two agents that share a session id stay distinct.
    /// Pings without a session collapse per agent and project.
    public string Id => SessionId is { } sid
        ? $"{Agent ?? "-"}/{sid}"
        : $"{Agent ?? ""}|{Project ?? ""}";

    public string Summary(bool includingProject = true)
    {
        var subject = Agent ?? "Your agent";
        var verb = AgentPingKinds.Verb(Kind);
        return includingProject && Project is { } project
            ? $"{subject} {verb} in {project}"
            : $"{subject} {verb}";
    }

    /// Who, and nothing about what. The dot carries the state.
    public string Name(bool includingProject)
    {
        var subject = Agent ?? "Your agent";
        return includingProject && Project is { } project ? $"{subject} \u00B7 {project}" : subject;
    }

    public static AgentPing From(IReadOnlyDictionary<string, string>? userInfo, DateTimeOffset? now = null)
    {
        string? Field(string key)
        {
            if (userInfo is null || !userInfo.TryGetValue(key, out var value) || string.IsNullOrEmpty(value))
                return null;
            return value;
        }

        var flag = Field(Key.Kind) switch
        {
            "done" => "done",
            "waiting" => "waiting",
            "error" => "error",
            _ => null,
        };

        return new AgentPing(
            Field(Key.Agent) is { } agent ? DisplayName(agent) : null,
            Field(Key.Project) ?? ProjectName(Field(Key.LegacyCwd)),
            ResolveKind(flag, Field(Key.HookEvent), Field(Key.NotificationType), Field(Key.Error)),
            Field(Key.SessionId),
            now ?? DateTimeOffset.Now);
    }

    /// Everything `lockpaw ping` sends. An explicit flag beats anything inferred.
    /// Codex notify appends its JSON payload as the last argument.
    public static Dictionary<string, string> UserInfo(IReadOnlyList<string> arguments, JsonObject? stdinPayload)
    {
        var info = new Dictionary<string, string>();
        var agent = ValueAfter("--agent", arguments);
        if (!string.IsNullOrEmpty(agent)) info[Key.Agent] = agent;

        var payload = stdinPayload is null ? new JsonObject() : (JsonObject)stdinPayload.DeepClone();
        if (payload.Count == 0 && CodexNotifyPayload(arguments) is { } codex)
        {
            if (StringField(codex, "type") == "agent-turn-complete") info[Key.Kind] = "done";
            if (StringField(codex, "thread-id") is { } thread) payload[Key.SessionId] = thread;
            if (StringField(codex, "cwd") is { } cwd) payload[Key.LegacyCwd] = cwd;
        }

        foreach (var key in Key.ForwardedFromPayload)
        {
            if (StringField(payload, key) is { } value) info[key] = value;
        }

        if (StringField(payload, Key.LegacyCwd) is { } directory && ProjectName(directory) is { } name)
            info[Key.Project] = name;

        if (ExplicitFlag(arguments) is { } flag) info[Key.Kind] = flag;
        return info;
    }

    public static AgentPingKind ResolveKind(string? flag, string? hookEvent, string? notificationType, string? error)
    {
        switch (flag)
        {
            case "done": return AgentPingKind.Finished;
            case "waiting": return AgentPingKind.NeedsInput;
            case "error": return AgentPingKind.Failed;
        }

        switch (hookEvent)
        {
            case "Stop":
            case "AfterAgent":
                return AgentPingKind.Finished;
            case "StopFailure":
                return error == "rate_limit" ? AgentPingKind.RateLimited : AgentPingKind.Failed;
            case "PermissionRequest":
                return AgentPingKind.Permission;
            case "Notification":
                return notificationType switch
                {
                    "permission_prompt" or "ToolPermission" => AgentPingKind.Permission,
                    // idle_prompt fires a minute after a turn ends. The turn is done.
                    "agent_completed" or "idle_prompt" => AgentPingKind.Finished,
                    null => AgentPingKind.Attention,
                    _ => AgentPingKind.NeedsInput,
                };
            default:
                return AgentPingKind.Attention;
        }
    }

    public static string DisplayName(string agent) => agent.ToLowerInvariant() switch
    {
        "claude" => "Claude Code",
        "codex" => "Codex",
        "gemini" => "Gemini CLI",
        "cursor" => "Cursor",
        "copilot" => "Copilot",
        "aider" => "Aider",
        _ => agent,
    };

    public static string? ProjectName(string? cwd)
    {
        if (string.IsNullOrEmpty(cwd)) return null;
        var trimmed = cwd.TrimEnd('/', '\\');
        if (trimmed.Length == 0) return null;
        var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        var name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return name.Length == 0 ? null : name;
    }

    private static string? ExplicitFlag(IReadOnlyList<string> arguments)
    {
        foreach (var flag in new[] { "done", "waiting", "error" })
        {
            if (Contains(arguments, "--" + flag)) return flag;
        }
        return null;
    }

    private static string? ValueAfter(string flag, IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (arguments[i] == flag) return arguments[i + 1];
        }
        return null;
    }

    private static bool Contains(IReadOnlyList<string> arguments, string value)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == value) return true;
        }
        return false;
    }

    private static JsonObject? CodexNotifyPayload(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) return null;
        var last = arguments[^1];
        if (!last.StartsWith('{')) return null;
        try
        {
            if (JsonNode.Parse(last) is not JsonObject node) return null;
            return StringField(node, "type") is not null ? node : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? StringField(JsonObject payload, string key)
    {
        if (payload[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0)
            return text;
        return null;
    }
}
