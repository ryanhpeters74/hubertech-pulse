using Microsoft.AspNetCore.Http.Features;

namespace Hubertech.Pulse.Api.Modules.Rf;

/// <summary>A request body or the first multipart file, read with a hard size cap.</summary>
public sealed record BoundedUpload(byte[] Bytes, string? FileName, string? ContentType)
{
    public bool LooksLikeJson
    {
        get
        {
            if (FileName?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) == true) return true;
            if (FileName?.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) == true) return false;
            if (ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true) return true;
            if (ContentType?.Contains("csv", StringComparison.OrdinalIgnoreCase) == true) return false;
            foreach (var b in Bytes)
            {
                if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0xEF or 0xBB or 0xBF) continue;
                return b == (byte)'[';
            }
            return false;
        }
    }

    /// <summary>Null when the content exceeds <paramref name="maxBytes"/>.</summary>
    public static async Task<BoundedUpload?> ReadAsync(HttpRequest request, int maxBytes, CancellationToken ct)
    {
        if (request.ContentLength > maxBytes + 64 * 1024)
        {
            return null;
        }
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = maxBytes + 64 * 1024 }, ct);
            var file = form.Files.FirstOrDefault();
            if (file is null) return new BoundedUpload([], null, null);
            if (file.Length > maxBytes) return null;
            await using var stream = file.OpenReadStream();
            var fileBytes = await ReadCappedAsync(stream, maxBytes, ct);
            return fileBytes is null ? null : new BoundedUpload(fileBytes, file.FileName, file.ContentType);
        }

        var bytes = await ReadCappedAsync(request.Body, maxBytes, ct);
        return bytes is null ? null : new BoundedUpload(bytes, null, request.ContentType);
    }

    private static async Task<byte[]?> ReadCappedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
