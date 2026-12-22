using System.Text;

namespace MusicVault.Tests;

public sealed class ChecksumTests
{
    // Independent reference sources and byte conventions are documented in docs/review-m3.md.
    [Fact]
    public void EveryRegisteredAlgorithmHasAKnownAnswer()
    {
        var tested = new HashSet<string>();
        void Check(string message, string vectors)
        {
            var expected = vectors.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ')).ToDictionary(a => a[0], a => a[1]);
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(message));
            var results = Checksums.Compute(stream, expected.Keys);
            foreach (var (name, digest) in expected)
            {
                Assert.True(Convert.ToHexString(results[name]) == digest, $"{name} returned {Convert.ToHexString(results[name])}");
                tested.Add(name);
            }
        }
        Check("123456789", """
            CRC16ARC BB3D
            CRC16CCITTFALSE 29B1
            CRC16X25 906E
            CRC32 CBF43926
            CRC32C E3069283
            CRC64ECMA182 6C40DF5F0B497347
            CRC64XZ 995DC9BBDF1939FA
            ADLER32 091E01DE
            """);
        Check("", """
            XXHASH32 02CC5D05
            XXHASH64 EF46DB3751D8E999
            XXH364 2D06800538D394C2
            XXH3128 99AA06D3014798D86001C324468D497F
            BLAKE3 AF1349B9F5F9A1A6A0404DEA36DCC9499BCB25C9ADC112B7CC9A93CAE41F3262
            """);
        Check("abc", """
            MD4 A448017AAF21D8525FC10AE87AA6729D
            ED2K A448017AAF21D8525FC10AE87AA6729D
            TIGER192 2AAB1484E8C158F2BFB8C5FF41B57A525129131C957B5F93
            WHIRLPOOL 4E2448A4C6F486BB16B6562C73B4020BF3043E3A731BCE721AE1B303D97E6D4C7181EEBDB6C57E277D0E34957114CBD6C797FC9D95D8B582D225292076D4EEF5
            SHA224 23097D223405D8228642A477BDA255B32AADBCE4BDA0B3F7E36C9DA7
            SHA256 BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD
            SHA384 CB00753F45A35E8BB5A03D699AC65007272C32AB0EDED1631A8B605A43FF5BED8086072BA1E7CC2358BAECA134C825A7
            SHA512 DDAF35A193617ABACC417349AE20413112E6FA4E89A97EA20A9EEEE64B55D39A2192992A274FC1A836BA3C23A3FEEBBD454D4423643CE80E2A9AC94FA54CA49F
            SHA3224 E642824C3F8CF24AD09234EE7D3C766FC9A3A5168D0C94AD73B46FDF
            SHA3256 3A985DA74FE225B2045C172D6BD390BD855F086E3E9D525B46BFE24511431532
            SHA3384 EC01498288516FC926459F58E2C6AD8DF9B473CB0FC08C2596DA7CF0E49BE4B298D88CEA927AC7F539F1EDF228376D25
            SHA3512 B751850B1A57168A5693CD924B6B096E08F621827444F70D884F5D0240D2712E10E116E9192AF3C91A7EC57647E3934057340B4CF408D5A56592F8274EEC53F0
            MD5 900150983CD24FB0D6963F7D28E17F72
            RIPEMD160 8EB208F7E05D987A9B044A8E98C6B087F15A0BFC
            SHA1 A9993E364706816ABA3E25717850C26C9CD0D89D
            BLAKE2B BA80A53F981C4D0D6A2797B69F12F6E94C212F14685AC4B74B12BB6FDBFFA2D17D87C5392AAB792DC252D5DE4533CC9518D38AA8DBF1925AB92386EDD4009923
            BLAKE2S 508C5E8C327C14E2E1A72BA34EEB452F37458B209ED63A294D999B4C86675982
            """);
        Check("abc", "TTH " + Convert.ToHexString(DigestText.Base32("ASD4UJSEH5M47PDYB46KBTSQTSGDKLBHYXOMUIA")));
        Assert.Equal(Checksums.Algorithms.Order(), tested.Order());
        Check("abc", "BLAKE2B/256 BDDD813C634239723171EF3FEE98579B94964E3BB1CB3E427262C8C068D52319");
        Check("abc", "BLAKE2S/128 AA4938119B1DC7B87CBAD0FFD200D0AE");
        Check(new string('a', 1000000), "TTH " + Convert.ToHexString(DigestText.Base32("KEPTIGT4CQKF7S5EUVNJZSXXIPNMB3XSOAAQS4Y")));
    }

    [Theory]
    [InlineData(9727999, "AC44B93FC9AFF773AB0005C911F8396F")]
    [InlineData(9728000, "FC21D9AF828F92A8DF64BEAC3357425D")]
    [InlineData(9728001, "06329E9DBA1373512C06386FE29E3C65")]
    public void Ed2kPartBoundary(int length, string expected)
    {
        using var stream = new MemoryStream(new byte[length]);
        Assert.Equal(expected, Convert.ToHexString(Checksums.Compute(stream, ["ED2K"])["ED2K"]));
    }

    sealed class Fragmented(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] b, int offset, int count) => base.Read(b, offset, Math.Min(count, 997));
    }

    [Fact]
    public void AllProvidersAcceptShortReadsAndCancellation()
    {
        var bytes = new byte[262145];
        new Random(47).NextBytes(bytes);
        using var source = new Fragmented(bytes);
        var hashes = Checksums.Compute(source, Checksums.Algorithms);
        Assert.Equal(bytes.Length, source.Position);
        foreach (var pair in Checksums.Compute(new MemoryStream(bytes), Checksums.Algorithms))
            Assert.Equal(pair.Value, hashes[pair.Key]);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Checksums.Compute(new MemoryStream(bytes), ["SHA256"], cancel.Token, read: _ => cancel.Cancel()));
        Assert.Throws<ArgumentException>(() => Checksums.Compute(source, ["SHA999"]));
    }
}
