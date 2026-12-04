using System.Windows;
using System.Windows.Threading;
using System.IO;

namespace VortexPass.App;

public partial class App : System.Windows.Application
{
    private System.Threading.Mutex? _instance;
    private EventWaitHandle? _showWindow;
    private RegisteredWaitHandle? _activation;
    internal static Action? EmergencyCleanup;

    protected override void OnStartup(StartupEventArgs e)
    {
        var user=System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value??Environment.UserName;
        _showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\VortexPass-Show-" + user);
        _instance=new System.Threading.Mutex(true,"Local\\VortexPass-"+user,out var created);
        if (!created)
        {
            if (!e.Args.Contains("--startup", StringComparer.OrdinalIgnoreCase)) _showWindow.Set();
            Shutdown();
            return;
        }
        _activation = ThreadPool.RegisterWaitForSingleObject(_showWindow, (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => (MainWindow as VortexPass.App.MainWindow)?.RestoreWindow())), null, Timeout.Infinite, false);
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        RunEmergencyCleanup();
        try{_instance?.ReleaseMutex();}catch(ApplicationException){}
        _activation?.Unregister(null);
        _showWindow?.Dispose();
        _instance?.Dispose();base.OnExit(e);
    }
    public App()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RunEmergencyCleanup();
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.ExceptionObject is Exception ex)
                WriteCrashLog("AppDomain unhandled", ex);
            if (eventArgs.IsTerminating)
                RunEmergencyCleanup();
        };
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            WriteCrashLog("Unobserved task", eventArgs.Exception);
            eventArgs.SetObserved();
        };
    }

    internal static void RunEmergencyCleanup()
    {
        var cleanup = Interlocked.Exchange(ref EmergencyCleanup, null);
        try { cleanup?.Invoke(); } catch { }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs eventArgs)
    {
        WriteCrashLog("UI dispatcher", eventArgs.Exception);
        eventArgs.Handled = true;
        System.Windows.MessageBox.Show("VortexPass обработал внутреннюю ошибку. Окно остаётся открытым; подробности записаны в crash.log.",
            "VortexPass", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal static void WriteCrashLog(string source, Exception exception)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexPass");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "crash.log"),
                $"{DateTimeOffset.Now:O} [{source}] {exception}{Environment.NewLine}");
        }
        catch { }
    }
}
