using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Lockpaw;

internal sealed class SettingsWindow : Window
{
    private readonly LockController _controller;
    private readonly TextBox _hotkey = new() { FontSize = 16, MinWidth = 180, IsReadOnly = true };
    private readonly CheckBox _startup = new() { Content = "Start with Windows" };
    private readonly CheckBox _require = new() { Content = "Require Windows Hello or password to uncover" };
    private readonly TextBox _message = new() { FontSize = 16, AcceptsReturn = true, MinHeight = 72, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _timer = new() { Content = "Show the elapsed timer" };
    private readonly ComboBox _glow = new() { FontSize = 16 };
    private readonly ComboBox _fade = new() { FontSize = 16 };
    private readonly CheckBox _projects = new() { Content = "Show project names on the cover" };
    private readonly CheckBox _sound = new() { Content = "Play a sound when an agent pings" };
    private readonly CheckBox _presence = new() { Content = "Claude phone pushes only while you're away" };
    private readonly ComboBox _relay = new() { FontSize = 16 };
    private readonly TextBox _ntfyServer = new() { FontSize = 16 };
    private readonly TextBox _ntfyTopic = new() { FontSize = 16 };
    private readonly PasswordBox _ntfyToken = new() { FontSize = 16 };
    private readonly PasswordBox _pushoverUser = new() { FontSize = 16 };
    private readonly PasswordBox _pushoverToken = new() { FontSize = 16 };
    private readonly TextBox _webhook = new() { FontSize = 16 };
    private readonly CheckBox _relayProjects = new() { Content = "Include the project name in the phone ping" };
    private readonly TextBox _output = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
    private readonly StackPanel _ntfyPanel = new();
    private readonly StackPanel _pushoverPanel = new();
    private readonly StackPanel _webhookPanel = new();
    private bool _recording;
    private Button? _record;

    public SettingsWindow(LockController controller)
    {
        _controller = controller;
        Title = "Lockpaw Settings";
        Width = 680;
        Height = 740;
        MinWidth = 560;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = System.Windows.Media.Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 15;
        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            TrayArt.Icon.Handle,
            Int32Rect.Empty,
            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

        var settings = controller.Settings;
        var secrets = controller.Secrets;
        _hotkey.Text = settings.HotkeyChord.Display;
        _startup.IsChecked = settings.StartWithWindows;
        _require.IsChecked = settings.RequireAuthentication;
        _message.Text = settings.Message;
        _timer.IsChecked = settings.ShowTimer;
        foreach (var glow in new[] { "Subtle", "Normal", "Bright" }) _glow.Items.Add(glow);
        _glow.SelectedIndex = settings.GlowIntensity switch
        {
            GlowIntensity.Subtle => 0,
            GlowIntensity.Bright => 2,
            _ => 1,
        };
        foreach (var fade in new[] { "Off", "1 minute", "5 minutes", "10 minutes" }) _fade.Items.Add(fade);
        _fade.SelectedIndex = settings.FadeAfterMinutes switch { 1 => 1, 5 => 2, 10 => 3, _ => 0 };
        _projects.IsChecked = settings.ShowProjects;
        _sound.IsChecked = settings.PlaySound;
        foreach (var relay in new[] { "Off", "ntfy", "Pushover", "Webhook" }) _relay.Items.Add(relay);
        _relay.SelectedIndex = settings.RelayProvider switch
        {
            RelayProvider.Ntfy => 1,
            RelayProvider.Pushover => 2,
            RelayProvider.Webhook => 3,
            _ => 0,
        };
        _relay.SelectionChanged += (_, _) => ShowRelay();
        _ntfyServer.Text = string.IsNullOrWhiteSpace(settings.NtfyServer) ? "https://ntfy.sh" : settings.NtfyServer;
        _ntfyTopic.Text = secrets.NtfyTopic;
        _ntfyToken.Password = secrets.NtfyToken;
        _pushoverUser.Password = secrets.PushoverUser;
        _pushoverToken.Password = secrets.PushoverToken;
        _webhook.Text = secrets.WebhookUrl;
        _relayProjects.IsChecked = settings.RelayProjects;

        var tabs = new TabControl { Margin = new Thickness(12) };
        tabs.Items.Add(new TabItem { Header = "General", Content = General() });
        tabs.Items.Add(new TabItem { Header = "Lock Screen", Content = LockScreen() });
        tabs.Items.Add(new TabItem { Header = "Agents", Content = Agents() });
        tabs.Items.Add(new TabItem { Header = "About", Content = About() });
        Content = tabs;
        ShowRelay();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private UIElement General()
    {
        _record = new Button { Content = "Record", MinWidth = 100, Margin = new Thickness(8, 0, 0, 0) };
        _record.Click += (_, _) =>
        {
            _recording = true;
            _record!.Content = "Press keys…";
        };
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
        row.Children.Add(_hotkey);
        row.Children.Add(_record);
        return Page(
            Label("Shortcut"),
            row,
            Note("Default is Ctrl+Shift+L. The same shortcut covers and uncovers. It is not shown on the cover."),
            _startup,
            _require,
            Note("Windows Hello is the button on the cover. The password field checks the signed-in Windows account."),
            Note("While the screens are covered, Windows stays awake. The displays can still turn off on their own."),
            SaveButton());
    }

    private UIElement LockScreen() => Page(
        Label("Message"),
        _message,
        _timer,
        Label("Glow"),
        _glow,
        Label("Fade to black"),
        _fade,
        Note("The type is large on purpose, so a TV across the room stays readable. Every display shows this screen."),
        SaveButton());

    private UIElement Agents()
    {
        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 8, 0, 8) };
        foreach (var agent in new[] { "claude", "codex", "gemini", "cursor", "copilot", "aider" })
        {
            var name = agent;
            var button = new Button { Content = AgentPing.DisplayName(name), Margin = new Thickness(4), MinHeight = 36 };
            button.Click += async (_, _) =>
            {
                var args = "install-hook " + name;
                if (name == "claude" && _presence.IsChecked == true) args += " --presence";
                await RunCli(args);
            };
            grid.Children.Add(button);
        }
        var cli = new Button { Content = "Install the lockpaw command", HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        cli.Click += async (_, _) => await RunCli("install-cli");
        var topic = new Button { Content = "New ntfy topic", Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        topic.Click += (_, _) => _ntfyTopic.Text = WebhookRelay.RandomTopic();
        _ntfyPanel.Children.Add(Label("ntfy server"));
        _ntfyPanel.Children.Add(_ntfyServer);
        _ntfyPanel.Children.Add(Label("Topic"));
        _ntfyPanel.Children.Add(_ntfyTopic);
        _ntfyPanel.Children.Add(topic);
        _ntfyPanel.Children.Add(Label("Access token, if the server wants one"));
        _ntfyPanel.Children.Add(_ntfyToken);
        _pushoverPanel.Children.Add(Label("User key"));
        _pushoverPanel.Children.Add(_pushoverUser);
        _pushoverPanel.Children.Add(Label("API token"));
        _pushoverPanel.Children.Add(_pushoverToken);
        _webhookPanel.Children.Add(Label("Webhook URL"));
        _webhookPanel.Children.Add(_webhook);

        return Page(
            Label("Connect an agent"),
            Note("This writes the same hooks as the Mac app and saves a .bak beside any file it edits."),
            grid,
            _presence,
            cli,
            _output,
            _projects,
            _sound,
            Label("Send pings to your phone"),
            _relay,
            _ntfyPanel,
            _pushoverPanel,
            _webhookPanel,
            _relayProjects,
            Note("A ping carries the agent, what happened, and the project name only if you opt in. Never a path or a session id."),
            SaveButton());
    }

    private UIElement About()
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 15,
            Margin = new Thickness(0, 8, 0, 8),
            Text =
                "Lockpaw " + LockController.Version + " for Windows.\n\n" +
                "Cover the screens while agents, builds and downloads keep running. The cover glows amber when an agent is waiting and teal when it is done.\n\n" +
                CoverLimits.SecureAttention + "\n\n" +
                CoverLimits.WinL + "\n\n" +
                CoverLimits.NoDriver + "\n\n" +
                CoverLimits.NotSecurity + "\n\n" +
                "Windows Hello asks for a fingerprint, face or PIN. The password field checks the signed-in Windows account password. A Microsoft account PIN is not that password.\n\n" +
                "MIT licensed. The Mac app this follows is also MIT.",
        };
        return Page(text);
    }

