using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Hubertech.Pulse.Api.Persistence;

/// <summary>The resolved SQLite location. <see cref="FilePath"/> is null for in-memory databases.</summary>
public sealed record PulseDatabaseInfo(string ConnectionString, string? FilePath)
{
    public bool IsInMemory => FilePath is null;
}

public static class DatabaseSetup
{
    public const string AppFolderName = "Hubertech.Pulse";
    public const string DatabaseFileName = "hubertech_pulse.db";

    /// <summary>The pre-2.0 default, relative to the API content root. Only used to warn about stale data.</summary>
    public static readonly string LegacyRelativePath = Path.Combine("data", DatabaseFileName);

    /// <summary><c>%LOCALAPPDATA%\Hubertech.Pulse\hubertech_pulse.db</c> (or the platform equivalent).</summary>
    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName, DatabaseFileName);

    /// <summary>
    /// Deterministic, side-effect-free resolution. A null/empty/whitespace setting falls back to the
    /// per-user LocalApplicationData location; an explicit setting is preserved, with only a relative
    /// file path anchored to the content root so the result never depends on the working directory.
    /// </summary>
    public static PulseDatabaseInfo ResolveSqliteConnectionString(string? configured, string contentRootPath)
    {
        var builder = string.IsNullOrWhiteSpace(configured)
            ? new SqliteConnectionStringBuilder { DataSource = DefaultDatabasePath }
            : new SqliteConnectionStringBuilder(configured);

        var dataSource = builder.DataSource;
        var isInMemory = string.IsNullOrEmpty(dataSource)
            || dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || builder.Mode == SqliteOpenMode.Memory;

        if (isInMemory)
        {
            return new PulseDatabaseInfo(builder.ToString(), null);
        }

        var fullPath = Path.GetFullPath(Path.IsPathRooted(dataSource) ? dataSource : Path.Combine(contentRootPath, dataSource));
        builder.DataSource = fullPath;
        return new PulseDatabaseInfo(builder.ToString(), fullPath);
    }

    /// <summary>Creates the database's parent directory. Must run before SQLite opens the file.</summary>
    public static void EnsureDatabaseDirectory(this PulseDatabaseInfo database)
    {
        var directory = database.FilePath is null ? null : Path.GetDirectoryName(database.FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// Legacy <c>data/hubertech_pulse.db</c> files left inside the repository (under the API content root
    /// or the solution root) that are no longer the active database. They are reported, never moved.
    /// </summary>
    public static IReadOnlyList<string> FindLegacyDatabases(string contentRootPath, PulseDatabaseInfo active)
    {
        var candidates = new List<string> { Path.GetFullPath(Path.Combine(contentRootPath, LegacyRelativePath)) };

        for (var dir = new DirectoryInfo(contentRootPath); dir is not null; dir = dir.Parent)
        {
            if (dir.EnumerateFiles("Hubertech.Pulse.sln").Any())
            {
                candidates.Add(Path.GetFullPath(Path.Combine(dir.FullName, LegacyRelativePath)));
                break;
            }
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return candidates
            .Distinct(comparer)
            .Where(path => File.Exists(path) && !comparer.Equals(path, active.FilePath))
            .ToList();
    }

    /// <summary>
    /// Databases created before migrations existed (by EnsureCreated) have the InitialCreate schema but
    /// no history table. Record InitialCreate as applied so Migrate only adds what came after it.
    /// </summary>
    private static async Task BaselineEnsureCreatedDatabaseAsync(PulseDbContext db, ILogger logger, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = db.Database.GetDbConnection();
            async Task<bool> TableExistsAsync(string name)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "$name";
                parameter.Value = name;
                command.Parameters.Add(parameter);
                return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) > 0;
            }

            var history = db.GetService<IHistoryRepository>();
            if (await TableExistsAsync(HistoryRepository.DefaultTableName) || !await TableExistsAsync("app_settings"))
            {
                return;
            }

            var baseline = db.Database.GetMigrations().First();
            await db.Database.ExecuteSqlRawAsync(history.GetCreateIfNotExistsScript(), ct);
            await db.Database.ExecuteSqlRawAsync(
                history.GetInsertScript(new HistoryRow(baseline, typeof(DbContext).Assembly.GetName().Version?.ToString(3) ?? "10.0.0")), ct);
            logger.LogInformation("Baselined pre-migration database at migration {Migration}", baseline);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Creates/migrates the schema, then switches file databases to WAL. journal_mode=WAL is persisted
    /// in the database file, so it only needs setting once; it does not apply to in-memory databases.
    /// </summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var database = scope.ServiceProvider.GetRequiredService<PulseDatabaseInfo>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseSetup));

        if (db.Database.GetMigrations().Any())
        {
            await BaselineEnsureCreatedDatabaseAsync(db, logger, ct);
            await db.Database.MigrateAsync(ct);
        }
        else
        {
            await db.Database.EnsureCreatedAsync(ct);
        }

        if (database.IsInMemory)
        {
            return;
        }

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL;";
            var mode = Convert.ToString(await command.ExecuteScalarAsync(ct));
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("SQLite refused WAL journal mode for {DatabasePath}; active mode is {JournalMode}",
                    database.FilePath, mode);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
