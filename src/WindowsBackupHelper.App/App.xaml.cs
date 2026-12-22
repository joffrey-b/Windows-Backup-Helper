using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using WindowsBackupHelper.App.ViewModels;

namespace WindowsBackupHelper.App;

/// <summary>
/// Interactive entry point. Program.cs's Main calls this after determining the process was
/// NOT launched for a headless scheduled run; see CompositionRoot for the shared DI wiring.
/// </summary>
public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnUnhandledException;

        // WPF formats dates and numbers the American way unless told otherwise.
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));

        try
        {
            Services = await CompositionRoot.BuildAsync(includeUi: true);

            var mainViewModel = Services.GetRequiredService<MainViewModel>();
            await mainViewModel.InitializeAsync();

            Services.GetRequiredService<MainWindow>().Show();
            _ = Task.Run(() => CompositionRoot.CleanUpOldLogs(Services));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Windows Backup Helper failed to start:\n\n{ex}",
                "Startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    /// <summary>Last resort for anything a button click didn't handle itself (the database being
    /// locked, Task Scheduler refusing something): say so, instead of taking down the whole app and
    /// a possibly running backup with it.</summary>
    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageBox.Show(
            $"Something went wrong:\n\n{e.Exception.Message}", "Windows Backup Helper", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
