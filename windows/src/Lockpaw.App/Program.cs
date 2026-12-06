namespace Lockpaw;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0) return CliRunner.Run(args);

            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);

            using var mutex = new Mutex(false, @"Local\Lockpaw.Tray");
            try
            {
                if (!mutex.WaitOne(0))
                {
                    SignalShowSettings();
                    return 0;
                }
            }
            catch (AbandonedMutexException)
            {
                // The previous instance exited without releasing the mutex. We own it now.
            }

            var app = new LockpawApplication();
            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            AppLog.Write(ex.ToString());
            return 1;
        }
    }

    internal static void SignalShowSettings()
    {
        try
        {
            using var handle = EventWaitHandle.OpenExisting(@"Local\Lockpaw.ShowSettings");
            handle.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // The running instance has not created the event yet.
        }
    }
}
