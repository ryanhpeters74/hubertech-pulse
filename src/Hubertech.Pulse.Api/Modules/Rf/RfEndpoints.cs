using System.Globalization;
using Hubertech.Pulse.Api.Infrastructure.Hosting;
using Hubertech.Pulse.Api.Infrastructure.Rf;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Rf;

public sealed record RfConfigDto(
    string? DefaultHomeGrid, IReadOnlyList<string> Modules, IReadOnlyList<string> DipoleSuitabilities, string MapStyleUrl,
    bool LiveDiscovery, IReadOnlyList<string> TuneModes);

public sealed record GridPointDto(string Locator, double Latitude, double Longitude);

public sealed record GridResultDto(
    string Locator, double Latitude, double Longitude, GridPointDto? From, double? DistanceKm, double? DistanceMi, double? BearingDeg);

public sealed record RfBandDto(
    Guid Id, string ModuleName, string Label, long StartHz, long EndHz, string Modulation, string DipoleSuitability, string Notes)
{
    public static RfBandDto From(RfBandAllocation b) => new(b.Id, b.ModuleName, b.Label, b.StartHz, b.EndHz, b.Modulation, b.DipoleSuitability, b.Notes);
}

public sealed record V3CheckDto(
    long FrequencyHz, bool Supported, string Mode, string ModeLabel, IReadOnlyList<string> Warnings, IReadOnlyList<string> Notes,
    IReadOnlyList<RfBandDto> Bands);

public sealed record RfLogDto(
    Guid Id, DateTimeOffset CapturedUtc, string ModuleName, long FrequencyHz, string Mode, string? GridLocator,
    double? Latitude, double? Longitude, double? DistanceKm, double? BearingDeg, double? SnrDb, string? CallsignOrId,
    string? Notes, string? SourceFileName)
{
    public static RfLogDto From(RfLogEntry l) => new(l.Id, l.CapturedUtc, l.ModuleName, l.FrequencyHz, l.Mode, l.GridLocator,
        l.Latitude, l.Longitude, l.DistanceKm, l.BearingDeg, l.SnrDb, l.CallsignOrId, l.Notes, l.SourceFileName);
}

public sealed record RfLogPageDto(int Page, int PageSize, int Total, int TotalPages, IReadOnlyList<RfLogDto> Items);

public sealed record CreateRfLogRequest(
    DateTimeOffset? CapturedUtc, string? ModuleName, long? FrequencyHz, string? Mode, string? GridLocator, double? SnrDb,
    string? CallsignOrId, string? Notes);

public sealed record ImportResultDto(int Imported, int Skipped, IReadOnlyList<ImportErrorDto> Errors);

public sealed record BandImportResultDto(int Imported, int Updated, int Skipped, IReadOnlyList<ImportErrorDto> Errors);

public sealed record RfBookmarkDto(
    Guid Id, string Name, string Url, long? FrequencyHz, string? Mode, string? GridLocator, string? Notes, DateTimeOffset CreatedUtc)
{
    public static RfBookmarkDto From(RfStationBookmark b) => new(b.Id, b.Name, b.Url, b.FrequencyHz, b.Mode, b.GridLocator, b.Notes, b.CreatedUtc);
}

public sealed record CreateBookmarkRequest(string? Name, string? Url, long? FrequencyHz, string? Mode, string? GridLocator, string? Notes);

public sealed record RfLogQueryParameters(
    string? Q, string? Module, long? MinHz, long? MaxHz, string? Sort, string? Dir, int? Page, int? PageSize);

