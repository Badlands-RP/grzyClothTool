using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace grzyClothTool.Shared;

public sealed record BlrpOutfitItem(string ModelPath, bool IsProp, int Slot, string[] TexturePaths);
public sealed record BlrpOutfitRequest(string GenderName, BlrpOutfitItem[] Items)
{
    public const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public static string PipeName(int pid) => $"BLRP-grzyClothTool-outfit-{pid}-v2";
    public static string RequestDirectory => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "BLRP-Outfit-Requests"));

    private static BlrpOutfitRequest Parse(ReadOnlySpan<byte> bytes)
    {
        var request = JsonSerializer.Deserialize<BlrpOutfitRequest>(bytes);
        if (request == null || request.GenderName is not ("male" or "female")
            || request.Items == null || request.Items.Length is < 1 or > 20)
            throw new InvalidDataException("Invalid BLRP outfit request.");

        var slots = new HashSet<(bool, int)>();
        foreach (var item in request.Items)
        {
            if (item == null || item.Slot < 0 || item.Slot > (item.IsProp ? 12 : 11)
                || !slots.Add((item.IsProp, item.Slot)) || !IsAsset(item.ModelPath, ".ydd")
                || item.TexturePaths == null || item.TexturePaths.Length > 26
                || item.TexturePaths.Any(path => !IsAsset(path, ".ytd")))
                throw new InvalidDataException("Invalid or unavailable BLRP outfit item.");
        }

        return request;
    }

    private static bool IsAsset(string? path, string extension) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    public static async Task<BlrpOutfitRequest> ReadPipeAsync(Stream pipe, CancellationToken cancellationToken)
    {
        byte[] prefix = new byte[1];
        int length = 0;
        for (int shift = 0; shift < 21; shift += 7)
        {
            await pipe.ReadExactlyAsync(prefix, cancellationToken);
            length |= (prefix[0] & 127) << shift;
            if ((prefix[0] & 128) == 0)
            {
                if (length is < 1 or > MaxBytes)
                    throw new InvalidDataException("Invalid BLRP outfit request length.");
                byte[] payload = new byte[length];
                await pipe.ReadExactlyAsync(payload, cancellationToken);
                return Parse(payload);
            }
        }
        throw new InvalidDataException("Invalid BLRP outfit request length.");
    }

    public static BlrpOutfitRequest ReadStartupFile(string path)
    {
        path = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(path), RequestDirectory, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
            throw new InvalidDataException("Invalid BLRP outfit request filename.");

        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 1 or > MaxBytes)
                throw new InvalidDataException("Invalid BLRP outfit request length.");
            byte[] payload = new byte[(int)file.Length];
            file.ReadExactly(payload);
            // StreamWriter variants may emit a UTF-8 BOM.
            return Parse(payload.AsSpan(payload.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
        }
        finally { File.Delete(path); }
    }
}
