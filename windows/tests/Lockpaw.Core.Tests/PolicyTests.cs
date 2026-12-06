using Xunit;

namespace Lockpaw.Tests;

public class PolicyTests
{
    [Fact]
    public void LockTransitions_onlyFollowTheStateMachine()
    {
        Assert.True(LockTransitions.Allows(LockState.Unlocked, LockState.Locking));
        Assert.True(LockTransitions.Allows(LockState.Locking, LockState.Locked));
        Assert.True(LockTransitions.Allows(LockState.Locked, LockState.Unlocking));
        Assert.True(LockTransitions.Allows(LockState.Unlocking, LockState.Unlocked));
        Assert.True(LockTransitions.Allows(LockState.Unlocking, LockState.Locked));
        Assert.False(LockTransitions.Allows(LockState.Unlocked, LockState.Locked));
        Assert.False(LockTransitions.Allows(LockState.Locked, LockState.Unlocked));
    }

    [Fact]
    public void Sleep_holdsTheSystemAndLetsTheDisplayTurnOff()
    {
        var covered = SleepPolicy.ExecutionState(true);
        var open = SleepPolicy.ExecutionState(false);
        Assert.True(SleepPolicy.KeepsSystemAwake(covered));
        Assert.True(SleepPolicy.AllowsDisplaySleep(covered));
        Assert.False(SleepPolicy.KeepsSystemAwake(open));
        Assert.True(SleepPolicy.AllowsDisplaySleep(open));
        Assert.Equal(0u, covered & SleepPolicy.DisplayRequired);
    }

    [Fact]
    public void Hotkey_parsesAndMatchesExactly()
    {
        var chord = HotkeyChord.ParseOrDefault("Ctrl+Shift+L");
        Assert.Equal(HotkeyChord.Default, chord);
        Assert.Equal("Ctrl+Shift+L", chord.Display);
        Assert.True(chord.Matches(0x4C, true, ctrl: true, alt: false, shift: true, win: false));
        Assert.False(chord.Matches(0x4C, false, true, false, true, false));
        Assert.False(chord.Matches(0x4C, true, true, true, true, false));
        Assert.False(chord.Matches(0x4B, true, true, false, true, false));
        Assert.Equal("Ctrl+Shift+L", HotkeyChord.ParseOrDefault("shift+ctrl+l").Display);
        Assert.Equal(HotkeyChord.Default, HotkeyChord.ParseOrDefault("L"));
        Assert.Equal(HotkeyChord.Default, HotkeyChord.ParseOrDefault(null));
        Assert.Equal("Ctrl+Alt+F5", new HotkeyChord(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, 0x74).Display);
    }

    [Fact]
    public void Input_swallowsWhileCovered_andNeverClaimsCtrlAltDel()
    {
        var hotkey = HotkeyChord.Default;
        Assert.Equal(HookAction.Pass, InputBlockPolicy.Decide(false, false, false, hotkey, 0x41, true, false, false, false, false));
        Assert.Equal(HookAction.Hotkey, InputBlockPolicy.Decide(false, false, false, hotkey, 0x4C, true, true, false, true, false));
        Assert.Equal(HookAction.Hotkey, InputBlockPolicy.Decide(true, false, false, hotkey, 0x4C, true, true, false, true, false));
        Assert.Equal(HookAction.Swallow, InputBlockPolicy.Decide(true, false, false, hotkey, 0x41, true, false, false, false, false));
        Assert.Equal(HookAction.Swallow, InputBlockPolicy.Decide(true, false, false, hotkey, 0x5B, true, false, false, false, true));
        Assert.Equal(HookAction.Pass, InputBlockPolicy.Decide(true, true, false, hotkey, 0x41, true, false, false, false, false));
        Assert.Equal(HookAction.Pass, InputBlockPolicy.Decide(true, true, false, hotkey, InputBlockPolicy.VkBack, true, false, false, false, false));
        Assert.Equal(HookAction.Swallow, InputBlockPolicy.Decide(true, true, false, hotkey, 0x09, true, true, false, false, false));
        Assert.Equal(HookAction.Swallow, InputBlockPolicy.Decide(true, true, false, hotkey, 0x5B, true, false, false, false, true));
        Assert.Equal(HookAction.Pass, InputBlockPolicy.Decide(true, false, true, hotkey, 0x41, true, false, false, false, false));
        Assert.Equal(HookAction.Pass, InputBlockPolicy.Decide(true, false, false, hotkey, InputBlockPolicy.VkDelete, true, true, true, false, false));
        Assert.True(InputBlockPolicy.SwallowMouse(true, false, false));
        Assert.False(InputBlockPolicy.SwallowMouse(true, false, true));
        Assert.False(InputBlockPolicy.SwallowMouse(true, true, false));
        Assert.False(InputBlockPolicy.SwallowMouse(false, false, false));
        Assert.Contains("Ctrl+Alt+Del", CoverLimits.SecureAttention);
        Assert.Contains("Win+L", CoverLimits.WinL);
    }

