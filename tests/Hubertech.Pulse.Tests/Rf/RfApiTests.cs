using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hubertech.Pulse.Api.Infrastructure.Rf;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Rf;
using Hubertech.Pulse.Tests.Autodesk;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;

namespace Hubertech.Pulse.Tests.Rf;

public class RfBandTests
{
    [Fact]
    public async Task Seeds_the_ten_sdrsuite_allocations_exactly_once_across_restarts()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hubertech-pulse-tests", Guid.NewGuid().ToString("N"));
        var connection = $"Data Source={Path.Combine(directory, "rf.db")};Pooling=False";
        Directory.CreateDirectory(directory);
        try
        {
            await using (var first = new PulseApiFactory { ConnectionString = connection })
            {
                (await first.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
                Assert.Equal(0, await first.Services.EnsureRfBandAllocationsAsync()); // repeated initialization in-process
                // An edited allocation must survive restarts (seeding skips existing keys instead of reverting them).
                var edit = """[{"moduleName":"Wideband CW Skimmer","label":"VHF CW","startHz":144050000,"endHz":144200000,"modulation":"CW","dipoleSuitability":"Yes"}]""";
                var import = await first.CreateClient().PostAsync("/api/rf/bands/import", new StringContent(edit, Encoding.UTF8, "application/json"));
                Assert.Equal(1, (await import.Content.ReadFromJsonAsync<BandImportResultDto>())!.Updated);
            }

            await using var second = new PulseApiFactory { ConnectionString = connection };
            (await second.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();

            var bands = await second.WithDbAsync(db => db.RfBandAllocations.ToListAsync());
            Assert.Equal(10, bands.Count);
            Assert.All(bands.GroupBy(b => (b.ModuleName, b.Label)), g => Assert.Single(g));
            Assert.Equal(144_200_000, bands.Single(b => b.Label == "VHF CW").EndHz);
            var h1 = bands.Single(b => b.Label == "21 cm Hydrogen Line (H1)");
            Assert.Equal((1_420_405_751L, 1_420_405_751L, "No"), (h1.StartHz, h1.EndHz, h1.DipoleSuitability));
            Assert.Equal("HF requires long-wire antenna + Q-branch direct sampling", bands.Single(b => b.Label == "40m HF CW").Notes);
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Band_filters_find_overlaps_including_single_frequency_allocations()
    {
        await using var factory = new PulseApiFactory();
        var client = factory.CreateClient();
        async Task<IEnumerable<string>> Labels(string query) =>
            (await client.GetFromJsonAsync<List<RfBandDto>>($"/api/rf/bands{query}"))!.Select(b => b.Label);

        Assert.Equal(["APRS North America"], await Labels("?freqHz=144390000"));
        Assert.Equal(["VHF CW"], await Labels("?freqHz=144100000"));
        Assert.Equal(["VHF Civil Airband"], await Labels("?freqHz=118000000")); // inclusive start
        Assert.Equal(["VHF Meteor Scatter"], await Labels("?freqHz=108000000"));
        Assert.Equal(["VHF Civil Airband"], await Labels("?freqHz=137000000")); // inclusive end
        Assert.Empty(await Labels("?freqHz=144390001&module=APRS%20Tactical%20Tracker"));
        Assert.Equal(["40m HF CW", "20m HF CW"], await Labels("?suitability=vhf%20only"));
        Assert.Equal(new[] { "20m HF CW", "40m HF CW", "VHF CW" }, (await Labels("?module=Wideband%20CW%20Skimmer")).Order());

        var check = (await client.GetFromJsonAsync<V3CheckDto>("/api/rf/v3-check?freqHz=1420405751"))!;
        Assert.Equal(V3TunerModes.Quadrature, check.Mode);
        Assert.Equal("Hydrogen Line Integrator", Assert.Single(check.Bands).ModuleName);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/rf/v3-check?freqHz=-5")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/rf/v3-check")).StatusCode);
    }

