using System.Net.Http;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lockpaw;

internal sealed class LockController : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly List<CoverWindow> _covers = [];
    private readonly AgentPingQueue _queue = new();
    private readonly PingGate _gate = new();
    private readonly RelayThrottle _throttle = new();
    private readonly AuthRateLimit _auth = new();
    private readonly InputGuard _input;
    private readonly PingServer _pings = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _timer;
    private readonly EventWaitHandle _showSettings;
    private readonly System.Windows.Forms.NotifyIcon _tray;
    private readonly System.Windows.Forms.ToolStripMenuItem _toggle;
    private readonly System.Windows.Forms.ToolStripMenuItem _settingsItem;
    private readonly System.Windows.Forms.ToolStripMenuItem _quit;

    private IntPtr[] _handles = [];
    private IReadOnlyList<MonitorBounds> _layout = [];
    private LockState _state = LockState.Unlocked;
    private DateTimeOffset _lockedAt;
    private DateTimeOffset _lastActivity;
    private DateTimeOffset? _revealUntil;
    private bool _passwordOpen;
    private bool _helloOpen;
    private bool _black;
    private bool _sessionLocked;
    private bool _asleep;
    private string _error = "";
    private SettingsWindow? _settings;
    private bool _disposed;

    public LockController()
    {
        _dispatcher = System.Windows.Application.Current.Dispatcher;
        Settings = SettingsStore.Load(AppPaths.Settings);
        Secrets = SecretStore.Load(AppPaths.Secrets);
        _input = new InputGuard(_dispatcher)
        {
            Query = Snapshot,
            Hotkey = () => OnHotkey(),
            Activity = NoteActivity,
        };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        _showSettings = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Lockpaw.ShowSettings");

        _toggle = new System.Windows.Forms.ToolStripMenuItem("Cover screens", null, (_, _) => OnHotkey());
        _settingsItem = new System.Windows.Forms.ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings());
        _quit = new System.Windows.Forms.ToolStripMenuItem("Quit", null, (_, _) => Quit());
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(_toggle);
        menu.Items.Add(_settingsItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(_quit);
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = TrayArt.Icon,
            Visible = true,
            Text = "Lockpaw",
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) =>
        {
            if (IsCovered) OnHotkey();
            else ShowSettings();
        };
    }

    public AppSettings Settings { get; private set; }
    public RelaySecrets Secrets { get; private set; }
    public bool IsCovered => _state == LockState.Locked;
    public static string Version => typeof(LockController).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public void Start()
    {
        if (!_input.Ensure())
            AppLog.Write("The global hotkey hook did not install.");
        if (Settings.StartWithWindows) LoginStartup.Apply(true, AppPaths.Exe());
        _pings.Start(info => _dispatcher.InvokeAsync(() => OnPing(info)));
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        ThreadPool.RegisterWaitForSingleObject(_showSettings, (_, _) => _dispatcher.InvokeAsync(ShowSettings), null, Timeout.Infinite, false);
        UpdatePresence();
        if (!Settings.Welcomed)
        {
            _tray.ShowBalloonTip(6000, "Lockpaw", Settings.HotkeyChord.Display + " covers every screen. Right-click the paw for settings.", System.Windows.Forms.ToolTipIcon.Info);
            Settings.Welcomed = true;
            SettingsStore.Save(AppPaths.Settings, Settings);
        }
    }

    public void ShowSettings()
    {
        if (IsCovered || _disposed) return;
        if (_settings is { IsVisible: true })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(this);
        _settings.Show();
    }

    public void ApplySettings(AppSettings settings, RelaySecrets secrets)
    {
        settings.NtfyTopic = "";
        settings.WebhookUrl = "";
        Settings = settings;
        Secrets = secrets;
        SettingsStore.Save(AppPaths.Settings, settings);
        SecretStore.Save(AppPaths.Secrets, secrets);
        LoginStartup.Apply(settings.StartWithWindows, AppPaths.Exe());
    }

    public void ForceUnlock()
    {
        if (IsCovered) UnlockCore();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        if (IsCovered) UnlockCore();
        NativeMethods.SetThreadExecutionState(SleepPolicy.ExecutionState(false));
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _input.Dispose();
        _pings.Dispose();
        _http.Dispose();
        PresenceFile.Update(false);
        _tray.Visible = false;
        _tray.Dispose();
        _showSettings.Dispose();
    }

    private void OnHotkey()
    {
        if (!IsCovered) Lock();
        else if (Settings.RequireAuthentication) _ = HelloOn(Primary());
        else UnlockCore();
    }

    private void Lock()
    {
        if (!LockTransitions.Allows(_state, LockState.Locking)) return;
        _state = LockState.Locking;
        _settings?.Close();
        _lockedAt = DateTimeOffset.Now;
        _lastActivity = _lockedAt;
        _revealUntil = null;
        _queue.Clear();
        _gate.Reset();
        _throttle.Reset();
        _auth.Reset();
        _passwordOpen = false;
        _helloOpen = false;
        _black = false;
        _error = _input.Ensure() ? "" : "The keyboard hook did not install. Alt+F4 on this screen uncovers it.";
        ReplaceCovers(ScreenLayout.Normalize(ReadMonitors()));
        NativeMethods.SetThreadExecutionState(SleepPolicy.ExecutionState(true));
        _state = LockState.Locked;
        _timer.Start();
        UpdatePresence();
        UpdateTray();
        Apply();
    }

    private void UnlockCore()
    {
        if (_state is not (LockState.Locked or LockState.Locking)) return;
        _state = LockState.Unlocking;
        _timer.Stop();
        _passwordOpen = false;
        _helloOpen = false;
        _black = false;
        foreach (var cover in _covers) cover.Dispose();
        _covers.Clear();
        _handles = [];
        _layout = [];
        _queue.Clear();
        NativeMethods.SetThreadExecutionState(SleepPolicy.ExecutionState(false));
        _state = LockState.Unlocked;
        UpdatePresence();
        UpdateTray();
    }

    private void ReplaceCovers(IReadOnlyList<MonitorBounds> screens)
    {
        foreach (var cover in _covers) cover.Dispose();
        _covers.Clear();
        _layout = screens;
        foreach (var screen in screens)
        {
            _covers.Add(new CoverWindow(
                screen,
                window => _ = HelloOn(window),
                () => _dispatcher.InvokeAsync(OpenPassword),
                window =>
                {
                    var password = window.Password;
                    _dispatcher.InvokeAsync(() => SubmitPassword(password));
                },
                () => _dispatcher.InvokeAsync(ClosePassword),
                NoteActivity,
                () => _dispatcher.InvokeAsync(() =>
                {
                    if (!_input.Installed) UnlockCore();
                })));
        }
        _handles = _covers.Select(cover => cover.Handle).ToArray();
        foreach (var cover in _covers) cover.SetTopmost(!_helloOpen);
    }

    private async Task HelloOn(CoverWindow? window)
    {
        if (window is null || _helloOpen || !IsCovered) return;
        _helloOpen = true;
        _lastActivity = DateTimeOffset.Now;
        _black = false;
        foreach (var cover in _covers) cover.SetTopmost(false);
        Apply();
        var result = await WindowsHello.RequestAsync(window.Handle);
        await _dispatcher.InvokeAsync(() =>
        {
            _helloOpen = false;
            if (!IsCovered) return;
            foreach (var cover in _covers) cover.SetTopmost(true);
            if (result == HelloResult.Verified)
            {
                UnlockCore();
                return;
            }
            if (result == HelloResult.Unavailable)
            {
                _error = "Windows Hello isn't available on this PC. Use your password.";
                OpenPassword();
            }
            Apply();
        });
    }

    private void OpenPassword()
    {
        if (!IsCovered) return;
        _passwordOpen = true;
        _black = false;
        _lastActivity = DateTimeOffset.Now;
        Apply();
        Primary()?.FocusPassword();
    }

    private void ClosePassword()
    {
        _passwordOpen = false;
        Apply();
    }

    private void SubmitPassword(string password)
    {
        if (!IsCovered) return;
        if (string.IsNullOrEmpty(password)) return;
        var now = DateTimeOffset.Now;
        if (!_auth.Allows(now))
        {
            Apply();
            return;
        }
        if (AccountPassword.Check(password))
        {
            _auth.Succeeded();
            UnlockCore();
            return;
        }
        _auth.Failed(now);
        _error = _auth.Allows(DateTimeOffset.Now)
            ? "That password didn't match this Windows account."
            : "Too many attempts. Wait a moment.";
        Apply();
    }

    private void OnPing(Dictionary<string, string> info)
    {
        var now = DateTimeOffset.Now;
        var ping = AgentPing.From(info, now);
        var decision = PingDecision.Make(IsCovered ? LockState.Locked : LockState.Unlocked, Settings.PlaySound);
        var announce = PingIntake.Receive(ping, decision, _queue, _gate, now);
        if (!announce || !IsCovered) return;

        _black = false;
        _lastActivity = now;
        _revealUntil = now + TimeSpan.FromSeconds(PingTiming.PulseCount * PingTiming.PulsePeriod.TotalSeconds + 0.6);
        var tone = _queue.Tone;
        foreach (var cover in _covers) cover.Pulse(tone, Settings.GlowIntensity);
        _tray.ShowBalloonTip(5000, "Lockpaw", ping.Summary(true), System.Windows.Forms.ToolTipIcon.Info);
        if (decision.WithSound) NativeMethods.MessageBeep(0x40);
        if (_throttle.Allows(ping, now)) _ = SendRelay(ping);
        Apply();
    }

    private async Task SendRelay(AgentPing ping)
    {
        try
        {
            var request = WebhookRelay.Build(ping, new RelayConfig
            {
                Provider = Settings.RelayProvider,
                NtfyServer = string.IsNullOrWhiteSpace(Settings.NtfyServer) ? "https://ntfy.sh" : Settings.NtfyServer,
                NtfyTopic = Secrets.NtfyTopic,
                NtfyToken = Secrets.NtfyToken,
                PushoverUser = Secrets.PushoverUser,
                PushoverToken = Secrets.PushoverToken,
                WebhookUrl = Secrets.WebhookUrl,
                IncludeProject = Settings.RelayProjects,
            });
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Url);
            foreach (var header in request.Headers)
            {
                if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            message.Content = new ByteArrayContent(request.Body);
            if (request.Headers.TryGetValue("Content-Type", out var type))
                message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            await _http.SendAsync(message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or RelayNotConfiguredException or InvalidOperationException)
        {
            AppLog.Write("relay: " + ex.Message);
        }
    }

    private void Tick()
    {
        if (!IsCovered) return;
        var now = DateTimeOffset.Now;
        var fade = FadePolicy.Delay(Settings.FadeAfterMinutes);
        if (_passwordOpen && now - _lastActivity >= TimeSpan.FromSeconds(30)) _passwordOpen = false;
        var idle = fade is { } delay && !_passwordOpen && !_helloOpen && now - _lastActivity >= delay;
        var revealOver = _revealUntil is not { } until || now >= until;
        _black = idle && revealOver;
        if (!_input.Installed) _error = "The keyboard hook did not install. Alt+F4 on this screen uncovers it.";
        RebuildIfNeeded();
        NativeMethods.SetThreadExecutionState(SleepPolicy.ExecutionState(true));
        foreach (var cover in _covers.ToArray()) cover.SetTopmost(!_helloOpen);
        Apply();
    }

    private void NoteActivity()
    {
        if (!IsCovered || _helloOpen) return;
        _lastActivity = DateTimeOffset.Now;
        if (_black)
        {
            _black = false;
            Apply();
        }
    }

    private void Apply()
    {
        if (!IsCovered) return;
        var now = DateTimeOffset.Now;
        var rows = _queue.Rows.Take(3).Select(ping => new CoverRow(
            ping.Name(Settings.ShowProjects),
            LockClock.FormatWait(now - ping.ReceivedAt),
            AgentPingKinds.Status(ping.Kind))).ToArray();
        var extra = _queue.Rows.Count - rows.Length;
        var allowed = _auth.Allows(now);
        var cooldown = "";
        if (!allowed && _auth.LockedUntil is { } until)
            cooldown = "Too many attempts. Try again in " + Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds)) + "s.";
        var snapshot = new CoverSnapshot
        {
            Message = string.IsNullOrWhiteSpace(Settings.Message) ? "Covered. Your agents keep running." : Settings.Message,
            Elapsed = LockClock.FormatElapsed(now - _lockedAt),
            ShowTimer = Settings.ShowTimer,
            Tone = _queue.Tone,
            Glow = _queue.IsEmpty ? 0 : GlowStrength.RestLevel(Settings.GlowIntensity),
            Black = _black ? 1 : 0,
            Error = _error,
            PasswordOpen = _passwordOpen,
            HelloBusy = _helloOpen,
            CanSubmit = allowed && !_helloOpen,
            Cooldown = cooldown,
            Rows = rows,
            More = extra > 0 ? "and " + extra + " more" : "",
        };
        foreach (var cover in _covers) cover.Apply(snapshot);
    }

    private void RebuildIfNeeded()
    {
        var screens = ScreenLayout.Normalize(ReadMonitors());
        if (screens.Count == 0 || ScreenLayout.Same(screens, _layout)) return;
        ReplaceCovers(screens);
    }

    private static IEnumerable<MonitorBounds> ReadMonitors()
    {
        try
        {
            return System.Windows.Forms.Screen.AllScreens.Select(screen =>
                new MonitorBounds(screen.DeviceName, screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height, screen.Primary));
        }
        catch (Exception ex)
        {
            AppLog.Write("screens: " + ex.Message);
            return [];
        }
    }

    private CoverWindow? Primary() =>
        _covers.FirstOrDefault(cover => cover.Bounds.Primary) ?? _covers.FirstOrDefault();

    private InputSnapshot Snapshot() =>
        new(IsCovered, _passwordOpen, _helloOpen, Settings.HotkeyChord, _handles);

    private void UpdatePresence()
    {
        var present = new ClaudePresence.Signals(_state == LockState.Unlocked, _sessionLocked, _asleep).IsPresent;
        PresenceFile.Update(present);
    }

    private void UpdateTray()
    {
        _toggle.Text = IsCovered ? "Uncover" : "Cover screens";
        _settingsItem.Enabled = !IsCovered;
        _quit.Enabled = !IsCovered;
    }

    private void Quit()
    {
        if (IsCovered) return;
        System.Windows.Application.Current.Shutdown();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        _dispatcher.InvokeAsync(RebuildIfNeeded);

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _sessionLocked = true;
            if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                _sessionLocked = false;
                if (IsCovered)
                {
                    _input.Ensure();
                    ReplaceCovers(ScreenLayout.Normalize(ReadMonitors()));
                    NativeMethods.SetThreadExecutionState(SleepPolicy.ExecutionState(true));
                    Apply();
                }
            }
            UpdatePresence();
        });
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        _dispatcher.InvokeAsync(() =>
        {
            _asleep = e.Mode == PowerModes.Suspend;
            if (e.Mode == PowerModes.Resume && IsCovered)
            {
                _input.Ensure();
                NativeMethods.SetThreadExecutionState(SleepPolicy.ExecutionState(true));
            }
            UpdatePresence();
        });
    }
}

internal static class TrayArt
{
    private static readonly System.Drawing.Bitmap Bitmap = Draw();
    public static readonly System.Drawing.Icon Icon = System.Drawing.Icon.FromHandle(Bitmap.GetHicon());

    private static System.Drawing.Bitmap Draw()
    {
        var bitmap = new System.Drawing.Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.Clear(System.Drawing.Color.Transparent);
        using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 0, 212, 170));
        graphics.FillEllipse(brush, 8, 16, 16, 12);
        graphics.FillEllipse(brush, 4, 8, 7, 7);
        graphics.FillEllipse(brush, 12, 4, 8, 7);
        graphics.FillEllipse(brush, 21, 8, 7, 7);
        return bitmap;
    }
}
