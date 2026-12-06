using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Lockpaw;

internal readonly record struct CoverRow(string Name, string Wait, AgentPingStatus Status);

internal sealed class CoverSnapshot
{
    public string Message { get; init; } = "";
    public string Elapsed { get; init; } = "";
    public bool ShowTimer { get; init; } = true;
    public GlowTone Tone { get; init; } = GlowTone.Teal;
    public double Glow { get; init; }
    public double Black { get; init; }
    public string Error { get; init; } = "";
    public bool PasswordOpen { get; init; }
    public bool HelloBusy { get; init; }
    public bool CanSubmit { get; init; } = true;
    public string Cooldown { get; init; } = "";
    public IReadOnlyList<CoverRow> Rows { get; init; } = [];
    public string More { get; init; } = "";
}

/// One full-screen cover. Every monitor gets the same large lock screen, so a TV that is
/// not the primary display is still readable from across the room.
internal sealed class CoverWindow : IDisposable
{
    private readonly HwndSource _source;
    private readonly Action _activity;
    private readonly Action _altF4;
    private readonly Rectangle _glow = new();
    private readonly Rectangle _fade = new();
    private readonly TextBlock _message = new();
    private readonly TextBlock _elapsed = new();
    private readonly TextBlock _error = new();
    private readonly TextBlock _more = new();
    private readonly StackPanel _rows = new();
    private readonly StackPanel _actions = new();
    private readonly StackPanel _passwordPanel = new();
    private readonly PasswordBox _password = new();
    private readonly Button _hello;
    private readonly RadialGradientBrush _glowBrush = new();
    private bool _animating;
    private bool _disposed;
    private int _pulse;
    private string _rowSignature = "";
    private bool _passwordWasOpen;
    private double _black = -1;

