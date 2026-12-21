using System.Net;
using System.Net.Http.Json;
using Hubertech.Pulse.Api.Endpoints;
using Hubertech.Pulse.Api.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests;

public class ShellEndpointTests
{
    [Fact]
    public async Task Health_returns_ok_with_sqlite_connected_and_utc_timestamp()
    {
        await using var factory = new PulseApiFactory();
        var client = factory.CreateClient();
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<HealthResponseDto>();
        Assert.NotNull(body);
        Assert.Equal("Healthy", body.Status);
        Assert.Equal("SQLite", body.Database.Provider);
        Assert.Equal("Connected", body.Database.Status);
        Assert.Equal(TimeSpan.Zero, body.ServerTimeUtc.Offset);
        Assert.InRange(body.ServerTimeUtc, before, DateTimeOffset.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task Startup_creates_missing_database_directory_and_file()
    {
        await using var factory = new PulseApiFactory();
        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.True(File.Exists(factory.DatabasePath));
    }

    [Fact]
    public async Task Dashboard_summary_includes_the_module_tiles_with_empty_states()
    {
        await using var factory = new PulseApiFactory();

        var body = await factory.CreateClient().GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary");

        Assert.NotNull(body);
        Assert.Equal(3, body.ModuleCount);
        Assert.Equal(["autodesk", "recipes", "rf"], body.Modules.Select(m => m.ModuleKey));
        var recipes = body.Modules[1];
        Assert.Equal("/recipes", recipes.RoutePath);
        Assert.Contains("No recipes yet", recipes.Headline);
        var autodesk = body.Modules[0];
        Assert.Equal("autodesk", autodesk.ModuleKey);
        Assert.Equal("/autodesk", autodesk.RoutePath);
        Assert.Equal(ModuleSummaryStatus.Ok, autodesk.Status);
        Assert.Contains("No feeds yet", autodesk.Headline);
        Assert.Equal("0", Assert.Single(autodesk.Metrics, m => m.Label == "Unread").Value);
    }

    [Fact]
    public async Task Dashboard_summary_aggregates_registered_providers_and_isolates_failures()
    {
        await using var factory = new PulseApiFactory
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IDashboardModuleSummaryProvider>(new FakeSummaryProvider("weather", "Weather Station", "/weather"));
                services.AddSingleton<IDashboardModuleSummaryProvider>(new FakeSummaryProvider("garden", "Garden", "/garden"));
                services.AddSingleton<IDashboardModuleSummaryProvider>(new ThrowingSummaryProvider());
            },
        };

        var response = await factory.CreateClient().GetAsync("/api/dashboard/summary");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<DashboardSummaryDto>();
        Assert.NotNull(body);
        Assert.Equal(6, body.ModuleCount);
        Assert.Equal(["Autodesk", "Broken Module", "Garden", "Recipes", "RF Bench", "Weather Station"], body.Modules.Select(m => m.DisplayName));

        var rf = Assert.Single(body.Modules, m => m.ModuleKey == "weather");
        Assert.Equal("/weather", rf.RoutePath);
        Assert.Equal(ModuleSummaryStatus.Ok, rf.Status);
        Assert.Equal("12", Assert.Single(rf.Metrics).Value);

        var broken = Assert.Single(body.Modules, m => m.ModuleKey == "broken");
        Assert.Equal(ModuleSummaryStatus.Error, broken.Status);
        Assert.Equal("/broken", broken.RoutePath);
    }

    [Fact]
    public async Task Search_fans_out_across_providers_and_respects_limit()
    {
        await using var factory = new PulseApiFactory
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<ISearchProvider>(new FakeSearchProvider("garden", 10));
                services.AddSingleton<ISearchProvider>(new FakeSearchProvider("weather", 10));
            },
        };
        var client = factory.CreateClient();

        var body = await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=%20pan%20&limit=4");

        Assert.NotNull(body);
        Assert.Equal("pan", body.Query);
        Assert.Equal(4, body.Total);
        Assert.Equal(["garden", "weather", "garden", "weather"], body.Hits.Select(h => h.ModuleKey));
        Assert.All(body.Hits, h => Assert.StartsWith("/", h.RoutePath));
    }

    [Fact]
    public async Task Search_with_blank_query_returns_no_hits()
    {
        await using var factory = new PulseApiFactory
        {
            ConfigureServices = services => services.AddSingleton<ISearchProvider>(new FakeSearchProvider("weather", 3)),
        };

        var body = await factory.CreateClient().GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=");

        Assert.NotNull(body);
        Assert.Equal(0, body.Total);
        Assert.Empty(body.Hits);
    }

    [Fact]
    public async Task Unknown_api_route_returns_404_instead_of_spa_shell()
    {
        await using var factory = new PulseApiFactory();

        var response = await factory.CreateClient().GetAsync("/api/does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class FakeSummaryProvider(string key, string name, string route) : IDashboardModuleSummaryProvider
    {
        public string ModuleKey => key;
        public string DisplayName => name;
        public string RoutePath => route;

        public Task<ModuleSummaryDto> GetSummaryAsync(CancellationToken ct) => Task.FromResult(new ModuleSummaryDto(
            key, name, route, ModuleSummaryStatus.Ok, $"{name} is healthy",
            [new ModuleMetricDto("Items", "12")], DateTimeOffset.UtcNow));
    }

    private sealed class ThrowingSummaryProvider : IDashboardModuleSummaryProvider
    {
        public string ModuleKey => "broken";
        public string DisplayName => "Broken Module";
        public string RoutePath => "/broken";

        public Task<ModuleSummaryDto> GetSummaryAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Upstream feed is down.");
    }

    private sealed class FakeSearchProvider(string key, int available) : ISearchProvider
    {
        public string ModuleKey => key;

        public Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(string query, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GlobalSearchHitDto>>(Enumerable.Range(1, Math.Min(limit, available))
                .Select(i => new GlobalSearchHitDto(key, $"{query} {i}", null, $"/{key}", null, key.ToUpperInvariant()))
                .ToList());
    }
}
