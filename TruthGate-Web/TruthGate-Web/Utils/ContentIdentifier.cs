using System.Numerics;

namespace TruthGate_Web.Utils;

/// <summary>Bounded CID/peer-ID validation before placing an untrusted identifier in a URL path.</summary>
public static class ContentIdentifier
{
    private const string Base58 = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private const string Base36 = "0123456789abcdefghijklmnopqrstuvwxyz";

    public static bool IsCid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 512) return false;
        if (value.StartsWith("Qm", StringComparison.Ordinal))
            return TryRadix(value, Base58, out var v0) && v0.Length == 34 && v0[0] == 0x12 && v0[1] == 0x20;
        if (!TryDecodeMultibase(value, out var bytes)) return false;
        var offset = 0;
        return ReadVarint(bytes, ref offset, out var version) && version == 1 &&
            ReadVarint(bytes, ref offset, out var codec) && codec != 0 && ValidMultihash(bytes, offset);
    }

    public static bool IsIpnsName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 512) return false;
        if (TryDecodeMultibase(value, out var bytes))
        {
            var offset = 0;
            if (ReadVarint(bytes, ref offset, out var version) && version == 1 &&
                ReadVarint(bytes, ref offset, out var codec) && codec == 0x72 && ValidMultihash(bytes, offset)) return true;
        }
        if (TryRadix(value, Base58, out var peer) && ValidMultihash(peer, 0)) return true;
        // DNSLink names are hostname-only, never an authority, URL, path or query.
        return value.Length <= 253 && value.Contains('.') && !value.EndsWith('.') &&
            Uri.CheckHostName(value) == UriHostNameType.Dns &&
            value.Split('.').All(label => label.Length is > 0 and <= 63 &&
                char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
                label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    public static bool IsSafePath(string? path)
    {
        if (path is null) return true;
        if (path.Contains('\\') || path.Contains('?') || path.Contains('#') || path.Any(char.IsControl)) return false;
        foreach (var segment in path.Split('/'))
        {
            string decoded;
            try { decoded = Uri.UnescapeDataString(segment); } catch { return false; }
            if (decoded is "." or ".." || decoded.Contains('/') || decoded.Contains('\\') || decoded.Any(char.IsControl)) return false;
        }
        return true;
    }

    private static bool TryDecodeMultibase(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length < 2 || value.Length > 512) return false;
        if (value[0] == 'z') return TryRadix(value[1..], Base58, out bytes);
        if (value[0] == 'k') return TryRadix(value[1..], Base36, out bytes);
        if (value[0] is not ('b' or 'B')) return false;
        var alphabet = value[0] == 'b' ? "abcdefghijklmnopqrstuvwxyz234567" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var result = new List<byte>();
        var bits = 0; var buffer = 0;
        foreach (var c in value.AsSpan(1))
        {
            var digit = alphabet.IndexOf(c);
            if (digit < 0) return false;
            buffer = (buffer << 5) | digit; bits += 5;
            if (bits >= 8) { bits -= 8; result.Add((byte)(buffer >> bits)); buffer &= (1 << bits) - 1; }
        }
        if (bits >= 5 || buffer != 0) return false;
        bytes = result.ToArray();
        return true;
    }

    private static bool TryRadix(string value, string alphabet, out byte[] bytes)
    {
        bytes = [];
        if (value.Length is 0 or > 512) return false;
        BigInteger number = 0;
        foreach (var c in value)
        {
            var digit = alphabet.IndexOf(c);
            if (digit < 0) return false;
            number = number * alphabet.Length + digit;
        }
        var raw = number.ToByteArray(isUnsigned: true, isBigEndian: true);
        var zeroes = value.TakeWhile(c => c == alphabet[0]).Count();
        if (number.IsZero) raw = [];
        bytes = new byte[zeroes + raw.Length];
        raw.CopyTo(bytes, zeroes);
        return true;
    }

    private static bool ValidMultihash(byte[] bytes, int offset) =>
        ReadVarint(bytes, ref offset, out _) && ReadVarint(bytes, ref offset, out var length) &&
        length > 0 && length == (ulong)(bytes.Length - offset);

    private static bool ReadVarint(byte[] bytes, ref int offset, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && offset < bytes.Length; shift += 7)
        {
            var b = bytes[offset++];
            if (shift == 63 && b > 1) return false;
            value |= (ulong)(b & 127) << shift;
            if ((b & 128) == 0) return shift == 0 || b != 0;
        }
        return false;
    }
}
