using System.Buffers.Binary;
using System.Globalization;

namespace MusicVault;

public static class DigestText
{
    public static byte[] Base32(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var unpadded = value.TrimEnd('=');
        if (unpadded.Length % 8 is 1 or 3 or 6 || (value.Length != unpadded.Length &&
            value.Length != (unpadded.Length + 7) / 8 * 8))
            throw new InvalidDataException("Invalid Base32 length");
        var bytes = new byte[unpadded.Length * 5 / 8];
        int bits = 0, buffer = 0, index = 0;
        foreach (char c in unpadded.ToUpperInvariant())
        {
            int digit = alphabet.IndexOf(c);
            if (digit < 0)
                throw new InvalidDataException("Invalid Base32 digit");
            buffer = (buffer << 5) | digit;
            bits += 5;
            if (bits < 8)
                continue;
            bits -= 8;
            bytes[index++] = (byte)(buffer >> bits);
        }
        if ((buffer & ((1 << bits) - 1)) != 0)
            throw new InvalidDataException("Nonzero Base32 padding");
        return bytes;
    }

    public static string Canonical(string role, string value, int hexLength)
    {
        if (value.StartsWith("base32:", StringComparison.OrdinalIgnoreCase))
            return Convert.ToHexString(Base32(value[7..]));
        if (value.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var bytes = Convert.FromBase64String(value[7..]);
                if (Convert.ToBase64String(bytes) != value[7..])
                    throw new FormatException();
                return Convert.ToHexString(bytes);
            }
            catch (FormatException) { throw new InvalidDataException("Invalid Base64 digest"); }
        }
        if (value.StartsWith("dec:", StringComparison.OrdinalIgnoreCase))
        {
            if (!(role.StartsWith("CRC") || role == "ADLER32" || role is "XXHASH32" or "XXHASH64" or "XXH364")
                || !ulong.TryParse(value[4..], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new InvalidDataException("Invalid unsigned decimal checksum");
            return number.ToString("X" + hexLength, CultureInfo.InvariantCulture);
        }
        if (role == "TTH" && value.Length == 39)
            return Convert.ToHexString(Base32(value));
        return value.StartsWith("hex:", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;
    }
}