    private void ShowRelay()
    {
        _ntfyPanel.Visibility = _relay.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _pushoverPanel.Visibility = _relay.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        _webhookPanel.Visibility = _relay.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Button SaveButton()
    {
        var button = new Button { Content = "Save", HorizontalAlignment = System.Windows.HorizontalAlignment.Left, MinWidth = 120, MinHeight = 36, Margin = new Thickness(0, 16, 0, 8) };
        button.Click += (_, _) => Save();
        return button;
    }

    private void Save()
    {
        if (!HotkeyChord.TryParse(_hotkey.Text, out var chord))
        {
            MessageBox.Show(this, "Use a shortcut with Ctrl, Alt, Shift, or the Windows key.", "Lockpaw");
            return;
        }
        var settings = _controller.Settings;
        settings.Hotkey = chord.Display;
        settings.StartWithWindows = _startup.IsChecked == true;
        settings.RequireAuthentication = _require.IsChecked == true;
        settings.Message = _message.Text.Trim();
        settings.ShowTimer = _timer.IsChecked == true;
        settings.Glow = _glow.SelectedIndex switch { 0 => "subtle", 2 => "bright", _ => "normal" };
        settings.FadeAfterMinutes = _fade.SelectedIndex switch { 1 => 1, 2 => 5, 3 => 10, _ => 0 };
        settings.ShowProjects = _projects.IsChecked == true;
        settings.PlaySound = _sound.IsChecked == true;
        settings.Relay = _relay.SelectedIndex switch { 1 => "ntfy", 2 => "pushover", 3 => "webhook", _ => "off" };
        settings.NtfyServer = _ntfyServer.Text.Trim();
        settings.RelayProjects = _relayProjects.IsChecked == true;
        var secrets = new RelaySecrets
        {
            NtfyTopic = _ntfyTopic.Text.Trim(),
            NtfyToken = _ntfyToken.Password,
            PushoverUser = _pushoverUser.Password,
            PushoverToken = _pushoverToken.Password,
            WebhookUrl = _webhook.Text.Trim(),
        };
        try
        {
            _controller.ApplySettings(settings, secrets);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Lockpaw");
            return;
        }
        MessageBox.Show(this, "Saved.", "Lockpaw");
    }

    private async Task RunCli(string args)
    {
        _output.AppendText("> lockpaw " + args + Environment.NewLine);
        try
        {
            var start = new ProcessStartInfo(AppPaths.Exe(), args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(start);
            if (process is null) return;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (!string.IsNullOrEmpty(stdout)) _output.AppendText(stdout);
            if (!string.IsNullOrEmpty(stderr)) _output.AppendText(stderr);
            if (process.ExitCode != 0 || stdout.Contains('⚠'))
                _output.AppendText("(Lockpaw did not finish that setup.)" + Environment.NewLine);
        }
        catch (Exception ex)
        {
            _output.AppendText(ex.Message + Environment.NewLine);
        }
        _output.ScrollToEnd();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_recording) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;
        _recording = false;
        if (_record is not null) _record.Content = "Record";
        if (key == Key.Escape)
        {
            _hotkey.Text = _controller.Settings.HotkeyChord.Display;
            return;
        }
        var mods = HotkeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= HotkeyModifiers.Ctrl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= HotkeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= HotkeyModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= HotkeyModifiers.Win;
        if (mods == HotkeyModifiers.None)
        {
            MessageBox.Show(this, "Include Ctrl, Alt, Shift, or the Windows key.", "Lockpaw");
            return;
        }
        var chord = new HotkeyChord(mods, KeyInterop.VirtualKeyFromKey(key));
        _hotkey.Text = chord.Display;
    }

    private static UIElement Page(params UIElement[] children)
    {
        var stack = new StackPanel { Margin = new Thickness(16) };
        foreach (var child in children) stack.Children.Add(child);
        return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 12, 0, 4),
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x44, 0x44, 0x44)),
        Margin = new Thickness(0, 4, 0, 4),
    };
}
