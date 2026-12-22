using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;

namespace MusicVault;

public static class Checksums
{
    public const string Version = "mv3.1";
    interface IState
    {
        void Append(ReadOnlySpan<byte> bytes);
        byte[] Finish();
    }

    sealed class PlatformHash(HashAlgorithmName name) : IState, IDisposable
    {
        readonly IncrementalHash hash = IncrementalHash.CreateHash(name);
        public void Append(ReadOnlySpan<byte> bytes) => hash.AppendData(bytes);
        public byte[] Finish() => hash.GetHashAndReset();
        public void Dispose() => hash.Dispose();
    }

    sealed class Crypto(IDigest digest) : IState
    {
        public void Append(ReadOnlySpan<byte> bytes) => digest.BlockUpdate(bytes);
        public byte[] Finish()
        {
            var result = new byte[digest.GetDigestSize()];
            digest.DoFinal(result, 0);
            return result;
        }
    }

    sealed class Xx(NonCryptographicHashAlgorithm hash) : IState
    {
        public void Append(ReadOnlySpan<byte> bytes) => hash.Append(bytes);
        public byte[] Finish() => hash.GetCurrentHash();
    }

    sealed class Adler : IState
    {
        uint a = 1, b;
        public void Append(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes)
            {
                a = (a + value) % 65521;
                b = (a + b) % 65521;
            }
        }
        public byte[] Finish()
        {
            byte[] result = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(result, (b << 16) | a);
            return result;
        }
    }

    sealed class Crc(int width, ulong initial, ulong xor, bool reverse, ulong[] table) : IState
    {
        ulong value = initial;
        public void Append(ReadOnlySpan<byte> bytes)
        {
            var v = value;
            if (reverse)
                foreach (byte b in bytes)
                    v = (v >> 8) ^ table[(byte)(v ^ b)];
            else
                foreach (byte b in bytes)
                    v = (v << 8) ^ table[(byte)((v >> (width - 8)) ^ b)];
            value = v;
        }
        public byte[] Finish()
        {
            Span<byte> result = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(result, value ^ xor);
            return result[(8 - width / 8)..].ToArray();
        }
    }

    static Func<IState> CrcFactory(int width, ulong polynomial, ulong initial, ulong xor, bool reverse)
    {
        var table = new ulong[256];
        int shift = reverse ? 0 : width - 1;
        for (int i = 0; i < 256; i++)
        {
            ulong v = (ulong)i << (reverse ? 0 : width - 8);
            for (int j = 0; j < 8; j++)
                v = (reverse ? v >> 1 : v << 1) ^ (((v >> shift) & 1) != 0 ? polynomial : 0);
            table[i] = v;
        }
        return () => new Crc(width, initial, xor, reverse, table);
    }

    // eMule convention includes MD4(empty) after an exact positive multiple of the part size.
    sealed class Ed2k : IState
    {
        const int PartSize = 9728000;
        readonly Crypto part = new(new MD4Digest()), tree = new(new MD4Digest());
        int used;
        bool multipart;
        public void Append(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int take = Math.Min(PartSize - used, bytes.Length);
                part.Append(bytes[..take]);
                bytes = bytes[take..];
                used += take;
                if (used != PartSize)
                    continue;
                tree.Append(part.Finish());
                multipart = true;
                used = 0;
            }
        }
        public byte[] Finish()
        {
            if (!multipart)
                return part.Finish();
            tree.Append(part.Finish());
            return tree.Finish();
        }
    }

    sealed class TigerTree : IState
    {
        readonly Crypto tiger = new(new TigerDigest());
        readonly byte[]?[] peaks = new byte[64][];
        int used;
        long count;
        byte[] Parent(byte[] left, byte[] right)
        {
            tiger.Append([1]);
            tiger.Append(left);
            tiger.Append(right);
            return tiger.Finish();
        }
        void Seal()
        {
            var digest = tiger.Finish();
            int level = 0;
            while (peaks[level] is { } left)
            {
                digest = Parent(left, digest);
                peaks[level++] = null;
            }
            peaks[level] = digest;
            count++;
            used = 0;
        }
        public void Append(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                if (used == 0)
                    tiger.Append([0]);
                int take = Math.Min(1024 - used, bytes.Length);
                tiger.Append(bytes[..take]);
                bytes = bytes[take..];
                used += take;
                if (used == 1024)
                    Seal();
            }
        }
        public byte[] Finish()
        {
            if (used == 0 && count == 0)
                tiger.Append([0]);
            if (used != 0 || count == 0)
                Seal();
            byte[]? root = null;
            foreach (var peak in peaks)
                if (peak != null)
                    root = root == null ? peak : Parent(peak, root);
            return root!;
        }
    }

    static readonly Dictionary<string, Func<IState>> providers = new()
    {
        ["CRC16ARC"] = CrcFactory(16, 0xA001, 0, 0, true),
        ["CRC16CCITTFALSE"] = CrcFactory(16, 0x1021, 65535, 0, false),
        ["CRC16X25"] = CrcFactory(16, 0x8408, 65535, 65535, true),
        ["CRC32"] = CrcFactory(32, 0xEDB88320, uint.MaxValue, uint.MaxValue, true),
        ["CRC32C"] = CrcFactory(32, 0x82F63B78, uint.MaxValue, uint.MaxValue, true),
        ["CRC64ECMA182"] = CrcFactory(64, 0x42F0E1EBA9EA3693, 0, 0, false),
        ["CRC64XZ"] = CrcFactory(64, 0xC96C5795D7870F42, ulong.MaxValue, ulong.MaxValue, true),
        ["ADLER32"] = () => new Adler(),
        ["XXHASH32"] = () => new Xx(new XxHash32()),
        ["XXHASH64"] = () => new Xx(new XxHash64()),
        ["XXH364"] = () => new Xx(new XxHash3()),
        ["XXH3128"] = () => new Xx(new XxHash128()),
        ["MD4"] = () => new Crypto(new MD4Digest()),
        ["MD5"] = () => new Crypto(new MD5Digest()),
        ["ED2K"] = () => new Ed2k(),
        ["SHA1"] = () => new Crypto(new Sha1Digest()),
        ["RIPEMD160"] = () => new Crypto(new RipeMD160Digest()),
        ["TIGER192"] = () => new Crypto(new TigerDigest()),
        ["TTH"] = () => new TigerTree(),
        ["SHA224"] = () => new Crypto(new Sha224Digest()),
        ["SHA256"] = () => new PlatformHash(HashAlgorithmName.SHA256),
        ["SHA384"] = () => new PlatformHash(HashAlgorithmName.SHA384),
        ["SHA512"] = () => new PlatformHash(HashAlgorithmName.SHA512),
        ["SHA3224"] = () => new Crypto(new Sha3Digest(224)),
        ["SHA3256"] = () => new Crypto(new Sha3Digest(256)),
        ["SHA3384"] = () => new Crypto(new Sha3Digest(384)),
        ["SHA3512"] = () => new Crypto(new Sha3Digest(512)),
        ["WHIRLPOOL"] = () => new Crypto(new WhirlpoolDigest()),
        ["BLAKE2B"] = () => new Crypto(new Blake2bDigest()),
        ["BLAKE2S"] = () => new Crypto(new Blake2sDigest()),
        ["BLAKE3"] = () => new Crypto(new Blake3Digest(256))
    };

    public static IReadOnlyCollection<string> Algorithms => providers.Keys;
    static IState Create(string key)
    {
        if (providers.TryGetValue(key, out var provider))
            return provider();
        var parts = key.Split('/');
        if (parts.Length == 2 && int.TryParse(parts[1], out int bits) && bits > 0 && bits % 8 == 0)
        {
            if (parts[0] == "BLAKE2B" && bits <= 512)
                return new Crypto(new Blake2bDigest(bits));
            if (parts[0] == "BLAKE2S" && bits <= 256)
                return new Crypto(new Blake2sDigest(bits));
        }
        throw new ArgumentException($"Unknown algorithm or parameters: {key}");
    }

    public static Dictionary<string, byte[]> Compute(Stream stream, IEnumerable<string> algorithms, CancellationToken token = default,
        Action? checkpoint = null, Action<int>? read = null)
    {
        var states = new Dictionary<string, IState>();
        const int size = 128 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            foreach (var id in algorithms.Distinct())
                states.Add(id, Create(id));
            if (states.Count == 0)
                throw new ArgumentException("Select at least one algorithm.");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                checkpoint?.Invoke();
                var n = stream.Read(buffer, 0, size);
                if (n == 0)
                    break;
                foreach (var state in states.Values)
                    state.Append(buffer.AsSpan(0, n));
                read?.Invoke(n);
            }
            token.ThrowIfCancellationRequested();
            return states.ToDictionary(s => s.Key, s => s.Value.Finish());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            foreach (var disposable in states.Values.OfType<IDisposable>())
                disposable.Dispose();
        }
    }
}
