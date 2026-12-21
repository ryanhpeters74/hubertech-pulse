using Hubertech.Pulse.Api.Persistence;
using Hubertech.Pulse.Api.Endpoints;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Hosting;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Modules.Rf;
using Microsoft.EntityFrameworkCore;

const string CorsPolicy = "spa-origins";

var builder = WebApplication.CreateBuilder(args);

// --- Data -----------------------------------------------------------------------------------
// Unset/empty DefaultConnection => %LOCALAPPDATA%\Hubertech.Pulse\hubertech_pulse.db, outside the repo.
var database = DatabaseSetup.ResolveSqliteConnectionString(
    builder.Configuration.GetConnectionString("DefaultConnection"),
    builder.Environment.ContentRootPath);
database.EnsureDatabaseDirectory();
builder.Services.AddSingleton(database);
builder.Services.AddSingleton<SqliteBusyTimeoutInterceptor>();
builder.Services.AddDbContext<PulseDbContext>((sp, options) => options
    .UseSqlite(database.ConnectionString)
    .AddInterceptors(sp.GetRequiredService<SqliteBusyTimeoutInterceptor>()));

// --- Module shell ---------------------------------------------------------------------------
// Feature modules register IDashboardModuleSummaryProvider / ISearchProvider implementations;
// the aggregator and endpoints pick them up through DI without modification.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<DashboardAggregator>();
builder.Services.AddAutoDiscovery(builder.Configuration);
builder.Services.AddAutodeskPulse(builder.Configuration);
builder.Services.AddDeepRecipes(builder.Configuration);
builder.Services.AddRfBench(builder.Configuration);

// --- Outbound HTTP (SSRF-guarded) ----------------------------------------------------------
builder.Services.AddSingleton<SafeUrlValidator>();
builder.Services.AddHttpClient(SafeUrlValidator.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SafeUrlValidator>().CreateHandler());

// --- Cross-cutting --------------------------------------------------------------------------
var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy(CorsPolicy, policy =>
{
    if (allowedOrigins.Length > 0)
    {
        policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod();
    }
}));
builder.Services.AddPulseRateLimiting(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

var app = builder.Build();

var legacyDatabases = DatabaseSetup.FindLegacyDatabases(app.Environment.ContentRootPath, database);
if (legacyDatabases.Count > 0)
{
    app.Logger.LogWarning(
        "Found legacy SQLite database {LegacyPaths}, which is no longer used. The active database is {ActivePath}. " +
        "The legacy file was left untouched; copy it over the active path manually to keep its data.",
        string.Join(", ", legacyDatabases), database.FilePath ?? database.ConnectionString);
}

app.Logger.LogInformation("Using SQLite database {DatabasePath}", database.FilePath ?? database.ConnectionString);
await app.Services.InitializeDatabaseAsync();
await app.Services.EnsureAutodeskSeedFeedsAsync();
await app.Services.EnsureRecipeSeedSourcesAsync();
await app.Services.EnsureRfBandAllocationsAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers.XFrameOptions = "DENY";
    await next();
});

// index.html must be revalidated on every load, or a browser keeps showing the previous build after -Rebuild.
// The hashed bundles it points to never change, so they may be cached for a long time.
var spaFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var name = ctx.File.Name;
        if (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
        else if (System.Text.RegularExpressions.Regex.IsMatch(name, @"-[A-Za-z0-9_]{8,}\.(js|mjs|css)$"))
        {
            ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        }
    },
};
app.UseDefaultFiles();
app.UseStaticFiles(spaFiles);
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.UseRouting();
app.UseCors(CorsPolicy);
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapShellEndpoints();
app.MapSystemEndpoints();
app.MapActivityEndpoints();
app.MapAutodeskPulseEndpoints();
app.MapDeepRecipesEndpoints();
app.MapRfBenchEndpoints();
app.MapRfReceiverEndpoints();
app.MapRfStreamEndpoints();

// SPA fallback for client-side routes (/autodesk, /recipes, ...); only active when the Angular
// build has been published into wwwroot.
app.MapFallbackToFile("index.html", spaFiles);

app.Run();

public partial class Program;
