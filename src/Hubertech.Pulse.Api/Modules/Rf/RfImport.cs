using System.Globalization;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Rf;

namespace Hubertech.Pulse.Api.Modules.Rf;

public sealed record ImportErrorDto(int Row, string Message);

public sealed class ImportFormatException(string message) : Exception(message);

/// <summary>One record as text, whichever format it came from, plus where it came from for error messages.</summary>
public sealed record RawRecord(int Row, IReadOnlyDictionary<string, string?> Fields)
{
    public string? Get(string name) => Fields.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}

public static class RfLogColumns
{
    public const string CapturedUtc = "capturedUtc";
    public const string ModuleName = "moduleName";
    public const string FrequencyHz = "frequencyHz";
    public const string Mode = "mode";
    public const string GridLocator = "gridLocator";
    public const string SnrDb = "snrDb";
    public const string CallsignOrId = "callsignOrId";
    public const string Notes = "notes";

    public static readonly IReadOnlyList<string> All = [CapturedUtc, ModuleName, FrequencyHz, Mode, GridLocator, SnrDb, CallsignOrId, Notes];
    public static readonly IReadOnlyList<string> Required = [CapturedUtc, ModuleName, FrequencyHz, Mode];
}

/// <summary>Typed log fields shared by manual entry and file import.</summary>
public sealed record RfLogFields(
    DateTimeOffset? CapturedUtc, string? ModuleName, long? FrequencyHz, string? Mode, string? GridLocator,
    double? SnrDb, string? CallsignOrId, string? Notes);

public static class RfLogBuilder
{
    public const long MaxFrequencyHz = 300_000_000_000; // 300 GHz

    /// <summary>
    /// Validates the fields and builds an entry. Latitude/longitude come from the entry's own locator; distance and
    /// bearing are filled in only when both it and <paramref name="homeGrid"/> are valid locators.
    /// </summary>
    public static (RfLogEntry? Entry, Dictionary<string, string> Errors) Build(RfLogFields f, string? homeGrid, string? sourceFileName)
    {
        var errors = new Dictionary<string, string>();
        if (f.CapturedUtc is null) errors[RfLogColumns.CapturedUtc] = "Capture time is required (ISO 8601, UTC assumed when no offset is given).";
        var module = f.ModuleName?.Trim() ?? string.Empty;
        if (module.Length is 0 or > RfModel.MaxModuleNameLength) errors[RfLogColumns.ModuleName] = $"Module name is required (up to {RfModel.MaxModuleNameLength} characters).";
        if (f.FrequencyHz is not (> 0 and <= MaxFrequencyHz)) errors[RfLogColumns.FrequencyHz] = "Frequency must be a whole number of Hz between 1 and 300 GHz.";
        var mode = f.Mode?.Trim() ?? string.Empty;
        if (mode.Length is 0 or > RfModel.MaxModeLength) errors[RfLogColumns.Mode] = $"Mode is required (up to {RfModel.MaxModeLength} characters).";

        string? grid = null;
        if (!string.IsNullOrWhiteSpace(f.GridLocator))
        {
            grid = MaidenheadConverter.Normalize(f.GridLocator);
            if (grid is null) errors[RfLogColumns.GridLocator] = "Grid locator must be a 4- or 6-character Maidenhead locator, e.g. FN31 or FN31pr.";
        }
        if (f.SnrDb is { } snr && (!double.IsFinite(snr) || snr is < -200 or > 200)) errors[RfLogColumns.SnrDb] = "SNR must be between -200 and 200 dB.";
        var callsign = f.CallsignOrId?.Trim();
        if (callsign?.Length > RfModel.MaxCallsignLength) errors[RfLogColumns.CallsignOrId] = $"Callsign/ID is limited to {RfModel.MaxCallsignLength} characters.";
        var notes = f.Notes?.Trim();
        if (notes?.Length > RfModel.MaxNotesLength) errors[RfLogColumns.Notes] = $"Notes are limited to {RfModel.MaxNotesLength} characters.";

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var entry = new RfLogEntry
        {
            Id = Guid.CreateVersion7(),
            CapturedUtc = f.CapturedUtc!.Value.ToUniversalTime(),
            ModuleName = module,
            FrequencyHz = f.FrequencyHz!.Value,
            Mode = mode,
            GridLocator = grid,
            SnrDb = f.SnrDb,
            CallsignOrId = string.IsNullOrEmpty(callsign) ? null : callsign,
            Notes = string.IsNullOrEmpty(notes) ? null : notes,
            SourceFileName = sourceFileName,
        };
        ApplyGeo(entry, homeGrid);
        return (entry, errors);
    }

    public static void ApplyGeo(RfLogEntry entry, string? homeGrid)
    {
        if (MaidenheadConverter.Decode(entry.GridLocator) is not { } point)
        {
            return;
        }
        entry.Latitude = Math.Round(point.Latitude, 6);
        entry.Longitude = Math.Round(point.Longitude, 6);
        if (MaidenheadConverter.Decode(homeGrid) is { } home)
        {
            var path = MaidenheadConverter.Between(home, point);
            entry.DistanceKm = Math.Round(path.DistanceKm, 3);
            entry.BearingDeg = Math.Round(path.BearingDeg, 2);
        }
    }

