namespace Lockpaw;

public enum GlowIntensity
{
    Subtle,
    Normal,
    Bright,
}

public static class GlowStrength
{
    public static GlowIntensity Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "subtle" => GlowIntensity.Subtle,
        "bright" => GlowIntensity.Bright,
        _ => GlowIntensity.Normal,
    };

    public static double RestLevel(GlowIntensity intensity) => intensity switch
    {
        GlowIntensity.Subtle => 0.08,
        GlowIntensity.Bright => 0.45,
        _ => 0.25,
    };

    public static double PeakScale(GlowIntensity intensity) =>
        intensity == GlowIntensity.Bright ? 1.4 : 1.0;

    public static double CentreOpacity(GlowIntensity intensity, double glow) =>
        Math.Min(0.30 * glow * PeakScale(intensity), 0.5);
}

public static class LockClock
{
    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalHours >= 1)
            return $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        return $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    public static string FormatWait(TimeSpan wait)
    {
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        if (wait.TotalSeconds < 60) return $"{(int)wait.TotalSeconds}s";
        if (wait.TotalHours >= 1) return $"{(int)wait.TotalHours}h {(int)wait.Minutes}m";
        return $"{(int)wait.TotalMinutes}m";
    }
}

public static class FadePolicy
{
    public static readonly int[] Choices = [0, 1, 5, 10];

    public static TimeSpan? Delay(int minutes) => minutes is 1 or 5 or 10
        ? TimeSpan.FromMinutes(minutes)
        : null;
}

/// SetThreadExecutionState flags. Covered: keep the system awake, and let the display turn off.
public static class SleepPolicy
{
    public const uint Continuous = 0x80000000;
    public const uint SystemRequired = 0x00000001;
    public const uint DisplayRequired = 0x00000002;

    public static uint ExecutionState(bool covered) =>
        covered ? Continuous | SystemRequired : Continuous;

    public static bool KeepsSystemAwake(uint flags) =>
        (flags & Continuous) != 0 && (flags & SystemRequired) != 0;

    public static bool AllowsDisplaySleep(uint flags) => (flags & DisplayRequired) == 0;
}

public readonly record struct MonitorBounds(string Device, int X, int Y, int Width, int Height, bool Primary);

public static class ScreenLayout
{
    public static IReadOnlyList<MonitorBounds> Normalize(IEnumerable<MonitorBounds> screens) =>
        screens.OrderBy(s => s.X).ThenBy(s => s.Y).ThenBy(s => s.Device, StringComparer.Ordinal).ToArray();

    public static bool Same(IReadOnlyList<MonitorBounds> left, IReadOnlyList<MonitorBounds> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i]) return false;
        }
        return true;
    }
}

/// Three wrong passwords, then a 30 second quiet period. Windows Hello failures do not count.
public sealed class AuthRateLimit
{
    public const int MaxFailures = 3;
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    public int Failures { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }

    public bool Allows(DateTimeOffset now)
    {
        if (LockedUntil is { } until && now < until) return false;
        if (LockedUntil is not null)
        {
            Failures = 0;
            LockedUntil = null;
        }
        return true;
    }

    public void Failed(DateTimeOffset now)
    {
        Failures++;
        if (Failures >= MaxFailures) LockedUntil = now + Cooldown;
    }

    public void Succeeded()
    {
        Failures = 0;
        LockedUntil = null;
    }

    public void Reset()
    {
        Failures = 0;
        LockedUntil = null;
    }
}

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8,
}