    [Fact]
    public void Screens_auth_fade_andSettingsRoundTrip()
    {
        var primary = new MonitorBounds(@"\\.\DISPLAY1", 0, 0, 1920, 1080, true);
        var left = new MonitorBounds(@"\\.\DISPLAY2", -1920, 0, 1920, 1080, false);
        var normalized = ScreenLayout.Normalize([primary, left]);
        Assert.Equal(left, normalized[0]);
        Assert.True(ScreenLayout.Same(normalized, ScreenLayout.Normalize([left, primary])));
        Assert.False(ScreenLayout.Same(normalized, [primary]));

        var limit = new AuthRateLimit();
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(limit.Allows(now));
        limit.Failed(now);
        limit.Failed(now);
        Assert.True(limit.Allows(now));
        limit.Failed(now);
        Assert.False(limit.Allows(now.AddSeconds(29)));
        Assert.True(limit.Allows(now.AddSeconds(30)));
        Assert.Equal(0, limit.Failures);
        limit.Failed(now);
        limit.Succeeded();
        Assert.Equal(0, limit.Failures);

        Assert.Equal(TimeSpan.FromMinutes(5), FadePolicy.Delay(5));
        Assert.Null(FadePolicy.Delay(0));
        Assert.Null(FadePolicy.Delay(3));
        Assert.Equal(GlowIntensity.Normal, GlowStrength.Parse(null));
        Assert.Equal(0.45, GlowStrength.RestLevel(GlowIntensity.Bright));
        Assert.Equal("1:05", LockClock.FormatElapsed(TimeSpan.FromSeconds(65)));
        Assert.Equal("1:02:03", LockClock.FormatElapsed(new TimeSpan(1, 2, 3)));
        Assert.Equal("12s", LockClock.FormatWait(TimeSpan.FromSeconds(12)));
        Assert.Equal("3m", LockClock.FormatWait(TimeSpan.FromMinutes(3)));

        var dir = Path.Combine(Path.GetTempPath(), "lockpaw-settings-" + Guid.NewGuid().ToString("n"));
        var path = Path.Combine(dir, "settings.json");
        var settings = new AppSettings { Hotkey = "Ctrl+Alt+K", StartWithWindows = true, Message = "Away", Glow = "bright", FadeAfterMinutes = 10 };
        SettingsStore.Save(path, settings);
        var loaded = SettingsStore.Load(path);
        Assert.Equal("Ctrl+Alt+K", loaded.Hotkey);
        Assert.True(loaded.StartWithWindows);
        Assert.Equal("Away", loaded.Message);
        Assert.Equal(GlowIntensity.Bright, loaded.GlowIntensity);
        Assert.Equal(10, loaded.FadeAfterMinutes);
        File.WriteAllText(path, "{not json");
        Assert.Equal("Ctrl+Shift+L", SettingsStore.Load(path).Hotkey);
        Directory.Delete(dir, true);

        Assert.False(new ClaudePresence.Signals(false, false, false).IsPresent);
        Assert.False(new ClaudePresence.Signals(true, true, false).IsPresent);
        Assert.True(new ClaudePresence.Signals(true, false, false).IsPresent);
    }
}
