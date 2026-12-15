using Microsoft.UI.Xaml;
using System.IO;

namespace AcademicDebate.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        AppLog.Info("App constructor entered");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("Unhandled AppDomain exception", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        UnhandledException += (_, args) => WriteStartupError(args.Exception);
        try
        {
            InitializeComponent();
            AppLog.Info("Application resources initialized");
        }
        catch (Exception exception)
        {
            WriteStartupError(exception);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppLog.Info("OnLaunched entered");
        try
        {
            _window = new MainWindow();
            _window.Activate();
            AppLog.Info("Main window activated");
        }
        catch (Exception exception)
        {
            WriteStartupError(exception);
            throw;
        }
    }

    private static void WriteStartupError(Exception exception)
    {
        AppLog.Error("Unhandled application exception", exception);
    }

}
