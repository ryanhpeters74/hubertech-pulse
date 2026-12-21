using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hubertech.Pulse.Api.Persistence;

/// <summary>
/// busy_timeout is a per-connection setting in SQLite (unlike journal_mode=WAL, which is stored in the
/// file), so it is applied every time EF Core opens a connection. With it, a writer that meets a lock
/// waits up to 5 s instead of failing immediately with SQLITE_BUSY.
/// </summary>
public sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
{
    public const int BusyTimeoutMilliseconds = 5000;

    private const string Pragma = "PRAGMA busy_timeout=5000;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Pragma;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = Pragma;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
