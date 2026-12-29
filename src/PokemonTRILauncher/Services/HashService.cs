using System.IO;
using System.Security.Cryptography;

namespace PokemonTRILauncher.Services;

public static class HashService
{
    private const int BufferSize = 81920; // 80 KB

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            useAsync: true);

        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public static bool AreHashesEqual(string? hashA, string? hashB)
    {
        if (string.IsNullOrWhiteSpace(hashA) || string.IsNullOrWhiteSpace(hashB))
        {
            return false;
        }

        return string.Equals(hashA.Trim(), hashB.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidSha256Hex(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var trimmed = hash.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        foreach (var c in trimmed)
        {
            var isHex = (c >= '0' && c <= '9') ||
                        (c >= 'a' && c <= 'f') ||
                        (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