public readonly record struct HotkeyChord(HotkeyModifiers Modifiers, int VirtualKey)
{
    public static HotkeyChord Default { get; } = new(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, 0x4C);

    public string Display
    {
        get
        {
            var parts = new List<string>(5);
            if (Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
            parts.Add(KeyName(VirtualKey));
            return string.Join("+", parts);
        }
    }

    public override string ToString() => Display;

    public bool Matches(int virtualKey, bool keyDown, bool ctrl, bool alt, bool shift, bool win)
    {
        if (!keyDown || virtualKey != VirtualKey || Modifiers == HotkeyModifiers.None) return false;
        return ctrl == Modifiers.HasFlag(HotkeyModifiers.Ctrl)
            && alt == Modifiers.HasFlag(HotkeyModifiers.Alt)
            && shift == Modifiers.HasFlag(HotkeyModifiers.Shift)
            && win == Modifiers.HasFlag(HotkeyModifiers.Win);
    }

    public static HotkeyChord ParseOrDefault(string? text) =>
        TryParse(text, out var chord) ? chord : Default;

    public static bool TryParse(string? text, out HotkeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        var mods = HotkeyModifiers.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= HotkeyModifiers.Ctrl;
                    break;
                case "alt":
                    mods |= HotkeyModifiers.Alt;
                    break;
                case "shift":
                    mods |= HotkeyModifiers.Shift;
                    break;
                case "win":
                case "windows":
                    mods |= HotkeyModifiers.Win;
                    break;
                default:
                    return false;
            }
        }
        if (mods == HotkeyModifiers.None) return false;
        if (!TryKey(parts[^1], out var vk)) return false;
        chord = new HotkeyChord(mods, vk);
        return true;
    }

    public static string KeyName(int virtualKey) => virtualKey switch
    {
        >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
        >= 0x30 and <= 0x39 => ((char)virtualKey).ToString(),
        >= 0x70 and <= 0x87 => "F" + (virtualKey - 0x70 + 1),
        0x20 => "Space",
        0x1B => "Esc",
        0x0D => "Enter",
        0x09 => "Tab",
        _ => "vk" + virtualKey,
    };

    private static bool TryKey(string name, out int virtualKey)
    {
        virtualKey = 0;
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                virtualKey = c;
                return true;
            }
        }
        if (name.Length > 1 && (name[0] == 'F' || name[0] == 'f') &&
            int.TryParse(name[1..], out var function) && function is >= 1 and <= 24)
        {
            virtualKey = 0x70 + function - 1;
            return true;
        }
        if (name.StartsWith("vk", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name[2..], out var raw) && raw is > 0 and < 256)
        {
            virtualKey = raw;
            return true;
        }
        switch (name.ToLowerInvariant())
        {
            case "space": virtualKey = 0x20; return true;
            case "esc":
            case "escape": virtualKey = 0x1B; return true;
            case "enter":
            case "return": virtualKey = 0x0D; return true;
            case "tab": virtualKey = 0x09; return true;
            default: return false;
        }
    }
}

public enum HookAction
{
    Pass,
    Swallow,
    Hotkey,
}

/// What a low-level hook should do. Ctrl+Alt+Del never arrives here; the policy says so.
public static class InputBlockPolicy
{
    public const int VkDelete = 0x2E;
    public const int VkTab = 0x09;
    public const int VkBack = 0x08;
    public const int VkReturn = 0x0D;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkShift = 0x10;
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;

    public static HookAction Decide(
        bool covered,
        bool passwordOpen,
        bool helloOpen,
        HotkeyChord hotkey,
        int virtualKey,
        bool keyDown,
        bool ctrl,
        bool alt,
        bool shift,
        bool win)
    {
        // The secure attention sequence is not delivered to hooks. If it ever is, do not swallow it
        // and do not pretend the cover held.
        if (ctrl && alt && virtualKey == VkDelete) return HookAction.Pass;

        if (hotkey.Matches(virtualKey, keyDown, ctrl, alt, shift, win)) return HookAction.Hotkey;

        if (!covered || helloOpen) return HookAction.Pass;
        if (passwordOpen && IsPasswordKey(virtualKey, ctrl, alt, win)) return HookAction.Pass;
        return HookAction.Swallow;
    }

    public static bool SwallowMouse(bool covered, bool helloOpen, bool overOurWindow) =>
        covered && !helloOpen && !overOurWindow;

    public static bool IsPasswordKey(int virtualKey, bool ctrl, bool alt, bool win)
    {
        if (ctrl || alt || win) return false;
        if (virtualKey is VkShift or VkLShift or VkRShift or VkBack or VkReturn or VkEscape or VkSpace or VkDelete or VkTab)
            return true;
        if (virtualKey is >= 0x30 and <= 0x39) return true;
        if (virtualKey is >= 0x41 and <= 0x5A) return true;
        if (virtualKey is >= 0x60 and <= 0x6F) return true;
        if (virtualKey is >= 0xBA and <= 0xDF) return true;
        if (virtualKey is 0x25 or 0x26 or 0x27 or 0x28) return true;
        return false;
    }
}

/// Shown in Settings → About and kept next to the hook policy so the limits stay in one place.
public static class CoverLimits
{
    public const string SecureAttention =
        "Ctrl+Alt+Del is handled by Windows itself. Lockpaw cannot swallow it, and it can open Task Manager.";

    public const string WinL =
        "Win+L may still lock the Windows session. The cover stays up underneath and is there when you sign back in.";

    public const string NoDriver =
        "Lockpaw uses low-level keyboard and mouse hooks, not a driver. A program running with higher privilege, or input injected below the hook, can get past it.";

    public const string NotSecurity =
        "This is a visual privacy cover, not a security lock. Signing out, shutting down, or ending Lockpaw uncovers the screens.";
}
