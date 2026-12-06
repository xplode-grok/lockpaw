using System.Globalization;
using System.Text.Json;

namespace Lockpaw;

public enum RelayProvider
{
    Off,
    Ntfy,
    Pushover,
    Webhook,
}

public sealed class RelayConfig
{
    public RelayProvider Provider { get; init; }
    public string NtfyServer { get; init; } = "https://ntfy.sh";
    public string NtfyTopic { get; init; } = "";
    public string NtfyToken { get; init; } = "";
    public string PushoverUser { get; init; } = "";
    public string PushoverToken { get; init; } = "";
    public string WebhookUrl { get; init; } = "";
    public bool IncludeProject { get; init; }
}

public sealed record RelayRequest(string Method, string Url, IReadOnlyDictionary<string, string> Headers, byte[] Body);

public sealed class RelayNotConfiguredException : Exception
{
    public RelayNotConfiguredException(string message) : base(message) { }
}

/// What a phone ping is allowed to carry: agent, kind word, summary, timestamp.
/// The project name only when opted in. Never a path, session id, or message text.
public static class WebhookRelay
{
    public static RelayRequest Build(AgentPing ping, RelayConfig config, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var message = ping.Summary(config.IncludeProject);
        return config.Provider switch
        {
            RelayProvider.Off => throw new RelayNotConfiguredException("Relay is off."),
            RelayProvider.Ntfy => Ntfy(ping, config, message),
            RelayProvider.Pushover => Pushover(ping, config, message),
            RelayProvider.Webhook => Webhook(ping, config, message, at),
            _ => throw new RelayNotConfiguredException("Relay is off."),
        };
    }

    public static string FormEncode(string value)
    {
        var allowed = new HashSet<byte>("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~"u8.ToArray());
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(value))
        {
            if (allowed.Contains(b)) builder.Append((char)b);
            else builder.Append('%').Append(b.ToString("X2"));
        }
        return builder.ToString();
    }

    public static string RandomTopic()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var chars = new char[20];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[Random.Shared.Next(alphabet.Length)];
        return "lockpaw-" + new string(chars);
    }

    private static RelayRequest Ntfy(AgentPing ping, RelayConfig config, string message)
    {
        var topic = config.NtfyTopic.Trim();
        var serverText = config.NtfyServer.Trim().TrimEnd('/');
        if (!ValidTopic(topic)
            || !Uri.TryCreate(serverText, UriKind.Absolute, out var server)
            || server.Scheme is not ("https" or "http"))
        {
            throw new RelayNotConfiguredException("Set an ntfy server and topic.");
        }

        var headers = new Dictionary<string, string>
        {
            ["Title"] = "Lockpaw",
            ["Tags"] = AgentPingKinds.Word(ping.Kind),
            ["Priority"] = ping.Kind == AgentPingKind.Finished ? "default" : "high",
        };
        if (!string.IsNullOrEmpty(config.NtfyToken))
            headers["Authorization"] = "Bearer " + config.NtfyToken;
        return new RelayRequest("POST", serverText + "/" + topic, headers, System.Text.Encoding.UTF8.GetBytes(message));
    }

    private static bool ValidTopic(string topic) =>
        topic.Length > 0 && topic.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    private static RelayRequest Pushover(AgentPing ping, RelayConfig config, string message)
    {
        if (string.IsNullOrEmpty(config.PushoverUser) || string.IsNullOrEmpty(config.PushoverToken))
            throw new RelayNotConfiguredException("Add your Pushover user key and app token.");

        var fields = new (string, string)[]
        {
            ("token", config.PushoverToken),
            ("user", config.PushoverUser),
            ("title", "Lockpaw"),
            ("message", message),
            ("priority", ping.Kind == AgentPingKind.Finished ? "0" : "1"),
        };
        var body = string.Join("&", fields.Select(field => field.Item1 + "=" + FormEncode(field.Item2)));
        return new RelayRequest(
            "POST",
            "https://api.pushover.net/1/messages.json",
            new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
            System.Text.Encoding.UTF8.GetBytes(body));
    }

    private static RelayRequest Webhook(AgentPing ping, RelayConfig config, string message, DateTimeOffset now)
    {
        var raw = config.WebhookUrl.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http")
            || string.IsNullOrEmpty(url.Host))
        {
            throw new RelayNotConfiguredException("Enter a webhook URL (https://…).");
        }

        var body = new SortedDictionary<string, string>
        {
            ["kind"] = AgentPingKinds.Word(ping.Kind),
            ["message"] = message,
            ["source"] = "lockpaw",
            ["timestamp"] = now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        if (ping.Agent is { } agent) body["agent"] = agent;
        if (config.IncludeProject && ping.Project is { } project) body["project"] = project;
        var json = JsonSerializer.Serialize(body);
        return new RelayRequest(
            "POST",
            url.AbsoluteUri,
            new Dictionary<string, string> { ["Content-Type"] = "application/json" },
            System.Text.Encoding.UTF8.GetBytes(json));
    }
}

public sealed class RelayThrottle
{
    private readonly Dictionary<string, (string Kind, DateTimeOffset At)> _last = new();

    public bool Allows(AgentPing ping, DateTimeOffset now)
    {
        var key = ping.SessionId ?? ping.Agent ?? "-";
        var kind = AgentPingKinds.Word(ping.Kind);
        if (_last.TryGetValue(key, out var previous)
            && previous.Kind == kind
            && now - previous.At < PingTiming.RelayWindow)
        {
            return false;
        }
        _last[key] = (kind, now);
        return true;
    }

    public void Reset() => _last.Clear();
}