    [Fact]
    public async Task Band_import_upserts_and_reports_bad_rows()
    {
        await using var factory = new PulseApiFactory();
        const string json = """
            [
              {"moduleName":"ADS-B Tracker","label":"1090ES","startHz":1090000000,"endHz":1090000000,"modulation":"PPM","dipoleSuitability":"yes","notes":"Short coax"},
              {"moduleName":"APRS Tactical Tracker","label":"APRS North America","startHz":144390000,"endHz":144390000,"modulation":"AFSK","dipoleSuitability":"Yes"},
              {"moduleName":"Broken","label":"Reversed","startHz":200,"endHz":100,"modulation":"AM","dipoleSuitability":"Yes"},
              {"moduleName":"Broken","label":"Bad dipole","startHz":"abc","endHz":100,"modulation":"AM","dipoleSuitability":"Maybe"}
            ]
            """;

        var response = await factory.CreateClient().PostAsync("/api/rf/bands/import", new StringContent(json, Encoding.UTF8, "application/json"));

        var result = (await response.Content.ReadFromJsonAsync<BandImportResultDto>())!;
        Assert.Equal((1, 1, 2), (result.Imported, result.Updated, result.Skipped));
        Assert.Equal([3, 4], result.Errors.Select(e => e.Row));
        Assert.Contains("startHz must not be greater than endHz", result.Errors[0].Message);
        Assert.Contains("dipoleSuitability must be one of", result.Errors[1].Message);
        Assert.Equal(11, await factory.WithDbAsync(db => db.RfBandAllocations.CountAsync()));
        Assert.Equal("AFSK", await factory.WithDbAsync(db => db.RfBandAllocations.Where(b => b.Label == "APRS North America").Select(b => b.Modulation).SingleAsync()));

        var config = (await factory.CreateClient().GetFromJsonAsync<RfConfigDto>("/api/rf/config"))!;
        Assert.Contains("ADS-B Tracker", config.Modules);
        Assert.Null(config.DefaultHomeGrid);
        Assert.Equal(["Yes", "VHF only", "Marginal", "No"], config.DipoleSuitabilities);
    }
}

public class RfGridEndpointTests
{
    [Fact]
    public async Task Grid_decodes_and_measures_from_the_query_or_the_configured_home()
    {
        await using var factory = new PulseApiFactory { Settings = { ["RfBench:HomeGrid"] = "fn31PR" } };
        var client = factory.CreateClient();

        var config = (await client.GetFromJsonAsync<RfConfigDto>("/api/rf/config"))!;
        Assert.Equal("FN31pr", config.DefaultHomeGrid);

        var fromConfig = (await client.GetFromJsonAsync<GridResultDto>("/api/rf/grid?locator=io91wm"))!;
        var expected = MaidenheadConverter.Between("FN31pr", "IO91wm")!.Value;
        Assert.Equal("IO91wm", fromConfig.Locator);
        Assert.Equal("FN31pr", fromConfig.From!.Locator);
        Assert.Equal(Math.Round(expected.DistanceKm, 1), fromConfig.DistanceKm);
        Assert.Equal(Math.Round(expected.DistanceMi, 1), fromConfig.DistanceMi);
        Assert.Equal(Math.Round(expected.BearingDeg, 1), fromConfig.BearingDeg);

        var explicitFrom = (await client.GetFromJsonAsync<GridResultDto>("/api/rf/grid?locator=IO91wm&from=JO01"))!;
        Assert.Equal("JO01", explicitFrom.From!.Locator);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/rf/grid?locator=ZZ99")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/rf/grid?locator=IO91&from=nope")).StatusCode);

        var encoded = (await client.GetFromJsonAsync<GridPointDto>("/api/rf/grid/encode?lat=51.5074&lon=-0.1278"))!;
        Assert.Equal("IO91wm", encoded.Locator);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/rf/grid/encode?lat=91&lon=0")).StatusCode);
    }

    [Fact]
    public async Task Without_a_home_grid_only_coordinates_are_returned()
    {
        await using var factory = new PulseApiFactory { Settings = { ["RfBench:HomeGrid"] = "not-a-grid" } };

        var result = (await factory.CreateClient().GetFromJsonAsync<GridResultDto>("/api/rf/grid?locator=FN31"))!;

        Assert.Equal((41.5, -73.0), (result.Latitude, result.Longitude));
        Assert.Null(result.From);
        Assert.Null(result.DistanceKm);
    }
}

