using System.Security.Cryptography;

namespace Ledgent.Core;

/// <summary>
/// ULID generation. SPEC.md §3.2 requires entry ids to be ULIDs and server-assigned.
///
/// 128 bits: 48-bit big-endian millisecond timestamp, then 80 bits of randomness,
/// rendered as 26 characters of Crockford base32. Lexicographic order on the string
/// matches creation order, which §8.3's "ties break by id descending" relies on.
///
/// Implemented here rather than taken as a dependency: it is 40 lines, and SPEC.md
/// §16 (threat T16) calls for keeping this process a small, boring dependency.
/// </summary>
public static class Ulid
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string New(DateTimeOffset timestamp)
    {
        var ms = timestamp.ToUnixTimeMilliseconds();
        if (ms < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestamp), "ULID timestamps must be at or after the Unix epoch.");
        }

        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = (byte)(ms >> 40);
        bytes[1] = (byte)(ms >> 32);
        bytes[2] = (byte)(ms >> 24);
        bytes[3] = (byte)(ms >> 16);
        bytes[4] = (byte)(ms >> 8);
        bytes[5] = (byte)ms;
        RandomNumberGenerator.Fill(bytes[6..]);

        return Encode(bytes);
    }

    /// <summary>
    /// True if the value is a syntactically valid ULID. Used to reject client-supplied
    /// or malformed ids before they reach storage.
    /// </summary>
    public static bool IsValid(string? value)
    {
        if (value is null || value.Length != 26)
        {
            return false;
        }

        // The first character encodes the top 3 bits of the 48-bit timestamp, so it
        // cannot exceed '7' without overflowing.
        if (value[0] > '7')
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!Alphabet.Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string Encode(ReadOnlySpan<byte> bytes)
    {
        // 16 bytes = 128 bits, encoded as 26 base32 characters (130 bits), so the
        // leading character carries 2 bits of padding.
        Span<char> chars = stackalloc char[26];
        var bits = 0;
        var accumulator = 0;
        var index = 26;

        for (var i = bytes.Length - 1; i >= 0; i--)
        {
            accumulator |= bytes[i] << bits;
            bits += 8;

            while (bits >= 5)
            {
                chars[--index] = Alphabet[accumulator & 0x1F];
                accumulator >>= 5;
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            chars[--index] = Alphabet[accumulator & 0x1F];
        }

        while (index > 0)
        {
            chars[--index] = Alphabet[0];
        }

        return new string(chars);
    }
}
