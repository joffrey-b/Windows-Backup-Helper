using Dapper;
using Microsoft.Data.Sqlite;
using WindowsBackupHelper.Core.Data;

namespace WindowsBackupHelper.Core.Tests.Data;

/// <summary>
/// Validates that Microsoft.Data.Sqlite + the migrator + Dapper behave as expected in
/// this environment (real temp-file databases, not in-memory) before the repository
/// layer is built on top of them.
/// </summary>
public sealed class SchemaMigratorSmokeTests : IDisposable
{
    private readonly string _databasePath;

    public SchemaMigratorSmokeTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"wbh-smoke-{Guid.NewGuid():N}.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Migrate_CreatesSchemaThatAcceptsRoundTrippedData()
    {
        var factory = new SqliteConnectionFactory(_databasePath);
        using var connection = factory.OpenConnection();
        new SchemaMigrator().Migrate(connection);

        var optionSetId = Guid.NewGuid().ToString();
        connection.Execute(
            "INSERT INTO RobocopyOptionSet (Id, Mirror, Retries, WaitSeconds) VALUES (@Id, @Mirror, @Retries, @WaitSeconds)",
            new { Id = optionSetId, Mirror = true, Retries = 3, WaitSeconds = 5 });

        connection.Execute(
            "INSERT INTO AppSettings (Id, DefaultRobocopyOptionSetId) VALUES (1, @OptionSetId)",
            new { OptionSetId = optionSetId });

        var mirror = connection.QuerySingle<bool>(
            "SELECT Mirror FROM RobocopyOptionSet WHERE Id = @Id", new { Id = optionSetId });
        Assert.True(mirror);

        var resolvedOptionSetId = connection.QuerySingle<string>(
            "SELECT DefaultRobocopyOptionSetId FROM AppSettings WHERE Id = 1");
        Assert.Equal(optionSetId, resolvedOptionSetId);
    }

    [Fact]
    public void Migrate_IsIdempotent()
    {
        var factory = new SqliteConnectionFactory(_databasePath);
        using var connection = factory.OpenConnection();
        var migrator = new SchemaMigrator();

        migrator.Migrate(connection);
        migrator.Migrate(connection); // must not attempt to re-run earlier migrations and fail on "table already exists"

        var userVersion = connection.QuerySingle<long>("PRAGMA user_version;");
        Assert.Equal(2, userVersion); // bump alongside the migrations folder's highest version number
    }

    /// <summary>A database as version 0.1.5 left it, with one recorded run.</summary>
    private void CreateVersion1Database()
    {
        using var connection = new SqliteConnectionFactory(_databasePath).OpenConnection();
        using var reader = new StreamReader(typeof(SchemaMigrator).Assembly.GetManifestResourceStream(
            typeof(SchemaMigrator).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("0001_initial.sql", StringComparison.Ordinal)))!);
        connection.Execute(reader.ReadToEnd());
        connection.Execute(
            """
            PRAGMA user_version = 1;
            INSERT INTO Job (Id, Name, CreatedUtc, UpdatedUtc) VALUES ('j', 'Job', '2026-01-01', '2026-01-01');
            INSERT INTO FolderPair (Id, JobId, SourcePath, DestinationPath) VALUES ('p', 'j', '\\\\nas\\Music', 'H:\\Music');
            INSERT INTO RunHistory (Id, JobId, TriggerType, StartedUtc) VALUES (1, 'j', 'Manual', '2026-01-01');
            INSERT INTO FolderPairRunResult (RunHistoryId, FolderPairId, StartedUtc, RobocopyExitCode) VALUES (1, 'p', '2026-01-01', 1);
            """.Replace(@"\\", @"\"));
    }

    [Fact]
    public void Migrate_ExistingDatabase_KeepsHistoryAndFillsInWhereItWent()
    {
        CreateVersion1Database();
        using var connection = new SqliteConnectionFactory(_databasePath).OpenConnection();

        new SchemaMigrator().Migrate(connection);

        var (source, destination, exitCode) = connection.QuerySingle<(string, string, long)>(
            "SELECT SourcePath, DestinationPath, RobocopyExitCode FROM FolderPairRunResult");
        Assert.Equal((@"\\nas\Music", @"H:\Music", 1), (source, destination, exitCode));
    }

    [Fact]
    public async Task Migrate_SeveralProcessesAtOnce_AllSucceed()
    {
        // Two jobs scheduled for the same minute, on the first night after an update.
        CreateVersion1Database();
        using var start = new Barrier(4);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(
            () =>
            {
                using var connection = new SqliteConnectionFactory(_databasePath).OpenConnection();
                start.SignalAndWait();
                new SchemaMigrator().Migrate(connection);
            },
            TaskCreationOptions.LongRunning)));

        using var result = new SqliteConnectionFactory(_databasePath).OpenConnection();
        Assert.Equal(2, result.QuerySingle<long>("PRAGMA user_version;"));
    }

    [Fact]
    public void OpenConnection_EnablesWalAndForeignKeys()
    {
        var factory = new SqliteConnectionFactory(_databasePath);
        using var connection = factory.OpenConnection();

        var journalMode = connection.QuerySingle<string>("PRAGMA journal_mode;");
        Assert.Equal("wal", journalMode, ignoreCase: true);

        var foreignKeys = connection.QuerySingle<long>("PRAGMA foreign_keys;");
        Assert.Equal(1, foreignKeys);
    }

    [Fact]
    public void AppSettings_RejectsSecondSingletonRow()
    {
        var factory = new SqliteConnectionFactory(_databasePath);
        using var connection = factory.OpenConnection();
        new SchemaMigrator().Migrate(connection);

        var optionSetId = Guid.NewGuid().ToString();
        connection.Execute("INSERT INTO RobocopyOptionSet (Id) VALUES (@Id)", new { Id = optionSetId });
        connection.Execute(
            "INSERT INTO AppSettings (Id, DefaultRobocopyOptionSetId) VALUES (1, @OptionSetId)",
            new { OptionSetId = optionSetId });

        Assert.ThrowsAny<Microsoft.Data.Sqlite.SqliteException>(() =>
            connection.Execute(
                "INSERT INTO AppSettings (Id, DefaultRobocopyOptionSetId) VALUES (2, @OptionSetId)",
                new { OptionSetId = optionSetId }));
    }
}