    /// <summary>Converts a text record into typed fields, reporting values that do not parse.</summary>
    public static (RfLogFields Fields, Dictionary<string, string> Errors) Parse(RawRecord record)
    {
        var errors = new Dictionary<string, string>();

        DateTimeOffset? captured = null;
        if (record.Get(RfLogColumns.CapturedUtc) is { } rawTime)
        {
            if (DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) captured = t;
            else errors[RfLogColumns.CapturedUtc] = $"'{Clip(rawTime)}' is not a valid date/time.";
        }

        long? frequency = null;
        if (record.Get(RfLogColumns.FrequencyHz) is { } rawFrequency)
        {
            if (long.TryParse(rawFrequency, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hz)) frequency = hz;
            else errors[RfLogColumns.FrequencyHz] = $"'{Clip(rawFrequency)}' is not a whole number of Hz.";
        }

        double? snr = null;
        if (record.Get(RfLogColumns.SnrDb) is { } rawSnr)
        {
            if (double.TryParse(rawSnr, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) snr = value;
            else errors[RfLogColumns.SnrDb] = $"'{Clip(rawSnr)}' is not a number.";
        }

        return (new RfLogFields(captured, record.Get(RfLogColumns.ModuleName), frequency, record.Get(RfLogColumns.Mode),
            record.Get(RfLogColumns.GridLocator), snr, record.Get(RfLogColumns.CallsignOrId), record.Get(RfLogColumns.Notes)), errors);
    }

    public static string Describe(Dictionary<string, string> errors) => string.Join(" ", errors.Select(e => $"{e.Key}: {e.Value}"));

    private static string Clip(string value) => value.Length <= 40 ? value : value[..40] + "…";
}

/// <summary>Reads import files into <see cref="RawRecord"/>s. Rows are numbered as a user would find them.</summary>
public static class RecordReader
{
    public const int MaxRecords = 50_000;

    /// <summary>JSON array of objects; row numbers are 1-based array positions.</summary>
    public static IReadOnlyList<RawRecord> ReadJsonArray(byte[] json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 16 });
        }
        catch (JsonException ex)
        {
            throw new ImportFormatException($"Invalid JSON: {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ImportFormatException("Expected a JSON array of objects.");
            }
            if (document.RootElement.GetArrayLength() > MaxRecords)
            {
                throw new ImportFormatException($"Too many rows: the limit is {MaxRecords}.");
            }

            var records = new List<RawRecord>();
            var row = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                row++;
                var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        fields[property.Name] = property.Value.ValueKind switch
                        {
                            JsonValueKind.String => property.Value.GetString(),
                            JsonValueKind.Number => property.Value.GetRawText(),
                            JsonValueKind.True => "true",
                            JsonValueKind.False => "false",
                            _ => null,
                        };
                    }
                }
                records.Add(new RawRecord(row, fields));
            }
            return records;
        }
    }

    /// <summary>
    /// RFC 4180 CSV with a header row (column names matched case-insensitively, any order). Quoted fields may hold
    /// commas, quotes ("") and line breaks. Row numbers are file line numbers, so the header is line 1.
    /// </summary>
    public static IReadOnlyList<RawRecord> ReadCsv(byte[] bytes, IReadOnlyList<string> requiredColumns)
    {
        var text = new UTF8Encoding(false, false).GetString(bytes).TrimStart('\uFEFF');
        var rows = ParseCsv(text);
        if (rows.Count == 0)
        {
            throw new ImportFormatException("The CSV file is empty.");
        }

        var header = rows[0].Fields.Select(h => h.Trim()).ToList();
        var missing = requiredColumns.Where(c => !header.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0)
        {
            throw new ImportFormatException($"The CSV header is missing required columns: {string.Join(", ", missing)}.");
        }
        if (rows.Count - 1 > MaxRecords)
        {
            throw new ImportFormatException($"Too many rows: the limit is {MaxRecords}.");
        }

        return rows.Skip(1)
            .Where(r => r.Fields.Any(f => !string.IsNullOrWhiteSpace(f)))
            .Select(r =>
            {
                var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < header.Count; i++)
                {
                    fields[header[i]] = i < r.Fields.Count ? r.Fields[i] : null;
                }
                return new RawRecord(r.Line, fields);
            })
            .ToList();
    }

    private static List<(int Line, List<string> Fields)> ParseCsv(string text)
    {
        var rows = new List<(int, List<string>)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var line = 1;
        var rowStart = 1;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else { if (c == '\n') line++; field.Append(c); }
                continue;
            }

            switch (c)
            {
                case '"' when field.Length == 0:
                    inQuotes = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    rows.Add((rowStart, fields));
                    fields = [];
                    line++;
                    rowStart = line;
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }

        if (inQuotes)
        {
            throw new ImportFormatException($"Unterminated quoted field starting on line {rowStart}.");
        }
        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            rows.Add((rowStart, fields));
        }
        return rows;
    }
}
