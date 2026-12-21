using System.Net;
using Hubertech.Pulse.Api.Infrastructure.Hosting;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.Data.Sqlite;

namespace Hubertech.Pulse.Api.Endpoints;

public sealed record BackupResponseDto(string BackupPath, long SizeBytes, DateTimeOffset CreatedUtc);

public static class SystemEndpoints
{
    public const string BackupFolderName = "backups";

    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/system/backup", CreateBackupAsync)
            .RequireRateLimiting(RateLimitPolicies.WriteEndpoints)
            .WithName("CreateDatabaseBackup")
            .WithTags("System")
            .WithSummary("Writes a consistent SQLite snapshot to <db-dir>/backups. Loopback callers only.")
            .Produces<BackupResponseDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    /// <summary>True when the caller is on this machine. A null address (in-process transports) is trusted.</summary>
    public static bool IsLoopbackCaller(IPAddress? remoteIp)
    {
        if (remoteIp is null)
        {
            return true;
        }

        var ip = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        return IPAddress.IsLoopback(ip);
    }

    private static async Task<IResult> CreateBackupAsync(
        HttpContext http,
        PulseDatabaseInfo database,
        TimeProvider timeProvider,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (!IsLoopbackCaller(http.Connection.RemoteIpAddress))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Forbidden",
                detail: "Database backups can only be requested from this machine.");
        }

        if (database.IsInMemory || database.FilePath is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Backup unavailable",
                detail: "The configured SQLite database is in-memory and cannot be backed up.");
        }

        var backupDirectory = Path.Combine(Path.GetDirectoryName(database.FilePath)!, BackupFolderName);
        Directory.CreateDirectory(backupDirectory);

        var createdUtc = timeProvider.GetUtcNow();
        var backupPath = Path.Combine(backupDirectory, $"hubertech_pulse_{createdUtc.UtcDateTime:yyyyMMdd_HHmmss_fff}.db");

        // VACUUM INTO refuses to overwrite; two requests in the same millisecond are a retryable conflict.
        if (File.Exists(backupPath))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Backup already exists",
                detail: "A backup with this timestamp already exists. Retry the request.");
        }

        // VACUUM INTO produces a transactionally consistent, compacted copy even while the app is
        // writing (WAL readers are not blocked). The target path is bound as a parameter, never spliced.
        await using (var connection = new SqliteConnection(database.ConnectionString))
        {
            await connection.OpenAsync(ct);

            await using var timeout = connection.CreateCommand();
            timeout.CommandText = "PRAGMA busy_timeout=5000;";
            await timeout.ExecuteNonQueryAsync(ct);

            await using var vacuum = connection.CreateCommand();
            vacuum.CommandText = "VACUUM INTO $path;";
            vacuum.Parameters.AddWithValue("$path", backupPath);
            await vacuum.ExecuteNonQueryAsync(ct);
        }

        var sizeBytes = new FileInfo(backupPath).Length;
        loggers.CreateLogger(typeof(SystemEndpoints))
            .LogInformation("SQLite backup written to {BackupPath} ({SizeBytes} bytes)", backupPath, sizeBytes);

        return Results.Ok(new BackupResponseDto(backupPath, sizeBytes, createdUtc));
    }
}
