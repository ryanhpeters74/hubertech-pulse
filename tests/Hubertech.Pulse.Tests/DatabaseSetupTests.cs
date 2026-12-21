using Hubertech.Pulse.Api.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests;

public class DatabaseSetupTests
{
    private static readonly string ContentRoot = Path.Combine(Path.GetTempPath(), "pulse-content-root");

    private static string ExpectedDefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hubertech.Pulse", "hubertech_pulse.db");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Unset_connection_string_resolves_under_local_application_data(string? configured)
    {
        var database = DatabaseSetup.ResolveSqliteConnectionString(configured, ContentRoot);

        Assert.Equal(ExpectedDefaultPath, database.FilePath);
        Assert.Equal(ExpectedDefaultPath, new SqliteConnectionStringBuilder(database.ConnectionString).DataSource);
        Assert.False(database.IsInMemory);
    }

    [Fact]
    public void Explicit_absolute_connection_string_is_preserved()
    {
        var path = Path.Combine(Path.GetTempPath(), "custom", "pulse.db");

        var database = DatabaseSetup.ResolveSqliteConnectionString($"Data Source={path};Cache=Shared;Pooling=False", ContentRoot);

        var builder = new SqliteConnectionStringBuilder(database.ConnectionString);
        Assert.Equal(path, builder.DataSource);
        Assert.Equal(SqliteCacheMode.Shared, builder.Cache);
        Assert.False(builder.Pooling);
        Assert.Equal(path, database.FilePath);
    }

    [Fact]
    public void Explicit_relative_connection_string_is_anchored_to_content_root()
    {
        var database = DatabaseSetup.ResolveSqliteConnectionString("Data Source=custom/pulse.db", ContentRoot);

        Assert.Equal(Path.GetFullPath(Path.Combine(ContentRoot, "custom", "pulse.db")), database.FilePath);
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=shared-db;Mode=Memory;Cache=Shared")]
    public void In_memory_connection_strings_are_left_as_is(string configured)
    {
        var database = DatabaseSetup.ResolveSqliteConnectionString(configured, ContentRoot);

        Assert.True(database.IsInMemory);
        Assert.Null(database.FilePath);
    }

    [Fact]
    public void Resolution_has_no_side_effects_and_ensure_directory_creates_the_parent()
    {
        var root = Path.Combine(Path.GetTempPath(), "hubertech-pulse-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var database = DatabaseSetup.ResolveSqliteConnectionString($"Data Source={Path.Combine(root, "a", "b.db")}", ContentRoot);
            Assert.False(Directory.Exists(root));

            database.EnsureDatabaseDirectory();
            Assert.True(Directory.Exists(Path.Combine(root, "a")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Legacy_repo_database_is_detected_but_not_when_it_is_the_active_database()
    {
        var contentRoot = Path.Combine(Path.GetTempPath(), "hubertech-pulse-tests", Guid.NewGuid().ToString("N"));
        var legacy = Path.Combine(contentRoot, "data", "hubertech_pulse.db");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllBytes(legacy, []);
        try
        {
            var active = DatabaseSetup.ResolveSqliteConnectionString(null, contentRoot);
            Assert.Equal([legacy], DatabaseSetup.FindLegacyDatabases(contentRoot, active));

            var legacyIsActive = DatabaseSetup.ResolveSqliteConnectionString($"Data Source={legacy}", contentRoot);
            Assert.Empty(DatabaseSetup.FindLegacyDatabases(contentRoot, legacyIsActive));
            Assert.True(File.Exists(legacy));
        }
        finally
        {
            Directory.Delete(contentRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Startup_enables_wal_and_busy_timeout_applies_to_every_opened_connection()
    {
        await using var factory = new PulseApiFactory();
        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();

        // journal_mode=WAL is persisted in the file: a fresh raw connection sees it.
        await using (var raw = new SqliteConnection($"Data Source={factory.DatabasePath};Pooling=False"))
        {
            await raw.OpenAsync();
            await using var command = raw.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", (string?)await command.ExecuteScalarAsync());
        }

        // busy_timeout is per connection: every connection EF opens gets it from the interceptor.
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        for (var i = 0; i < 2; i++)
        {
            await db.Database.OpenConnectionAsync();
            Assert.Equal(5000L, await ScalarAsync(db, "PRAGMA busy_timeout;"));
            await db.Database.CloseConnectionAsync();
        }

        db.Database.OpenConnection();
        Assert.Equal(5000L, await ScalarAsync(db, "PRAGMA busy_timeout;"));
        db.Database.CloseConnection();
    }

    [Fact]
    public async Task Database_created_before_migrations_is_baselined_and_upgraded_without_data_loss()
    {
        var path = Path.Combine(Path.GetTempPath(), "hubertech-pulse-tests", Guid.NewGuid().ToString("N"), "legacy.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Exactly the schema EnsureCreated produced before migrations existed, plus one row.
        await using (var legacy = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await legacy.OpenAsync();
            await using var create = legacy.CreateCommand();
            create.CommandText = """
                CREATE TABLE "app_settings" ("Key" TEXT NOT NULL CONSTRAINT "PK_app_settings" PRIMARY KEY, "Value" TEXT NOT NULL, "UpdatedUtc" TEXT NOT NULL);
                INSERT INTO app_settings VALUES ('keep.me', 'yes', '2025-01-01 00:00:00+00:00');
                """;
            await create.ExecuteNonQueryAsync();
        }

        await using var factory = new PulseApiFactory { ConnectionString = $"Data Source={path};Pooling=False" };
        (await factory.CreateClient().GetAsync("/api/autodesk/sources")).EnsureSuccessStatusCode();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        Assert.Equal("yes", (await db.AppSettings.SingleAsync()).Value);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
        await db.Database.OpenConnectionAsync();
        Assert.Equal(0L, await ScalarAsync(db, "SELECT COUNT(*) FROM autodesk_pulse_items_fts"));
    }

    private static async Task<object?> ScalarAsync(PulseDbContext db, string sql)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}
