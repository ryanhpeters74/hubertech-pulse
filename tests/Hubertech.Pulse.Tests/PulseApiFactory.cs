using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests;

/// <summary>Boots the real API against an isolated, throwaway SQLite file.</summary>
public class PulseApiFactory : WebApplicationFactory<Program>
{
    /// <summary>Requests carrying this header get it as their <c>RemoteIpAddress</c> (TestServer leaves it null).</summary>
    public const string RemoteIpHeader = "X-Test-Remote-Ip";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "hubertech-pulse-tests", Guid.NewGuid().ToString("N"));

    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>Overrides the default temp-file connection string (e.g. <c>Data Source=:memory:</c>).</summary>
    public string? ConnectionString { get; init; }

    /// <summary>Extra configuration, e.g. <c>["AutodeskPulse:SyncIntervalMinutes"] = "30"</c>.</summary>
    public IDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    public string DatabasePath => Path.Combine(_dataDirectory, "nested", "pulse-test.db");

    public string DatabaseDirectory => Path.GetDirectoryName(DatabasePath)!;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:DefaultConnection",
            ConnectionString ?? $"Data Source={DatabasePath};Pooling=False");
        // Background loops would race tests that create sources; tests drive sync explicitly. AutoDiscovery is the
        // global kill switch; tests that exercise background work turn it back on through Settings.
        builder.UseSetting("AutoDiscovery:Enabled", "false");
        builder.UseSetting("AutodeskPulse:EnableBackgroundSync", "false");
        // No built-in starter sources and no discovery providers unless a test opts in (no live network in tests).
        builder.UseSetting("AutodeskPulse:SeedBuiltInSources", "false");
        builder.UseSetting("AutodeskPulse:AutoDiscoverOnStartup", "false");
        builder.UseSetting("AutodeskPulse:StackExchange:Enabled", "false");
        builder.UseSetting("AutodeskPulse:GitHub:Enabled", "false");
        builder.UseSetting("AutodeskPulse:BlogrollDiscovery:Enabled", "false");
        // DeepRecipes: no web discovery, link graph or scheduled re-crawl unless a test opts in.
        builder.UseSetting("DeepRecipes:SeedBuiltInSources", "false");
        builder.UseSetting("DeepRecipes:AutoDiscoverOnStartup", "false");
        builder.UseSetting("DeepRecipes:LinkGraph:Enabled", "false");
        builder.UseSetting("DeepRecipes:Discovery:WibyFallbackEnabled", "false");
        builder.UseSetting("RfBench:AutoDiscoverOnStartup", "false");
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, RemoteIpStartupFilter>();
            ConfigureServices?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_dataDirectory))
        {
            try
            {
                Directory.Delete(_dataDirectory, recursive: true);
            }
            catch (IOException)
            {
                // A lingering file handle on Windows must not fail the test run; the OS temp cleaner owns it then.
            }
        }
    }

    private sealed class RemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(RemoteIpHeader, out var value)
                    && IPAddress.TryParse(value.ToString(), out var ip))
                {
                    context.Connection.RemoteIpAddress = ip;
                }
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