public static class RfEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;
    public const int MaxBandImportBytes = 1024 * 1024;
    public const int MaxLogImportBytes = 5 * 1024 * 1024;
    public const int MaxReportedErrors = 200;

    public static readonly IReadOnlyList<string> LogSortFields = ["capturedUtc", "frequencyHz", "moduleName", "mode", "distanceKm", "snrDb"];

    public static IEndpointRouteBuilder MapRfBenchEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/rf").WithTags("RfBench");
        var write = RateLimitPolicies.WriteEndpoints;

        api.MapGet("/config", GetConfig);
        api.MapGet("/grid", GetGrid);
        api.MapGet("/grid/encode", EncodeGrid);
        api.MapGet("/v3-check", V3Check);

        api.MapGet("/bands", GetBands);
        api.MapPost("/bands/import", ImportBands).RequireRateLimiting(write);

        api.MapGet("/logs", GetLogs);
        api.MapPost("/logs", CreateLog).RequireRateLimiting(write);
        api.MapDelete("/logs/{id:guid}", DeleteLog).RequireRateLimiting(write);
        api.MapPost("/logs/import", ImportLogs).RequireRateLimiting(write);

        api.MapGet("/bookmarks", GetBookmarks);
        api.MapPost("/bookmarks", CreateBookmark).RequireRateLimiting(write);
        api.MapDelete("/bookmarks/{id:guid}", DeleteBookmark).RequireRateLimiting(write);
        return app;
    }

    private static async Task<RfConfigDto> GetConfig(
        PulseDbContext db, IOptions<RfBenchOptions> options, RfReceiverDiscoveryService discovery, CancellationToken ct)
    {
        var modules = await db.RfBandAllocations.Select(b => b.ModuleName).Distinct().OrderBy(m => m).ToListAsync(ct);
        return new RfConfigDto(options.Value.ValidHomeGrid, modules, DipoleSuitability.All, options.Value.MapStyleUrl,
            discovery.AutoEnabled, ReceiverDeepLinkBuilder.Modes);
    }

    // ---------------------------------------------------------------- Grid + V3

    private static Results<Ok<GridResultDto>, ValidationProblem> GetGrid(string? locator, string? from, IOptions<RfBenchOptions> options)
    {
        var errors = new Dictionary<string, string[]>();
        var target = MaidenheadConverter.Normalize(locator);
        if (target is null) errors["locator"] = ["Enter a 4- or 6-character Maidenhead locator, e.g. FN31 or FN31pr."];

        var origin = string.IsNullOrWhiteSpace(from) ? options.Value.ValidHomeGrid : MaidenheadConverter.Normalize(from);
        if (!string.IsNullOrWhiteSpace(from) && origin is null) errors["from"] = ["The 'from' locator is not a valid Maidenhead locator."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        var point = MaidenheadConverter.Decode(target)!.Value;
        if (MaidenheadConverter.Decode(origin) is not { } home)
        {
            return TypedResults.Ok(new GridResultDto(target!, Round(point.Latitude), Round(point.Longitude), null, null, null, null));
        }

        var path = MaidenheadConverter.Between(home, point);
        return TypedResults.Ok(new GridResultDto(
            target!, Round(point.Latitude), Round(point.Longitude),
            new GridPointDto(origin!, Round(home.Latitude), Round(home.Longitude)),
            Math.Round(path.DistanceKm, 1), Math.Round(path.DistanceMi, 1), Math.Round(path.BearingDeg, 1)));
    }

    private static Results<Ok<GridPointDto>, ValidationProblem> EncodeGrid(double? lat, double? lon) =>
        lat is { } la && lon is { } lo && MaidenheadConverter.Encode(la, lo) is { } locator
            ? TypedResults.Ok(new GridPointDto(locator, la, lo))
            : TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["lat"] = ["Latitude must be between -90 and 90 and longitude between -180 and 180."],
            });

    private static async Task<Results<Ok<V3CheckDto>, ValidationProblem>> V3Check(long? freqHz, PulseDbContext db, CancellationToken ct)
    {
        if (freqHz is not (> 0 and <= RfLogBuilder.MaxFrequencyHz))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["freqHz"] = ["Frequency must be a whole number of Hz between 1 and 300 GHz."],
            });
        }
        var result = RtlSdrV3Analyzer.Analyze(freqHz.Value);
        var bands = await BandsAt(db.RfBandAllocations.AsNoTracking(), freqHz.Value).OrderBy(b => b.StartHz).ThenBy(b => b.Label).ToListAsync(ct);
        return TypedResults.Ok(new V3CheckDto(result.FrequencyHz, result.Supported, result.Mode, result.ModeLabel, result.Warnings,
            result.Notes, bands.Select(RfBandDto.From).ToList()));
    }

    // ---------------------------------------------------------------- Bands

    /// <summary>Inclusive overlap: a single-frequency allocation (start = end) matches exactly that frequency.</summary>
    public static IQueryable<RfBandAllocation> BandsAt(IQueryable<RfBandAllocation> query, long hz) =>
        query.Where(b => b.StartHz <= hz && b.EndHz >= hz);

    private static async Task<List<RfBandDto>> GetBands(long? freqHz, string? module, string? suitability, PulseDbContext db, CancellationToken ct)
    {
        var query = db.RfBandAllocations.AsNoTracking();
        if (freqHz is { } hz) query = BandsAt(query, hz);
        if (!string.IsNullOrWhiteSpace(module))
        {
            var name = module.Trim();
            query = query.Where(b => b.ModuleName == name);
        }
        if (!string.IsNullOrWhiteSpace(suitability))
        {
            var value = DipoleSuitability.Normalize(suitability) ?? suitability.Trim();
            query = query.Where(b => b.DipoleSuitability == value);
        }
        return (await query.OrderBy(b => b.StartHz).ThenBy(b => b.Label).ToListAsync(ct)).Select(RfBandDto.From).ToList();
    }

    private static async Task<Results<Ok<BandImportResultDto>, ProblemHttpResult>> ImportBands(HttpRequest request, PulseDbContext db, CancellationToken ct)
    {
        var upload = await BoundedUpload.ReadAsync(request, MaxBandImportBytes, ct);
        if (upload is null) return TooLarge("Band imports are limited to 1 MB.");

        IReadOnlyList<RawRecord> records;
        try
        {
            records = RecordReader.ReadJsonArray(upload.Bytes);
        }
        catch (ImportFormatException ex)
        {
            return BadRequest(ex.Message);
        }

        var byKey = (await db.RfBandAllocations.ToListAsync(ct)).ToDictionary(b => (b.ModuleName, b.Label));
        var errors = new List<ImportErrorDto>();
        int imported = 0, updated = 0;
        foreach (var record in records)
        {
            var (band, error) = ParseBand(record);
            if (band is null)
            {
                errors.Add(new ImportErrorDto(record.Row, error!));
                continue;
            }
            if (byKey.TryGetValue((band.ModuleName, band.Label), out var current))
            {
                current.StartHz = band.StartHz;
                current.EndHz = band.EndHz;
                current.Modulation = band.Modulation;
                current.DipoleSuitability = band.DipoleSuitability;
                current.Notes = band.Notes;
                updated++;
            }
            else
            {
                band.Id = Guid.CreateVersion7();
                db.RfBandAllocations.Add(band);
                byKey[(band.ModuleName, band.Label)] = band;
                imported++;
            }
        }

        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new BandImportResultDto(imported, updated, errors.Count, errors.Take(MaxReportedErrors).ToList()));
    }

    private static (RfBandAllocation? Band, string? Error) ParseBand(RawRecord r)
    {
        var problems = new List<string>();
        var module = r.Get("moduleName") ?? string.Empty;
        var label = r.Get("label") ?? string.Empty;
        var modulation = r.Get("modulation") ?? string.Empty;
        var notes = r.Get("notes") ?? string.Empty;
        if (module.Length is 0 or > RfModel.MaxModuleNameLength) problems.Add("moduleName is required.");
        if (label.Length is 0 or > RfModel.MaxLabelLength) problems.Add("label is required.");
        if (modulation.Length is 0 or > RfModel.MaxModeLength) problems.Add("modulation is required.");
        if (notes.Length > RfModel.MaxNotesLength) problems.Add("notes are too long.");
        var start = ParseHz(r.Get("startHz"));
        var end = ParseHz(r.Get("endHz"));
        if (start is null) problems.Add("startHz must be a whole number of Hz between 1 and 300 GHz.");
        if (end is null) problems.Add("endHz must be a whole number of Hz between 1 and 300 GHz.");
        if (start > end) problems.Add("startHz must not be greater than endHz.");
        var dipole = DipoleSuitability.Normalize(r.Get("dipoleSuitability"));
        if (dipole is null) problems.Add($"dipoleSuitability must be one of: {string.Join(", ", DipoleSuitability.All)}.");

        if (problems.Count > 0)
        {
            return (null, string.Join(" ", problems));
        }
        return (new RfBandAllocation
        {
            ModuleName = module, Label = label, StartHz = start!.Value, EndHz = end!.Value,
            Modulation = modulation, DipoleSuitability = dipole!, Notes = notes,
        }, null);
    }

    private static long? ParseHz(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hz) && hz is > 0 and <= RfLogBuilder.MaxFrequencyHz ? hz : null;

    // ---------------------------------------------------------------- Logs

    private static async Task<Results<Ok<RfLogPageDto>, ValidationProblem>> GetLogs(
        [AsParameters] RfLogQueryParameters p, PulseDbContext db, CancellationToken ct)
    {
        var sort = p.Sort is null ? "capturedUtc" : LogSortFields.FirstOrDefault(f => f.Equals(p.Sort, StringComparison.OrdinalIgnoreCase));
        var descending = p.Dir is null ? sort == "capturedUtc" : p.Dir.Equals("desc", StringComparison.OrdinalIgnoreCase);
        var errors = new Dictionary<string, string[]>();
        if (sort is null) errors["sort"] = [$"Sort must be one of: {string.Join(", ", LogSortFields)}."];
        if (p.Dir is not null && !p.Dir.Equals("asc", StringComparison.OrdinalIgnoreCase) && !p.Dir.Equals("desc", StringComparison.OrdinalIgnoreCase))
        {
            errors["dir"] = ["Dir must be asc or desc."];
        }
        if (p.MinHz > p.MaxHz) errors["minHz"] = ["minHz must not be greater than maxHz."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        var query = db.RfLogEntries.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(p.Q))
        {
            foreach (var term in p.Q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(8))
            {
                var pattern = Like(term);
                query = query.Where(l => EF.Functions.Like(l.ModuleName, pattern, "\\") || EF.Functions.Like(l.Mode, pattern, "\\")
                    || (l.CallsignOrId != null && EF.Functions.Like(l.CallsignOrId, pattern, "\\"))
                    || (l.GridLocator != null && EF.Functions.Like(l.GridLocator, pattern, "\\"))
                    || (l.Notes != null && EF.Functions.Like(l.Notes, pattern, "\\")));
            }
        }
        if (!string.IsNullOrWhiteSpace(p.Module))
        {
            var module = p.Module.Trim();
            query = query.Where(l => l.ModuleName == module);
        }
        if (p.MinHz is { } min) query = query.Where(l => l.FrequencyHz >= min);
        if (p.MaxHz is { } max) query = query.Where(l => l.FrequencyHz <= max);

        var total = await query.CountAsync(ct);
        var page = Math.Max(1, p.Page ?? 1);
        var pageSize = Math.Clamp(p.PageSize ?? DefaultPageSize, 1, MaxPageSize);
        IOrderedQueryable<RfLogEntry> ordered = (sort, descending) switch
        {
            ("frequencyHz", false) => query.OrderBy(l => l.FrequencyHz),
            ("frequencyHz", true) => query.OrderByDescending(l => l.FrequencyHz),
            ("moduleName", false) => query.OrderBy(l => l.ModuleName),
            ("moduleName", true) => query.OrderByDescending(l => l.ModuleName),
            ("mode", false) => query.OrderBy(l => l.Mode),
            ("mode", true) => query.OrderByDescending(l => l.Mode),
            // Rows without a value always sort last.
            ("distanceKm", false) => query.OrderBy(l => l.DistanceKm == null).ThenBy(l => l.DistanceKm),
            ("distanceKm", true) => query.OrderBy(l => l.DistanceKm == null).ThenByDescending(l => l.DistanceKm),
            ("snrDb", false) => query.OrderBy(l => l.SnrDb == null).ThenBy(l => l.SnrDb),
            ("snrDb", true) => query.OrderBy(l => l.SnrDb == null).ThenByDescending(l => l.SnrDb),
            (_, false) => query.OrderBy(l => l.CapturedUtc),
            _ => query.OrderByDescending(l => l.CapturedUtc),
        };
        var items = await ordered.ThenByDescending(l => l.CapturedUtc).ThenBy(l => l.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        return TypedResults.Ok(new RfLogPageDto(page, pageSize, total, (int)Math.Ceiling(total / (double)pageSize),
            items.Select(RfLogDto.From).ToList()));
    }

    private static async Task<Results<Created<RfLogDto>, ValidationProblem>> CreateLog(
        CreateRfLogRequest request, string? homeGrid, PulseDbContext db, IOptions<RfBenchOptions> options, CancellationToken ct)
    {
        var fields = new RfLogFields(request.CapturedUtc, request.ModuleName, request.FrequencyHz, request.Mode, request.GridLocator,
            request.SnrDb, request.CallsignOrId, request.Notes);
        var (entry, errors) = RfLogBuilder.Build(fields, ResolveHome(homeGrid, options.Value), null);
        if (entry is null) return TypedResults.ValidationProblem(errors.ToDictionary(e => e.Key, e => new[] { e.Value }));

        db.RfLogEntries.Add(entry);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/rf/logs/{entry.Id}", RfLogDto.From(entry));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteLog(Guid id, PulseDbContext db, CancellationToken ct) =>
        await db.RfLogEntries.Where(l => l.Id == id).ExecuteDeleteAsync(ct) > 0 ? TypedResults.NoContent() : TypedResults.NotFound();

    /// <summary>
    /// JSON array or CSV (request body or multipart upload, 5 MB). Valid rows are saved even when others are not;
    /// errors name the row: the 1-based array position for JSON, the file line number for CSV (header = line 1).
    /// </summary>
    private static async Task<Results<Ok<ImportResultDto>, ProblemHttpResult>> ImportLogs(
        HttpRequest request, string? homeGrid, PulseDbContext db, IOptions<RfBenchOptions> options, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(homeGrid) && !MaidenheadConverter.IsValid(homeGrid))
        {
            return BadRequest("homeGrid is not a valid 4- or 6-character Maidenhead locator.");
        }

        var upload = await BoundedUpload.ReadAsync(request, MaxLogImportBytes, ct);
        if (upload is null) return TooLarge("Log imports are limited to 5 MB.");
        if (upload.Bytes.Length == 0) return BadRequest("The upload is empty.");

        IReadOnlyList<RawRecord> records;
        try
        {
            records = upload.LooksLikeJson
                ? RecordReader.ReadJsonArray(upload.Bytes)
                : RecordReader.ReadCsv(upload.Bytes, RfLogColumns.Required);
        }
        catch (ImportFormatException ex)
        {
            return BadRequest(ex.Message);
        }

        var home = ResolveHome(homeGrid, options.Value);
        var fileName = upload.FileName is null ? null : Path.GetFileName(upload.FileName);
        var sourceName = string.IsNullOrEmpty(fileName) ? null : fileName[..Math.Min(fileName.Length, 260)];
        var errors = new List<ImportErrorDto>();
        var entries = new List<RfLogEntry>();
        foreach (var record in records)
        {
            var (fields, parseErrors) = RfLogBuilder.Parse(record);
            var (entry, buildErrors) = RfLogBuilder.Build(fields, home, sourceName);
            foreach (var (key, message) in parseErrors)
            {
                buildErrors[key] = message; // "is not a number" explains more than "is required".
            }
            if (entry is null || parseErrors.Count > 0)
            {
                errors.Add(new ImportErrorDto(record.Row, RfLogBuilder.Describe(buildErrors)));
                continue;
            }
            entries.Add(entry);
        }

        db.RfLogEntries.AddRange(entries);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new ImportResultDto(entries.Count, errors.Count, errors.Take(MaxReportedErrors).ToList()));
    }

    private static string? ResolveHome(string? homeGrid, RfBenchOptions options) =>
        string.IsNullOrWhiteSpace(homeGrid) ? options.ValidHomeGrid : MaidenheadConverter.Normalize(homeGrid);

    // ---------------------------------------------------------------- Bookmarks

    private static async Task<List<RfBookmarkDto>> GetBookmarks(PulseDbContext db, CancellationToken ct) =>
        (await db.RfStationBookmarks.AsNoTracking().OrderBy(b => b.Name).ToListAsync(ct)).Select(RfBookmarkDto.From).ToList();

    private static async Task<Results<Created<RfBookmarkDto>, ValidationProblem>> CreateBookmark(
        CreateBookmarkRequest request, PulseDbContext db, SafeUrlValidator urlValidator, TimeProvider time, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 200) errors["name"] = ["Name is required (up to 200 characters)."];
        if (request.FrequencyHz is { } hz && hz is not (> 0 and <= RfLogBuilder.MaxFrequencyHz))
        {
            errors["frequencyHz"] = ["Frequency must be between 1 Hz and 300 GHz."];
        }
        string? grid = null;
        if (!string.IsNullOrWhiteSpace(request.GridLocator))
        {
            grid = MaidenheadConverter.Normalize(request.GridLocator);
            if (grid is null) errors["gridLocator"] = ["Grid locator must be a 4- or 6-character Maidenhead locator."];
        }
        var mode = request.Mode?.Trim();
        if (mode?.Length > RfModel.MaxModeLength) errors["mode"] = [$"Mode is limited to {RfModel.MaxModeLength} characters."];
        var notes = request.Notes?.Trim();
        if (notes?.Length > RfModel.MaxNotesLength) errors["notes"] = [$"Notes are limited to {RfModel.MaxNotesLength} characters."];

        string? url = null;
        if (string.IsNullOrWhiteSpace(request.Url) || request.Url.Length > RfModel.MaxUrlLength)
        {
            errors["url"] = ["URL is required."];
        }
        else
        {
            // Validation only (scheme, credentials, DNS must resolve to public addresses). The server never requests this URL.
            var validation = await urlValidator.ValidateAsync(request.Url, ct);
            if (!validation.IsAllowed) errors["url"] = [validation.Reason ?? "URL is not allowed."];
            else url = validation.Uri!.AbsoluteUri;
        }
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        var bookmark = new RfStationBookmark
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Url = url!,
            FrequencyHz = request.FrequencyHz,
            Mode = string.IsNullOrEmpty(mode) ? null : mode,
            GridLocator = grid,
            Notes = string.IsNullOrEmpty(notes) ? null : notes,
            CreatedUtc = time.GetUtcNow(),
        };
        db.RfStationBookmarks.Add(bookmark);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/rf/bookmarks/{bookmark.Id}", RfBookmarkDto.From(bookmark));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteBookmark(Guid id, PulseDbContext db, CancellationToken ct) =>
        await db.RfStationBookmarks.Where(b => b.Id == id).ExecuteDeleteAsync(ct) > 0 ? TypedResults.NoContent() : TypedResults.NotFound();

    // ---------------------------------------------------------------- Helpers

    public static string Like(string value) => "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private static double Round(double value) => Math.Round(value, 6);

    private static ProblemHttpResult BadRequest(string detail) => TypedResults.Problem(detail, statusCode: StatusCodes.Status400BadRequest);

    private static ProblemHttpResult TooLarge(string detail) => TypedResults.Problem(detail, statusCode: StatusCodes.Status413PayloadTooLarge);
}