public class RfLogTests
{
    private const string Csv = """"
        capturedUtc,moduleName,frequencyHz,mode,gridLocator,snrDb,callsignOrId,notes
        2026-05-01T12:00:00Z,APRS Tactical Tracker,144390000,NFM,io91wm,12.5,G4ABC-9,"Mobile, moving ""north"""
        2026-05-01T13:00:00+02:00,Wideband CW Skimmer,14025000,CW,,,K1ABC,
        2026-05-01T14:00:00Z,Wideband CW Skimmer,fourteen,CW,,,,
        2026-05-01T15:00:00Z,,144390000,NFM,,,,
        2026-05-01T16:00:00Z,APRS Tactical Tracker,144390000,NFM,ZZ99zz,,,
        yesterday,APRS Tactical Tracker,144390000,NFM,,,,
        2026-05-01T17:00:00,NWR SAME & Radiosonde Monitor,162550000,NFM,FN20,abc,,
        2026-05-01T18:00:00Z,NWR SAME & Radiosonde Monitor,404000000,GFSK,FN20,-3,S1234567,"Burst at
        31 km"
        """";

    [Fact]
    public async Task Csv_import_keeps_valid_rows_reports_bad_ones_and_computes_geometry_from_home_grid()
    {
        await using var factory = new PulseApiFactory();
        var client = factory.CreateClient();

        var response = await client.PostAsync("/api/rf/logs/import?homeGrid=FN31pr", new StringContent(Csv, Encoding.UTF8, "text/csv"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<ImportResultDto>())!;
        Assert.Equal((3, 5), (result.Imported, result.Skipped));
        Assert.Equal([4, 5, 6, 7, 8], result.Errors.Select(e => e.Row)); // file line numbers; header is line 1
        Assert.Contains("frequencyHz: 'fourteen' is not a whole number of Hz.", result.Errors[0].Message);
        Assert.Contains("moduleName", result.Errors[1].Message);
        Assert.Contains("gridLocator", result.Errors[2].Message);
        Assert.Contains("capturedUtc: 'yesterday'", result.Errors[3].Message);
        Assert.Contains("snrDb: 'abc' is not a number.", result.Errors[4].Message);

        var logs = (await client.GetFromJsonAsync<RfLogPageDto>("/api/rf/logs?sort=capturedUtc&dir=asc"))!.Items;
        Assert.Equal(["K1ABC", "G4ABC-9", "S1234567"], logs.Select(l => l.CallsignOrId));

        var aprs = logs[1];
        var expected = MaidenheadConverter.Between("FN31pr", "IO91wm")!.Value;
        Assert.Equal("IO91wm", aprs.GridLocator);
        Assert.Equal(Math.Round(expected.DistanceKm, 3), aprs.DistanceKm);
        Assert.Equal(Math.Round(expected.BearingDeg, 2), aprs.BearingDeg);
        Assert.Equal("Mobile, moving \"north\"", aprs.Notes);
        Assert.Equal(12.5, aprs.SnrDb);

        Assert.Equal(new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero), logs[0].CapturedUtc); // +02:00 converted to UTC
        Assert.Null(logs[0].DistanceKm); // no locator, no geometry
        Assert.Equal("Burst at\n31 km", logs[2].Notes!.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Json_upload_uses_the_configured_home_grid_and_records_the_file_name()
    {
        await using var factory = new PulseApiFactory { Settings = { ["RfBench:HomeGrid"] = "FN31" } };
        const string json = """
            [
              {"capturedUtc":"2026-06-01T00:00:00Z","moduleName":"Meteor Scatter Detector","frequencyHz":67500000,"mode":"Doppler","gridLocator":"EM12","snrDb":4},
              {"capturedUtc":"2026-06-01T00:01:00Z","moduleName":"Meteor Scatter Detector","frequencyHz":"67.5 MHz","mode":"Doppler"},
              "not an object"
            ]
            """;
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", "meteors.json");

        var result = (await (await factory.CreateClient().PostAsync("/api/rf/logs/import", form)).Content.ReadFromJsonAsync<ImportResultDto>())!;

        Assert.Equal((1, 2), (result.Imported, result.Skipped));
        Assert.Equal([2, 3], result.Errors.Select(e => e.Row));
        var entry = await factory.WithDbAsync(db => db.RfLogEntries.SingleAsync());
        Assert.Equal("meteors.json", entry.SourceFileName);
        Assert.Equal(Math.Round(MaidenheadConverter.Between("FN31", "EM12")!.Value.DistanceKm, 3), entry.DistanceKm);
    }

    [Fact]
    public async Task Import_rejects_bad_files_as_a_whole()
    {
        await using var factory = new PulseApiFactory();
        var client = factory.CreateClient();

        async Task<(HttpStatusCode, string?)> Post(string body, string query = "")
        {
            var response = await client.PostAsync($"/api/rf/logs/import{query}", new StringContent(body, Encoding.UTF8, "text/plain"));
            return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? null : (await response.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        }

        var (status, detail) = await Post("capturedUtc,frequencyHz\n2026-01-01,1\n");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("missing required columns: moduleName, mode", detail);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("[{\"a\":", "")).Item1);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Csv, "?homeGrid=XX")).Item1);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("capturedUtc,moduleName,frequencyHz,mode\n\"unterminated,a,1,b\n")).Item1);

        var huge = new StringContent(new string(' ', RfEndpoints.MaxLogImportBytes + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/api/rf/logs/import", huge)).StatusCode);
        Assert.Equal(0, await factory.WithDbAsync(db => db.RfLogEntries.CountAsync()));
    }

    [Fact]
    public async Task Manual_entries_filter_sort_page_and_delete()
    {
        await using var factory = new PulseApiFactory();
        var client = factory.CreateClient();
        async Task<RfLogDto> Add(object body, string query = "")
        {
            var response = await client.PostAsJsonAsync($"/api/rf/logs{query}", body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<RfLogDto>())!;
        }

        var near = await Add(new { capturedUtc = "2026-01-01T00:00:00Z", moduleName = "APRS Tactical Tracker", frequencyHz = 144390000, mode = "NFM", gridLocator = "FN31", callsignOrId = "W1AW" }, "?homeGrid=FN31pr");
        await Add(new { capturedUtc = "2026-01-02T00:00:00Z", moduleName = "Multi-Channel Airband / MilAir Recorder", frequencyHz = 125000000, mode = "AM", gridLocator = "IO91", snrDb = 20.5 }, "?homeGrid=FN31pr");
        await Add(new { capturedUtc = "2026-01-03T00:00:00Z", moduleName = "Wideband CW Skimmer", frequencyHz = 7030000, mode = "CW", notes = "QRP 100% copy" });

        async Task<IEnumerable<string>> Modes(string query) =>
            (await client.GetFromJsonAsync<RfLogPageDto>($"/api/rf/logs{query}"))!.Items.Select(i => i.Mode);

        Assert.Equal(["CW", "AM", "NFM"], await Modes(""));
        Assert.Equal(["CW", "AM", "NFM"], await Modes("?sort=frequencyHz"));
        Assert.Equal(["NFM", "AM", "CW"], await Modes("?sort=distanceKm"));
        Assert.Equal(["AM", "NFM", "CW"], await Modes("?sort=distanceKm&dir=desc")); // rows without distance stay last
        Assert.Equal(["NFM", "AM"], await Modes("?minHz=100000000&maxHz=200000000&sort=frequencyHz&dir=desc"));
        Assert.Equal(["NFM"], await Modes("?q=w1aw"));
        Assert.Equal(["CW"], await Modes("?q=100%25"));
        Assert.Equal(["AM"], await Modes("?module=Multi-Channel%20Airband%20/%20MilAir%20Recorder"));
        var page = (await client.GetFromJsonAsync<RfLogPageDto>("/api/rf/logs?pageSize=2&page=2"))!;
        Assert.Equal((2, 3, 2), (page.Page, page.Total, page.TotalPages));
        Assert.Equal(100, (await client.GetFromJsonAsync<RfLogPageDto>("/api/rf/logs?pageSize=1000"))!.PageSize);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/rf/logs?sort=nope")).StatusCode);

        var invalid = await client.PostAsJsonAsync("/api/rf/logs", new { moduleName = "", frequencyHz = 0, mode = "" });
        var problem = (await invalid.Content.ReadFromJsonAsync<ValidationProblemDetails>())!;
        Assert.Equal(["capturedUtc", "frequencyHz", "mode", "moduleName"], problem.Errors.Keys.Order());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rf/logs/{near.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/rf/logs/{near.Id}")).StatusCode);

        var summary = (await client.GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary"))!.Modules.Single(m => m.ModuleKey == "rf");
        Assert.Equal("/rf", summary.RoutePath);
        Assert.Equal(["Online Nodes", "Active Listeners", "Median Latency", "Bands"], summary.Metrics.Select(m => m.Label));
        Assert.Equal(("0", "10"), (summary.Metrics[0].Value, summary.Metrics[3].Value));
        Assert.StartsWith("No receivers yet", summary.Headline);
    }
}

public class RfBookmarkAndNetworkTests
{
    /// <summary>Counts every DNS lookup the URL validator makes.</summary>
    private sealed class CountingResolver
    {
        public int Lookups;

        public Task<IPAddress[]> Resolve(string host, CancellationToken _)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult(host.EndsWith(".private.test", StringComparison.OrdinalIgnoreCase)
                ? new[] { IPAddress.Parse("192.168.1.10") }
                : new[] { IPAddress.Parse("93.184.215.14") });
        }
    }

    /// <summary>Added to every IHttpClientFactory client, so any outbound request anywhere in the app is recorded.</summary>
    private sealed class RecordingHandler(List<string> log) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (log) log.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private static PulseApiFactory Create(CountingResolver resolver, List<string> outbound) => new()
    {
        ConfigureServices = services =>
        {
            services.AddSingleton(new SafeUrlValidator(resolver.Resolve));
            services.ConfigureAll<HttpClientFactoryOptions>(o =>
                o.HttpMessageHandlerBuilderActions.Add(b => b.AdditionalHandlers.Add(new RecordingHandler(outbound))));
        },
    };

    [Theory]
    [InlineData("http://127.0.0.1:8073/")]
    [InlineData("http://localhost:8073/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://10.0.0.20:8073/")]
    [InlineData("http://192.168.1.50/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("https://sdr.private.test/")]
    [InlineData("ftp://sdr.example.com/")]
    [InlineData("http://user:pass@sdr.example.com/")]
    public async Task Bookmarks_reject_private_loopback_and_unsafe_urls(string url)
    {
        var outbound = new List<string>();
        await using var factory = Create(new CountingResolver(), outbound);

        var response = await factory.CreateClient().PostAsJsonAsync("/api/rf/bookmarks", new { name = "Receiver", url });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<ValidationProblemDetails>())!.Errors.ContainsKey("url"));
        Assert.Equal(0, await factory.WithDbAsync(db => db.RfStationBookmarks.CountAsync()));
        Assert.Empty(outbound);
    }

    [Fact]
    public async Task Bookmarks_are_validated_saved_listed_searched_and_deleted_without_ever_being_fetched()
    {
        var resolver = new CountingResolver();
        var outbound = new List<string>();
        await using var factory = Create(resolver, outbound);
        var client = factory.CreateClient();

        var created = await client.PostAsJsonAsync("/api/rf/bookmarks",
            new { name = "Remote receiver", url = "https://sdr.example.com/#f=7030", frequencyHz = 7030000, mode = "CW", gridLocator = "jo01", notes = "Night band" });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var bookmark = (await created.Content.ReadFromJsonAsync<RfBookmarkDto>())!;
        Assert.Equal(("JO01", "https://sdr.example.com/#f=7030"), (bookmark.GridLocator, bookmark.Url));
        Assert.Equal(1, resolver.Lookups); // DNS validation only
        Assert.Single((await client.GetFromJsonAsync<List<RfBookmarkDto>>("/api/rf/bookmarks"))!);

        var hit = (await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=remote%20receiver"))!.Hits.Single(h => h.ModuleKey == "rf");
        Assert.Equal(("Bookmark", "https://sdr.example.com/#f=7030"), (hit.Badge, hit.ExternalUrl));
        var band = (await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=radiosondes"))!.Hits.Single(h => h.ModuleKey == "rf");
        Assert.Equal("/rf#rf-bands", band.RoutePath);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rf/bookmarks/{bookmark.Id}")).StatusCode);
        Assert.Empty(outbound);
    }

    [Fact]
    public async Task With_live_discovery_off_startup_makes_no_outbound_http_requests_or_dns_lookups()
    {
        var resolver = new CountingResolver();
        var outbound = new List<string>();
        await using var factory = Create(resolver, outbound);
        var client = factory.CreateClient();

        (await client.GetAsync("/health")).EnsureSuccessStatusCode();
        (await client.GetAsync("/api/rf/config")).EnsureSuccessStatusCode();
        (await client.GetAsync("/api/rf/v3-check?freqHz=144390000")).EnsureSuccessStatusCode();
        await Task.Delay(1500); // longer than any module's startup delay

        Assert.Empty(outbound);
        Assert.Equal(0, resolver.Lookups);
        // The receiver service is registered but idle: PulseApiFactory turns RfBench:AutoDiscoverOnStartup off.
        Assert.Contains(factory.Services.GetServices<IHostedService>(), s => s is RfReceiverDiscoveryService);
        Assert.Equal(0, await factory.WithDbAsync(db => db.RfLiveReceivers.CountAsync()));
        Assert.Equal(10, await factory.WithDbAsync(db => db.RfBandAllocations.CountAsync()));
    }
}
