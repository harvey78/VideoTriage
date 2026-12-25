using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Extensions.DependencyInjection;
using VideoTriage.Configuration;
using VideoTriage.Deduplication;
using VideoTriage.FileOperations;
using VideoTriage.Persistence;
using VideoTriage.Scanning;
using VideoTriage.Services;
using VideoTriage.ViewModels;
using VideoTriage.Views;

namespace VideoTriage;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // Initialize native LibVLC binaries before constructing MediaPlayer instances.
        Core.Initialize();

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        MainWindow mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IniSettingsService>();
        services.AddSingleton<IVideoCacheRepository, SqliteVideoCacheRepository>();

        services.AddSingleton<HeadlessLibVlcProvider>();
        services.AddSingleton<PartialHashService>();
        services.AddSingleton<LibVlcMetadataService>();
        services.AddSingleton<VideoScannerService>();

        services.AddSingleton<PerceptualHashService>();
        services.AddSingleton<LibVlcFrameExtractor>();
        services.AddSingleton<DuplicateClusteringService>();
        services.AddSingleton<DeduplicationService>();

        services.AddSingleton<SafeFileOperationService>();
        services.AddSingleton<TriageUndoStack>();
        services.AddSingleton<VlcPlayerController>();

        services.AddSingleton<PlayerTriageViewModel>();
        services.AddSingleton<DuplicatesViewModel>();
        services.AddSingleton<MainViewModel>();

        services.AddSingleton<MainWindow>();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_serviceProvider is not null)
        {
            try
            {
                _serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                LogCrash("OnExit", ex);
            }

            _serviceProvider = null;
        }

        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("DispatcherUnhandledException", e.Exception);
        MessageBox.Show(
            $"Si è verificato un errore imprevisto (salvato in crash.log):\n{e.Exception.Message}",
            "Errore VideoTriage",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash("AppDomainUnhandledException", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void LogCrash(string source, Exception exception)
    {
        try
        {
            string logPath = Path.Combine(AppContext.BaseDirectory, "crash.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}{exception}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Ignore logging failures.
        }
    }
}
