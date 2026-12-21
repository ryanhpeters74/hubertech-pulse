using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Modules.Rf;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Persistence;

public sealed class PulseDbContext(DbContextOptions<PulseDbContext> options) : DbContext(options)
{
    /// <summary>Instance-wide key/value settings shared by the shell and feature modules.</summary>
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    public DbSet<AutodeskFeedSource> AutodeskFeedSources => Set<AutodeskFeedSource>();
    public DbSet<AutodeskPulseItem> AutodeskItems => Set<AutodeskPulseItem>();
    public DbSet<AutodeskSnippet> AutodeskSnippets => Set<AutodeskSnippet>();

    public DbSet<RecipeSeed> RecipeSeeds => Set<RecipeSeed>();
    public DbSet<RecipeDocument> RecipeDocuments => Set<RecipeDocument>();
    public DbSet<DiscoveryQueryState> RecipeDiscoveryQueries => Set<DiscoveryQueryState>();

    public DbSet<RfBandAllocation> RfBandAllocations => Set<RfBandAllocation>();
    public DbSet<RfLogEntry> RfLogEntries => Set<RfLogEntry>();
    public DbSet<RfStationBookmark> RfStationBookmarks => Set<RfStationBookmark>();
    public DbSet<LiveReceiverNode> RfLiveReceivers => Set<LiveReceiverNode>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppSetting>(e =>
        {
            e.ToTable("app_settings");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(128);
            e.Property(s => s.Value).HasMaxLength(4000);
        });

        AutodeskModel.Configure(modelBuilder);
        RecipeModel.Configure(modelBuilder);
        RfModel.Configure(modelBuilder);
    }
}

public sealed class AppSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}
