using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Hubertech.Pulse.Api.Persistence;

/// <summary>
/// Used only by <c>dotnet ef</c> to scaffold migrations without booting the web host. It never opens
/// the connection, so the placeholder path is not created.
/// </summary>
public sealed class PulseDbContextDesignTimeFactory : IDesignTimeDbContextFactory<PulseDbContext>
{
    public PulseDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PulseDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
