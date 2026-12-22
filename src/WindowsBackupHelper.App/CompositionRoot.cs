using System.Data;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using WindowsBackupHelper.App.Services;
using WindowsBackupHelper.App.ViewModels;
using WindowsBackupHelper.Core.Checksums;
using WindowsBackupHelper.Core.Credentials;
using WindowsBackupHelper.Core.Data;
using WindowsBackupHelper.Core.Elevation;
using WindowsBackupHelper.Core.Execution;
using WindowsBackupHelper.Core.Exclusions;
using WindowsBackupHelper.Core.Flac;
using WindowsBackupHelper.Core.Logs;
using WindowsBackupHelper.Core.Notifications;
using WindowsBackupHelper.Core.Power;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Robocopy;
using WindowsBackupHelper.Core.Scheduling;
using WindowsBackupHelper.Core.Smb;
using WindowsBackupHelper.Core.Storage;
using WindowsBackupHelper.Win.Credentials;
using WindowsBackupHelper.Win.Elevation;
using WindowsBackupHelper.Win.Flac;
using WindowsBackupHelper.Win.Power;
using WindowsBackupHelper.Win.Robocopy;
using WindowsBackupHelper.Win.Scheduling;
using WindowsBackupHelper.Win.Smb;
using WindowsBackupHelper.Win.Storage;

namespace WindowsBackupHelper.App;

/// <summary>
/// Single source of truth for DI registration, shared by the interactive WPF startup
/// (App.xaml.cs) and the headless scheduled-task entry point (Program.cs) — both need the
/// exact same repositories/services wired up identically, just with or without the UI layer.
/// </summary>
public static class CompositionRoot
{
    /// <summary>Points the app at another folder for its database and logs, so a development
    /// build can be tried out without touching the installed app's real jobs and history.</summary>
    private const string DataDirectoryVariable = "WINDOWS_BACKUP_HELPER_DATA";

    public static string AppDataDirectory { get; } =
        Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } dataDirectory
            ? Path.GetFullPath(dataDirectory)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsBackupHelper");

    public static async Task<IServiceProvider> BuildAsync(bool includeUi)
    {
        Directory.CreateDirectory(AppDataDirectory);
        var databasePath = Path.Combine(AppDataDirectory, "app.db");
        var logDirectory = Path.Combine(AppDataDirectory, "logs");

        var services = new ServiceCollection();

        var connectionFactory = new SqliteConnectionFactory(databasePath);
        var connection = connectionFactory.OpenConnection();
        new SchemaMigrator().Migrate(connection);
        services.AddSingleton<IDbConnection>(connection);

        services.AddSingleton<RobocopyOptionSetRepository>();
        services.AddSingleton<ExclusionRuleRepository>();
        services.AddSingleton<CredentialTargetRepository>();
        services.AddSingleton<VerificationSettingsRepository>();
        services.AddSingleton<AppSettingsRepository>();
        services.AddSingleton<RunHistoryRepository>();
        services.AddSingleton<FolderPairRunResultRepository>();
        services.AddSingleton<JobRepository>();
        services.AddSingleton<FolderPairRepository>();
        services.AddSingleton<ScheduleMetadataRepository>();

        services.AddSingleton<AppSettingsCache>();
        services.AddSingleton<DatabaseSeeder>();

        services.AddSingleton<ICredentialStore, WindowsCredentialStore>();
        services.AddSingleton<ISmbConnectionManager, WNetSmbConnectionManager>();
        services.AddSingleton<IRobocopyProcessRunner>(_ => new RobocopyProcessRunner());
        services.AddSingleton<IFileSystemEnumerator, DirectoryFileSystemEnumerator>();
        services.AddSingleton<IFileHasher, Sha256FileHasher>();
        services.AddSingleton<IElevationService, ElevationService>();
        services.AddSingleton<IVolumeInfoProvider, WindowsVolumeInfoProvider>();
        services.AddSingleton<IKeepAwakeService, WindowsKeepAwakeService>();
        services.AddSingleton(new LogCleaner(logDirectory));
        services.AddSingleton<ITaskSchedulerService, WindowsTaskSchedulerService>();
        services.AddSingleton<IFlacProcessRunner>(sp =>
        {
            var settingsCache = sp.GetRequiredService<AppSettingsCache>();
            return new FlacProcessRunner(() =>
                settingsCache.Current.FlacExecutablePath is { Length: > 0 } path ? path : "flac.exe");
        });

        if (includeUi)
        {
            services.AddSingleton<INotificationService, NotifyIconNotificationService>();
        }
        else
        {
            services.AddSingleton<INotificationService, HeadlessNotificationService>();
        }

        services.AddSingleton(sp => new VerificationRunner(
            sp.GetRequiredService<IFileSystemEnumerator>(), sp.GetRequiredService<IFileHasher>(),
            sp.GetRequiredService<IFlacProcessRunner>(), sp.GetRequiredService<AppSettingsCache>()));

        // Runs happen on background threads while the UI keeps reading and writing on its own, and
        // a SqliteConnection must not be used by two threads at once, so runs get their own.
        var runConnection = connectionFactory.OpenConnection();
        services.AddSingleton(sp => new JobExecutionService(
            new RobocopyOptionSetRepository(runConnection),
            new ExclusionRuleRepository(runConnection),
            new CredentialTargetRepository(runConnection),
            new VerificationSettingsRepository(runConnection),
            new AppSettingsRepository(runConnection),
            new RunHistoryRepository(runConnection),
            new FolderPairRunResultRepository(runConnection),
            sp.GetRequiredService<ICredentialStore>(),
            sp.GetRequiredService<ISmbConnectionManager>(),
            sp.GetRequiredService<IRobocopyProcessRunner>(),
            sp.GetRequiredService<IFileSystemEnumerator>(),
            sp.GetRequiredService<IVolumeInfoProvider>(),
            sp.GetRequiredService<IKeepAwakeService>(),
            sp.GetRequiredService<VerificationRunner>(),
            sp.GetRequiredService<INotificationService>(),
            logDirectory));

        if (includeUi)
        {
            services.AddSingleton<IRunPrompts, RunPrompts>();
            services.AddSingleton<JobsViewModel>();
            services.AddSingleton<DisksViewModel>();
            services.AddSingleton<CredentialTargetsViewModel>();
            services.AddSingleton<SettingsViewModel>();
            services.AddSingleton<RunHistoryViewModel>();
            services.AddSingleton<StandaloneVerificationViewModel>();
            services.AddSingleton<MainViewModel>();
            services.AddSingleton<MainWindow>();
        }

        var serviceProvider = services.BuildServiceProvider();

        await serviceProvider.GetRequiredService<DatabaseSeeder>().EnsureSeedDataAsync();
        await serviceProvider.GetRequiredService<AppSettingsCache>().LoadAsync();

        return serviceProvider;
    }

    /// <summary>Deletes logs past their retention period. Best effort: never worth failing over.</summary>
    public static void CleanUpOldLogs(IServiceProvider services)
    {
        try
        {
            services.GetRequiredService<LogCleaner>().DeleteOlderThan(
                services.GetRequiredService<AppSettingsCache>().Current.LogRetentionDays, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Couldn't clean up old logs: {ex.Message}");
        }
    }
}
