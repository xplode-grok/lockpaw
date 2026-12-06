namespace Lockpaw;

internal sealed class LockpawApplication : System.Windows.Application
{
    private LockController? _controller;

    public LockpawApplication()
    {
        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
    }

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        System.Windows.Forms.Application.EnableVisualStyles();
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write(args.Exception.ToString());
            try { _controller?.ForceUnlock(); } catch (Exception ex) { AppLog.Write(ex.Message); }
            args.Handled = true;
        };
        _controller = new LockController();
        _controller.Start();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _controller?.Dispose();
        _controller = null;
        base.OnExit(e);
    }
}
