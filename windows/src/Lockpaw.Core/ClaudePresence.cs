using System.Text.Json.Nodes;

namespace Lockpaw;

public enum EnvMerge
{
    Added,
    Upgraded,
    Unchanged,
    Foreign,
}

/// Claude Code skips Remote Control pushes while the marker file exists.
public static class ClaudePresence
{
    public const string EnvironmentKey = "CLAUDE_CLIENT_PRESENCE_FILE";

    public readonly record struct Signals(bool LockpawUnlocked, bool SessionLocked, bool SystemAsleep)
    {
        public bool IsPresent => LockpawUnlocked && !SessionLocked && !SystemAsleep;
    }

    public static bool IsLockpawMarkerPath(string value)
    {
        var normalized = value.Replace('\\', '/');
        return normalized.EndsWith("/Lockpaw/present", StringComparison.Ordinal);
    }

    public static (JsonObject Root, EnvMerge Result) MergingEnv(JsonObject root, string path)
    {
        var copy = (JsonObject)root.DeepClone();
        JsonObject env;
        if (!copy.ContainsKey("env") || copy["env"] is null)
        {
            env = new JsonObject();
        }
        else if (copy["env"] is JsonObject existing)
        {
            env = existing;
        }
        else
        {
            return (copy, EnvMerge.Foreign);
        }

        if (env[EnvironmentKey] is null)
        {
            env[EnvironmentKey] = path;
            copy["env"] = env;
            return (copy, EnvMerge.Added);
        }

        if (env[EnvironmentKey] is JsonValue value && value.TryGetValue<string>(out var current))
        {
            if (current == path) return (copy, EnvMerge.Unchanged);
            if (IsLockpawMarkerPath(current))
            {
                env[EnvironmentKey] = path;
                copy["env"] = env;
                return (copy, EnvMerge.Upgraded);
            }
        }

        return (copy, EnvMerge.Foreign);
    }

    public static string SettingsSnippet(string path)
    {
        var escaped = path.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"\"env\": {{ \"{EnvironmentKey}\": \"{escaped}\" }}";
    }
}