    public CoverWindow(
        MonitorBounds bounds,
        Action<CoverWindow> hello,
        Action openPassword,
        Action<CoverWindow> submitPassword,
        Action cancel,
        Action activity,
        Action altF4)
    {
        Bounds = bounds;
        _activity = activity;
        _altF4 = altF4;
        var parameters = new HwndSourceParameters("Lockpaw")
        {
            WindowStyle = NativeMethods.WsPopup | NativeMethods.WsVisible | NativeMethods.WsClipSiblings,
            ExtendedWindowStyle = NativeMethods.WsExTopmost | NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate,
            PositionX = bounds.X,
            PositionY = bounds.Y,
            Width = Math.Max(bounds.Width, 100),
            Height = Math.Max(bounds.Height, 100),
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
        _hello = Button("Unlock with Windows Hello", primary: true);
        _hello.Click += (_, _) => hello(this);
        var usePassword = Button("Use password", primary: false);
        usePassword.Click += (_, _) => openPassword();
        _actions.Orientation = Orientation.Horizontal;
        _actions.HorizontalAlignment = HorizontalAlignment.Center;
        _actions.Children.Add(_hello);
        _actions.Children.Add(usePassword);

        var unlock = Button("Unlock", primary: true);
        unlock.Click += (_, _) => submitPassword(this);
        var back = Button("Cancel", primary: false);
        back.Click += (_, _) => cancel();
        _password.FontSize = 36;
        _password.FontFamily = new FontFamily("Segoe UI");
        _password.MinHeight = 76;
        _password.Width = 760;
        _password.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x17));
        _password.Foreground = Brushes.White;
        _password.CaretBrush = Brushes.White;
        _password.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255));
        _password.Padding = new Thickness(16, 8, 16, 8);
        _password.Margin = new Thickness(0, 0, 0, 18);
        _password.KeyDown += (_, e) =>
        {
            activity();
            if (e.Key == Key.Enter) submitPassword(this);
            if (e.Key == Key.Escape) cancel();
        };
        var passwordButtons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        passwordButtons.Children.Add(unlock);
        passwordButtons.Children.Add(back);
        _passwordPanel.Children.Add(_password);
        _passwordPanel.Children.Add(passwordButtons);
        _passwordPanel.Visibility = Visibility.Collapsed;
        _passwordPanel.HorizontalAlignment = HorizontalAlignment.Center;

        _source.RootVisual = Build();
    }

    public MonitorBounds Bounds { get; }
    public IntPtr Handle => _source.Handle;
    public string Password => _password.Password;

    public void Apply(CoverSnapshot snapshot)
    {
        if (_disposed) return;
        _message.Text = snapshot.Message;
        _elapsed.Text = snapshot.Elapsed;
        _elapsed.Visibility = snapshot.ShowTimer ? Visibility.Visible : Visibility.Collapsed;
        _error.Text = string.IsNullOrEmpty(snapshot.Cooldown) ? snapshot.Error : snapshot.Cooldown;
        _error.Visibility = string.IsNullOrEmpty(_error.Text) ? Visibility.Collapsed : Visibility.Visible;
        _hello.IsEnabled = snapshot.CanSubmit && !snapshot.HelloBusy;
        _hello.Content = snapshot.HelloBusy ? "Waiting for Windows Hello…" : "Unlock with Windows Hello";
        if (snapshot.PasswordOpen && !_passwordWasOpen) _password.Clear();
        _passwordWasOpen = snapshot.PasswordOpen;
        _passwordPanel.Visibility = snapshot.PasswordOpen ? Visibility.Visible : Visibility.Collapsed;
        _actions.Visibility = snapshot.PasswordOpen ? Visibility.Collapsed : Visibility.Visible;
        PaintGlow(snapshot.Tone);
        if (!_animating) _glow.Opacity = snapshot.Glow;
        if (Math.Abs(_black - snapshot.Black) > 0.01)
        {
            _black = snapshot.Black;
            _fade.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(snapshot.Black, TimeSpan.FromMilliseconds(450)));
            _fade.IsHitTestVisible = snapshot.Black > 0.5;
        }
        var signature = snapshot.More + "\n" + string.Join("\n", snapshot.Rows.Select(row => row.Status + row.Name + row.Wait));
        if (signature != _rowSignature)
        {
            _rowSignature = signature;
            _rows.Children.Clear();
            foreach (var row in snapshot.Rows) _rows.Children.Add(Row(row));
            _more.Text = snapshot.More;
            _more.Visibility = string.IsNullOrEmpty(snapshot.More) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public void Pulse(GlowTone tone, GlowIntensity intensity)
    {
        if (_disposed) return;
        var generation = ++_pulse;
        PaintGlow(tone);
        var rest = GlowStrength.RestLevel(intensity);
        var peak = Math.Min(0.95, rest * 2.6 * GlowStrength.PeakScale(intensity));
        _animating = true;
        var animation = new DoubleAnimation(rest, peak, TimeSpan.FromSeconds(PingTiming.PulsePeriod.TotalSeconds / 2))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(PingTiming.PulseCount),
        };
        animation.Completed += (_, _) =>
        {
            if (generation != _pulse || _disposed) return;
            _animating = false;
            _glow.Opacity = rest;
        };
        _glow.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    public void FocusPassword()
    {
        var style = NativeMethods.GetExStyle(Handle);
        NativeMethods.SetExStyle(Handle, style & ~NativeMethods.WsExNoActivate);
        NativeMethods.SetForegroundWindow(Handle);
        _password.Focus();
    }

    public void SetTopmost(bool topmost)
    {
        if (_disposed) return;
        NativeMethods.SetWindowPos(
            Handle,
            topmost ? NativeMethods.HwndTopmost : NativeMethods.HwndNotTopmost,
            Bounds.X, Bounds.Y, Math.Max(Bounds.Width, 100), Math.Max(Bounds.Height, 100),
            NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source.Dispose();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // If the low-level hook is not installed, Alt+F4 still reaches this window.
        // Dismissing is the way back to the keyboard.
        if (msg == NativeMethods.WmSysKeyDown && wParam == new IntPtr(NativeMethods.VkF4))
        {
            _altF4();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private UIElement Build()
    {
        var background = new SolidColorBrush(Color.FromRgb(0x05, 0x08, 0x07));
        _glowBrush.GradientOrigin = new Point(0.5, 0.42);
        _glowBrush.Center = new Point(0.5, 0.42);
        _glowBrush.RadiusX = 0.62;
        _glowBrush.RadiusY = 0.72;
        _glow.Fill = _glowBrush;
        _glow.IsHitTestVisible = false;
        _glow.Opacity = 0;
        _fade.Fill = Brushes.Black;
        _fade.Opacity = 0;
        _fade.IsHitTestVisible = false;
        _fade.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _activity();
        };

        _message.FontFamily = new FontFamily("Segoe UI");
        _message.FontSize = 64;
        _message.FontWeight = FontWeights.SemiBold;
        _message.Foreground = Brushes.White;
        _message.TextAlignment = TextAlignment.Center;
        _message.TextWrapping = TextWrapping.Wrap;
        _message.MaxWidth = 1400;
        _message.Margin = new Thickness(0, 28, 0, 8);

        _elapsed.FontFamily = new FontFamily("Consolas");
        _elapsed.FontSize = 108;
        _elapsed.Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255));
        _elapsed.HorizontalAlignment = HorizontalAlignment.Center;
        _elapsed.Margin = new Thickness(0, 8, 0, 20);

        _rows.Margin = new Thickness(0, 8, 0, 8);
        _more.FontFamily = new FontFamily("Segoe UI");
        _more.FontSize = 32;
        _more.Foreground = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255));
        _more.HorizontalAlignment = HorizontalAlignment.Center;

        _error.FontFamily = new FontFamily("Segoe UI");
        _error.FontSize = 28;
        _error.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB4, 0xAB));
        _error.TextAlignment = TextAlignment.Center;
        _error.TextWrapping = TextWrapping.Wrap;
        _error.MaxWidth = 1200;
        _error.Margin = new Thickness(0, 12, 0, 0);
        _error.Visibility = Visibility.Collapsed;

        var center = new StackPanel { VerticalAlignment = System.Windows.VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        center.Children.Add(Paw());
        center.Children.Add(_message);
        center.Children.Add(_elapsed);
        center.Children.Add(_rows);
        center.Children.Add(_more);
        center.Children.Add(_error);

        var page = new Grid { Width = 1600, Height = 900 };
        page.Children.Add(center);
        var bottom = new StackPanel { VerticalAlignment = System.Windows.VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 36) };
        bottom.Children.Add(_actions);
        bottom.Children.Add(_passwordPanel);
        page.Children.Add(bottom);

        var box = new Viewbox { Child = page, Stretch = Stretch.Uniform };
        var root = new Grid { Background = background, Cursor = Cursors.None };
        root.Children.Add(_glow);
        root.Children.Add(box);
        root.Children.Add(_fade);
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Ideal);
        return root;
    }

    private void PaintGlow(GlowTone tone)
    {
        var color = tone == GlowTone.Amber ? Color.FromRgb(0xFF, 0x9F, 0x43) : Color.FromRgb(0x00, 0xD4, 0xAA);
        _glowBrush.GradientStops.Clear();
        _glowBrush.GradientStops.Add(new GradientStop(color, 0));
        _glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(150, color.R, color.G, color.B), 0.35));
        _glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
    }

    private static UIElement Paw()
    {
        var teal = new SolidColorBrush(Color.FromRgb(0x00, 0xD4, 0xAA));
        var canvas = new Canvas { Width = 220, Height = 180, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        canvas.Children.Add(Pad(teal, 70, 78, 80, 64));
        canvas.Children.Add(Pad(teal, 28, 36, 40, 34));
        canvas.Children.Add(Pad(teal, 78, 12, 44, 36));
        canvas.Children.Add(Pad(teal, 132, 28, 40, 34));
        canvas.Children.Add(Pad(teal, 168, 70, 32, 28));
        return canvas;
    }

    private static Ellipse Pad(Brush fill, double x, double y, double w, double h)
    {
        var ellipse = new Ellipse { Fill = fill, Width = w, Height = h };
        Canvas.SetLeft(ellipse, x);
        Canvas.SetTop(ellipse, y);
        return ellipse;
    }

    private static FrameworkElement Row(CoverRow row)
    {
        var color = row.Status switch
        {
            AgentPingStatus.Waiting => Color.FromRgb(0xFF, 0x9F, 0x43),
            AgentPingStatus.Error => Color.FromRgb(0xFF, 0x3B, 0x30),
            _ => Color.FromRgb(0x00, 0xD4, 0xAA),
        };
        var line = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) };
        line.Children.Add(new Ellipse { Width = 18, Height = 18, Fill = new SolidColorBrush(color), Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = System.Windows.VerticalAlignment.Center });
        line.Children.Add(new TextBlock
        {
            Text = row.Name,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 40,
            Foreground = Brushes.White,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        });
        line.Children.Add(new TextBlock
        {
            Text = row.Wait,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 36,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            Margin = new Thickness(28, 0, 0, 0),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        });
        return line;
    }

    private static Button Button(string text, bool primary)
    {
        var button = new Button
        {
            Content = text,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 32,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Background = primary
                ? new SolidColorBrush(Color.FromRgb(0x00, 0x8A, 0x6E))
                : new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(36, 16, 36, 16),
            Margin = new Thickness(14, 8, 14, 8),
            MinWidth = 340,
            MinHeight = 84,
            Cursor = Cursors.Hand,
            Template = DarkTemplate(),
        };
        return button;
    }

    private static ControlTemplate DarkTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(18));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        border.AppendChild(presenter);
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }
}
