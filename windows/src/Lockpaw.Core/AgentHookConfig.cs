using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Lockpaw;

public static class AgentHookConfig
{
    /// Claude Code notification types worth a glow. `auth_success` and a quota wait that resumes
    /// by itself stay quiet. `idle_prompt` is included and decodes as finished.
    public const string ClaudeNotificationMatcher =
        "permission_prompt|idle_prompt|elicitation_dialog|elicitation_url_dialog|agent_needs_input|agent_completed|quota_auto_resume_stale|quota_auto_resume_disabled";

    public static bool IsLockpawPingCommand(string command) =>
        command.Contains("lockpaw", StringComparison.OrdinalIgnoreCase)
        && command.Contains("ping", StringComparison.OrdinalIgnoreCase);

    public static JsonObject MergingPingHook(
        JsonObject root,
        IReadOnlyList<string> events,
        string command,
        IReadOnlyDictionary<string, string>? matchers = null,
        IReadOnlyDictionary<string, JsonNode?>? hookFields = null)
    {
        var copy = (JsonObject)root.DeepClone();
        var hooks = copy["hooks"] as JsonObject ?? new JsonObject();
        copy["hooks"] = hooks;

        foreach (var ev in events)
        {
            var groups = hooks[ev] as JsonArray ?? new JsonArray();
            hooks[ev] = groups;
            var present = false;
            foreach (var node in groups)
            {
                if (node is not JsonObject group) continue;
                if (group["hooks"] is not JsonArray inner) continue;
                var ownsGroup = inner.Count > 0;
                foreach (var hookNode in inner)
                {
                    if (hookNode is JsonObject hook
                        && hook["command"] is JsonValue cmd
                        && cmd.TryGetValue<string>(out var text)
                        && IsLockpawPingCommand(text))
                    {
                        hook["command"] = command;
                        ApplyFields(hook, hookFields);
                        present = true;
                    }
                    else
                    {
                        ownsGroup = false;
                    }
                }
                if (ownsGroup && matchers is not null && matchers.TryGetValue(ev, out var matcher))
                    group["matcher"] = matcher;
            }

            if (!present)
            {
                var hook = new JsonObject { ["type"] = "command", ["command"] = command };
                ApplyFields(hook, hookFields);
                var group = new JsonObject { ["hooks"] = new JsonArray(hook) };
                if (matchers is not null && matchers.TryGetValue(ev, out var matcher))
                    group["matcher"] = matcher;
                groups.Add(group);
            }
        }

        return copy;
    }

    public static JsonObject MergingCursorStop(JsonObject root, string command)
    {
        var copy = (JsonObject)root.DeepClone();
        if (copy["version"] is null) copy["version"] = 1;
        var hooks = copy["hooks"] as JsonObject ?? new JsonObject();
        copy["hooks"] = hooks;
        var groups = hooks["stop"] as JsonArray ?? new JsonArray();
        hooks["stop"] = groups;
        var present = false;
        foreach (var node in groups)
        {
            if (node is JsonObject group
                && group["command"] is JsonValue cmd
                && cmd.TryGetValue<string>(out var text)
                && IsLockpawPingCommand(text))
            {
                group["command"] = command;
                present = true;
            }
        }
        if (!present) groups.Add(new JsonObject { ["command"] = command });
        return copy;
    }

    public abstract record CodexNotifyMerge
    {
        public sealed record Added(string Text) : CodexNotifyMerge;
        public sealed record Upgraded(string Text) : CodexNotifyMerge;
        public sealed record Unchanged : CodexNotifyMerge;
        public sealed record Chained(string Text, ImmutableArray<string> Original) : CodexNotifyMerge
        {
            public bool Equals(Chained? other) =>
                other is not null && Text == other.Text && Original.SequenceEqual(other.Original);

            public override int GetHashCode() => HashCode.Combine(Text, Original.Length);
        }
        public sealed record Unreadable : CodexNotifyMerge;
    }

    /// Puts Lockpaw's notify at the top level of a Codex config. A foreign notify is chained
    /// after `--` so that tool still runs. Only the notify statement changes.
    public static CodexNotifyMerge MergingCodexNotify(string contents, IReadOnlyList<string> command)
    {
        var scan = CodexConfig.ScanFile(contents);
        if (scan is null) return new CodexNotifyMerge.Unreadable();

        if (scan.Value.Notify is { } notify)
        {
            if (notify.Argv is not { } argv) return new CodexNotifyMerge.Unreadable();
            string[] wanted;
            if (argv.Length == 0)
            {
                wanted = command.ToArray();
            }
            else if (CodexConfig.IsLockpawNotify(argv))
            {
                var chained = CodexConfig.ChainedCommand(argv);
                wanted = chained.Length == 0
                    ? command.ToArray()
                    : command.Concat([CodexConfig.ChainSeparator]).Concat(chained).ToArray();
                if (argv.SequenceEqual(wanted)) return new CodexNotifyMerge.Unchanged();
            }
            else
            {
                wanted = command.Concat([CodexConfig.ChainSeparator]).Concat(argv).ToArray();
            }

            var text = contents[..notify.Start] + CodexConfig.NotifyLine(wanted) + contents[notify.End..];
            if (argv.Length == 0) return new CodexNotifyMerge.Added(text);
            return CodexConfig.IsLockpawNotify(argv)
                ? new CodexNotifyMerge.Upgraded(text)
                : new CodexNotifyMerge.Chained(text, argv);
        }

        var line = CodexConfig.NotifyLine(command);
        if (scan.Value.FirstTable == contents.Length)
        {
            var result = contents;
            if (result.Length > 0 && !result.EndsWith('\n')) result += "\n";
            return new CodexNotifyMerge.Added(result + line + "\n");
        }
        return new CodexNotifyMerge.Added(InsertBeforeFirstTable(contents, scan.Value.FirstTable, line));
    }

    private static string InsertBeforeFirstTable(string contents, int firstTable, string line)
    {
        var lines = contents[..firstTable].Split('\n').ToList();
        if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        var insertAt = lines.Count;
        while (insertAt > 0 && IsComment(lines[insertAt - 1])) insertAt--;
        while (insertAt > 0 && IsBlank(lines[insertAt - 1])) insertAt--;
        var blankFollows = insertAt < lines.Count && IsBlank(lines[insertAt]);
        if (blankFollows) lines.Insert(insertAt, line);
        else
        {
            lines.Insert(insertAt, "");
            lines.Insert(insertAt, line);
        }
        return string.Join('\n', lines) + "\n" + contents[firstTable..];
    }

    private static bool IsBlank(string text) => text.Trim().Length == 0;
    private static bool IsComment(string text) => text.TrimStart().StartsWith('#');

    private static void ApplyFields(JsonObject hook, IReadOnlyDictionary<string, JsonNode?>? fields)
    {
        if (fields is null) return;
        foreach (var pair in fields)
            hook[pair.Key] = pair.Value?.DeepClone();
    }
}
