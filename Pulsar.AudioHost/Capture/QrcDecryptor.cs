using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Pulsar.AudioHost.Capture;

/// <summary>
/// Decrypts QQ Music QRC lyric payloads (custom 3DES + zlib).
/// Custom 3DES routine adapted from WXRIW/QQMusicDecoder (MIT License).
/// </summary>
internal static partial class QrcDecryptor
{
    private const uint EncryptMode = 1;
    private const uint DecryptMode = 0;
    private static readonly byte[] QqKey = Encoding.ASCII.GetBytes("!@#)(*$%123ZXC!@!@#)(NHL");

    public static string? DecryptHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var trimmed = hex.Trim();
        if (trimmed.Length < 16 || trimmed.Length % 2 != 0) return null;

        try
        {
            var encrypted = Convert.FromHexString(trimmed);
            var decrypted = new byte[encrypted.Length];

            var schedule = new byte[3][][];
            for (int i = 0; i < 3; i++)
            {
                schedule[i] = new byte[16][];
                for (int j = 0; j < 16; j++)
                    schedule[i][j] = new byte[6];
            }

            TripleDesKeySetup(QqKey, schedule, DecryptMode);
            var blockOut = new byte[8];
            for (int i = 0; i + 8 <= encrypted.Length; i += 8)
            {
                TripleDesCrypt(encrypted[i..], blockOut, schedule);
                Buffer.BlockCopy(blockOut, 0, decrypted, i, 8);
            }

            using var compressed = new MemoryStream(decrypted);
            using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);

            return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF');
        }
        catch
        {
            return null;
        }
    }

    public static string ExtractLyricContent(string decryptedText)
    {
        if (string.IsNullOrWhiteSpace(decryptedText)) return string.Empty;
        if (!decryptedText.Contains("LyricContent=", StringComparison.Ordinal))
            return decryptedText;

        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(decryptedText);
            var node = doc.SelectSingleNode("//*[@LyricContent]");
            var attr = node?.Attributes?["LyricContent"]?.Value;
            if (!string.IsNullOrWhiteSpace(attr))
                return WebUtility.HtmlDecode(attr);
        }
        catch
        {
            // Fall back to regex when QQ XML contains unescaped characters inside LyricContent.
        }

        var m = LyricContentAttrRegex().Match(decryptedText);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : decryptedText;
    }

    [GeneratedRegex(@"LyricContent=""([\s\S]*?)""\s*/?>")]
    private static partial Regex LyricContentAttrRegex();

    private static uint BitNum(byte[] a, int b, int c) =>
        (uint)((a[(b / 32 * 4) + 3 - (b % 32 / 8)] >> (7 - (b % 8))) & 0x01) << c;

    private static byte BitNumIntR(uint a, int b, int c) =>
        (byte)(((a >> (31 - b)) & 0x00000001) << c);

    private static uint BitNumIntL(uint a, int b, int c) =>
        ((a << b) & 0x80000000) >> c;

    private static uint SboxBit(byte a) =>
        (uint)((a & 0x20) | ((a & 0x1f) >> 1) | ((a & 0x01) << 4));

    private static readonly byte[] Sbox1 = [
        14,  4, 13,  1,  2, 15, 11,  8,  3, 10,  6, 12,  5,  9,  0,  7,
         0, 15,  7,  4, 14,  2, 13,  1, 10,  6, 12, 11,  9,  5,  3,  8,
         4,  1, 14,  8, 13,  6,  2, 11, 15, 12,  9,  7,  3, 10,  5,  0,
        15, 12,  8,  2,  4,  9,  1,  7,  5, 11,  3, 14, 10,  0,  6, 13,
    ];

    private static readonly byte[] Sbox2 = [
        15,  1,  8, 14,  6, 11,  3,  4,  9,  7,  2, 13, 12,  0,  5, 10,
         3, 13,  4,  7, 15,  2,  8, 15, 12,  0,  1, 10,  6,  9, 11,  5,
         0, 14,  7, 11, 10,  4, 13,  1,  5,  8, 12,  6,  9,  3,  2, 15,
        13,  8, 10,  1,  3, 15,  4,  2, 11,  6,  7, 12,  0,  5, 14,  9,
    ];

    private static readonly byte[] Sbox3 = [
        10,  0,  9, 14,  6,  3, 15,  5,  1, 13, 12,  7, 11,  4,  2,  8,
        13,  7,  0,  9,  3,  4,  6, 10,  2,  8,  5, 14, 12, 11, 15,  1,
        13,  6,  4,  9,  8, 15,  3,  0, 11,  1,  2, 12,  5, 10, 14,  7,
         1, 10, 13,  0,  6,  9,  8,  7,  4, 15, 14,  3, 11,  5,  2, 12,
    ];

    private static readonly byte[] Sbox4 = [
         7, 13, 14,  3,  0,  6,  9, 10,  1,  2,  8,  5, 11, 12,  4, 15,
        13,  8, 11,  5,  6, 15,  0,  3,  4,  7,  2, 12,  1, 10, 14,  9,
        10,  6,  9,  0, 12, 11,  7, 13, 15,  1,  3, 14,  5,  2,  8,  4,
         3, 15,  0,  6, 10, 10, 13,  8,  9,  4,  5, 11, 12,  7,  2, 14,
    ];

    private static readonly byte[] Sbox5 = [
         2, 12,  4,  1,  7, 10, 11,  6,  8,  5,  3, 15, 13,  0, 14,  9,
        14, 11,  2, 12,  4,  7, 13,  1,  5,  0, 15, 10,  3,  9,  8,  6,
         4,  2,  1, 11, 10, 13,  7,  8, 15,  9, 12,  5,  6,  3,  0, 14,
        11,  8, 12,  7,  1, 14,  2, 13,  6, 15,  0,  9, 10,  4,  5,  3,
    ];

    private static readonly byte[] Sbox6 = [
        12,  1, 10, 15,  9,  2,  6,  8,  0, 13,  3,  4, 14,  7,  5, 11,
        10, 15,  4,  2,  7, 12,  9,  5,  6,  1, 13, 14,  0, 11,  3,  8,
         9, 14, 15,  5,  2,  8, 12,  3,  7,  0,  4, 10,  1, 13, 11,  6,
         4,  3,  2, 12,  9,  5, 15, 10, 11, 14,  1,  7,  6,  0,  8, 13,
    ];

    private static readonly byte[] Sbox7 = [
         4, 11,  2, 14, 15,  0,  8, 13,  3, 12,  9,  7,  5, 10,  6,  1,
        13,  0, 11,  7,  4,  9,  1, 10, 14,  3,  5, 12,  2, 15,  8,  6,
         1,  4, 11, 13, 12,  3,  7, 14, 10, 15,  6,  8,  0,  5,  9,  2,
         6, 11, 13,  8,  1,  4, 10,  7,  9,  5,  0, 15, 14,  2,  3, 12,
    ];

    private static readonly byte[] Sbox8 = [
        13,  2,  8,  4,  6, 15, 11,  1, 10,  9,  3, 14,  5,  0, 12,  7,
         1, 15, 13,  8, 10,  3,  7,  4, 12,  5,  6, 11,  0, 14,  9,  2,
         7, 11,  4,  1,  9, 12, 14,  2,  0,  6, 10, 13, 15,  3,  5,  8,
         2,  1, 14,  7,  4, 10,  8, 13, 15, 12,  9,  0,  3,  5,  6, 11,
    ];

    private static void KeySchedule(byte[] key, byte[][] schedule, uint mode)
    {
        uint i, j, toGen, c, d;
        uint[] keyRndShift = [1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1];
        uint[] keyPermC = [
            56, 48, 40, 32, 24, 16, 8, 0, 57, 49, 41, 33, 25, 17,
            9, 1, 58, 50, 42, 34, 26, 18, 10, 2, 59, 51, 43, 35,
        ];
        uint[] keyPermD = [
            62, 54, 46, 38, 30, 22, 14, 6, 61, 53, 45, 37, 29, 21,
            13, 5, 60, 52, 44, 36, 28, 20, 12, 4, 27, 19, 11, 3,
        ];
        uint[] keyCompression = [
            13, 16, 10, 23, 0, 4, 2, 27, 14, 5, 20, 9,
            22, 18, 11, 3, 25, 7, 15, 6, 26, 19, 12, 1,
            40, 51, 30, 36, 46, 54, 29, 39, 50, 44, 32, 47,
            43, 48, 38, 55, 33, 52, 45, 41, 49, 35, 28, 31,
        ];

        for (i = 0, j = 31, c = 0; i < 28; ++i, --j)
            c |= BitNum(key, (int)keyPermC[i], (int)j);

        for (i = 0, j = 31, d = 0; i < 28; ++i, --j)
            d |= BitNum(key, (int)keyPermD[i], (int)j);

        for (i = 0; i < 16; ++i)
        {
            c = ((c << (int)keyRndShift[i]) | (c >> (28 - (int)keyRndShift[i]))) & 0xfffffff0;
            d = ((d << (int)keyRndShift[i]) | (d >> (28 - (int)keyRndShift[i]))) & 0xfffffff0;

            toGen = mode == DecryptMode ? 15 - i : i;

            for (j = 0; j < 6; ++j)
                schedule[toGen][j] = 0;

            for (j = 0; j < 24; ++j)
                schedule[toGen][j / 8] |= BitNumIntR(c, (int)keyCompression[j], (int)(7 - (j % 8)));

            for (; j < 48; ++j)
                schedule[toGen][j / 8] |= BitNumIntR(d, (int)keyCompression[j] - 27, (int)(7 - (j % 8)));
        }
    }

    private static void Ip(uint[] state, byte[] input)
    {
        state[0] = BitNum(input, 57, 31) | BitNum(input, 49, 30) | BitNum(input, 41, 29) | BitNum(input, 33, 28) |
                   BitNum(input, 25, 27) | BitNum(input, 17, 26) | BitNum(input, 9, 25) | BitNum(input, 1, 24) |
                   BitNum(input, 59, 23) | BitNum(input, 51, 22) | BitNum(input, 43, 21) | BitNum(input, 35, 20) |
                   BitNum(input, 27, 19) | BitNum(input, 19, 18) | BitNum(input, 11, 17) | BitNum(input, 3, 16) |
                   BitNum(input, 61, 15) | BitNum(input, 53, 14) | BitNum(input, 45, 13) | BitNum(input, 37, 12) |
                   BitNum(input, 29, 11) | BitNum(input, 21, 10) | BitNum(input, 13, 9) | BitNum(input, 5, 8) |
                   BitNum(input, 63, 7) | BitNum(input, 55, 6) | BitNum(input, 47, 5) | BitNum(input, 39, 4) |
                   BitNum(input, 31, 3) | BitNum(input, 23, 2) | BitNum(input, 15, 1) | BitNum(input, 7, 0);

        state[1] = BitNum(input, 56, 31) | BitNum(input, 48, 30) | BitNum(input, 40, 29) | BitNum(input, 32, 28) |
                   BitNum(input, 24, 27) | BitNum(input, 16, 26) | BitNum(input, 8, 25) | BitNum(input, 0, 24) |
                   BitNum(input, 58, 23) | BitNum(input, 50, 22) | BitNum(input, 42, 21) | BitNum(input, 34, 20) |
                   BitNum(input, 26, 19) | BitNum(input, 18, 18) | BitNum(input, 10, 17) | BitNum(input, 2, 16) |
                   BitNum(input, 60, 15) | BitNum(input, 52, 14) | BitNum(input, 44, 13) | BitNum(input, 36, 12) |
                   BitNum(input, 28, 11) | BitNum(input, 20, 10) | BitNum(input, 12, 9) | BitNum(input, 4, 8) |
                   BitNum(input, 62, 7) | BitNum(input, 54, 6) | BitNum(input, 46, 5) | BitNum(input, 38, 4) |
                   BitNum(input, 30, 3) | BitNum(input, 22, 2) | BitNum(input, 14, 1) | BitNum(input, 6, 0);
    }

    private static void InvIp(uint[] state, byte[] input)
    {
        input[3] = (byte)(BitNumIntR(state[1], 7, 7) | BitNumIntR(state[0], 7, 6) | BitNumIntR(state[1], 15, 5) |
                          BitNumIntR(state[0], 15, 4) | BitNumIntR(state[1], 23, 3) | BitNumIntR(state[0], 23, 2) |
                          BitNumIntR(state[1], 31, 1) | BitNumIntR(state[0], 31, 0));

        input[2] = (byte)(BitNumIntR(state[1], 6, 7) | BitNumIntR(state[0], 6, 6) | BitNumIntR(state[1], 14, 5) |
                          BitNumIntR(state[0], 14, 4) | BitNumIntR(state[1], 22, 3) | BitNumIntR(state[0], 22, 2) |
                          BitNumIntR(state[1], 30, 1) | BitNumIntR(state[0], 30, 0));

        input[1] = (byte)(BitNumIntR(state[1], 5, 7) | BitNumIntR(state[0], 5, 6) | BitNumIntR(state[1], 13, 5) |
                          BitNumIntR(state[0], 13, 4) | BitNumIntR(state[1], 21, 3) | BitNumIntR(state[0], 21, 2) |
                          BitNumIntR(state[1], 29, 1) | BitNumIntR(state[0], 29, 0));

        input[0] = (byte)(BitNumIntR(state[1], 4, 7) | BitNumIntR(state[0], 4, 6) | BitNumIntR(state[1], 12, 5) |
                          BitNumIntR(state[0], 12, 4) | BitNumIntR(state[1], 20, 3) | BitNumIntR(state[0], 20, 2) |
                          BitNumIntR(state[1], 28, 1) | BitNumIntR(state[0], 28, 0));

        input[7] = (byte)(BitNumIntR(state[1], 3, 7) | BitNumIntR(state[0], 3, 6) | BitNumIntR(state[1], 11, 5) |
                          BitNumIntR(state[0], 11, 4) | BitNumIntR(state[1], 19, 3) | BitNumIntR(state[0], 19, 2) |
                          BitNumIntR(state[1], 27, 1) | BitNumIntR(state[0], 27, 0));

        input[6] = (byte)(BitNumIntR(state[1], 2, 7) | BitNumIntR(state[0], 2, 6) | BitNumIntR(state[1], 10, 5) |
                          BitNumIntR(state[0], 10, 4) | BitNumIntR(state[1], 18, 3) | BitNumIntR(state[0], 18, 2) |
                          BitNumIntR(state[1], 26, 1) | BitNumIntR(state[0], 26, 0));

        input[5] = (byte)(BitNumIntR(state[1], 1, 7) | BitNumIntR(state[0], 1, 6) | BitNumIntR(state[1], 9, 5) |
                          BitNumIntR(state[0], 9, 4) | BitNumIntR(state[1], 17, 3) | BitNumIntR(state[0], 17, 2) |
                          BitNumIntR(state[1], 25, 1) | BitNumIntR(state[0], 25, 0));

        input[4] = (byte)(BitNumIntR(state[1], 0, 7) | BitNumIntR(state[0], 0, 6) | BitNumIntR(state[1], 8, 5) |
                          BitNumIntR(state[0], 8, 4) | BitNumIntR(state[1], 16, 3) | BitNumIntR(state[0], 16, 2) |
                          BitNumIntR(state[1], 24, 1) | BitNumIntR(state[0], 24, 0));
    }

    private static uint F(uint state, byte[] key)
    {
        byte[] lrgstate = new byte[6];

        uint t1 = BitNumIntL(state, 31, 0) | ((state & 0xf0000000) >> 1) | BitNumIntL(state, 4, 5) |
                  BitNumIntL(state, 3, 6) | ((state & 0x0f000000) >> 3) | BitNumIntL(state, 8, 11) |
                  BitNumIntL(state, 7, 12) | ((state & 0x00f00000) >> 5) | BitNumIntL(state, 12, 17) |
                  BitNumIntL(state, 11, 18) | ((state & 0x000f0000) >> 7) | BitNumIntL(state, 16, 23);

        uint t2 = BitNumIntL(state, 15, 0) | ((state & 0x0000f000) << 15) | BitNumIntL(state, 20, 5) |
                  BitNumIntL(state, 19, 6) | ((state & 0x00000f00) << 13) | BitNumIntL(state, 24, 11) |
                  BitNumIntL(state, 23, 12) | ((state & 0x000000f0) << 11) | BitNumIntL(state, 28, 17) |
                  BitNumIntL(state, 27, 18) | ((state & 0x0000000f) << 9) | BitNumIntL(state, 0, 23);

        lrgstate[0] = (byte)(((t1 >> 24) & 0x000000ff) ^ key[0]);
        lrgstate[1] = (byte)(((t1 >> 16) & 0x000000ff) ^ key[1]);
        lrgstate[2] = (byte)(((t1 >> 8) & 0x000000ff) ^ key[2]);
        lrgstate[3] = (byte)(((t2 >> 24) & 0x000000ff) ^ key[3]);
        lrgstate[4] = (byte)(((t2 >> 16) & 0x000000ff) ^ key[4]);
        lrgstate[5] = (byte)(((t2 >> 8) & 0x000000ff) ^ key[5]);

        state = (uint)((Sbox1[SboxBit((byte)(lrgstate[0] >> 2))] << 28) |
                       (Sbox2[SboxBit((byte)(((lrgstate[0] & 0x03) << 4) | (lrgstate[1] >> 4)))] << 24) |
                       (Sbox3[SboxBit((byte)(((lrgstate[1] & 0x0f) << 2) | (lrgstate[2] >> 6)))] << 20) |
                       (Sbox4[SboxBit((byte)(lrgstate[2] & 0x3f))] << 16) |
                       (Sbox5[SboxBit((byte)(lrgstate[3] >> 2))] << 12) |
                       (Sbox6[SboxBit((byte)(((lrgstate[3] & 0x03) << 4) | (lrgstate[4] >> 4)))] << 8) |
                       (Sbox7[SboxBit((byte)(((lrgstate[4] & 0x0f) << 2) | (lrgstate[5] >> 6)))] << 4) |
                       Sbox8[SboxBit((byte)(lrgstate[5] & 0x3f))]);

        state = BitNumIntL(state, 15, 0) | BitNumIntL(state, 6, 1) | BitNumIntL(state, 19, 2) |
                BitNumIntL(state, 20, 3) | BitNumIntL(state, 28, 4) | BitNumIntL(state, 11, 5) |
                BitNumIntL(state, 27, 6) | BitNumIntL(state, 16, 7) | BitNumIntL(state, 0, 8) |
                BitNumIntL(state, 14, 9) | BitNumIntL(state, 22, 10) | BitNumIntL(state, 25, 11) |
                BitNumIntL(state, 4, 12) | BitNumIntL(state, 17, 13) | BitNumIntL(state, 30, 14) |
                BitNumIntL(state, 9, 15) | BitNumIntL(state, 1, 16) | BitNumIntL(state, 7, 17) |
                BitNumIntL(state, 23, 18) | BitNumIntL(state, 13, 19) | BitNumIntL(state, 31, 20) |
                BitNumIntL(state, 26, 21) | BitNumIntL(state, 2, 22) | BitNumIntL(state, 8, 23) |
                BitNumIntL(state, 18, 24) | BitNumIntL(state, 12, 25) | BitNumIntL(state, 29, 26) |
                BitNumIntL(state, 5, 27) | BitNumIntL(state, 21, 28) | BitNumIntL(state, 10, 29) |
                BitNumIntL(state, 3, 30) | BitNumIntL(state, 24, 31);

        return state;
    }

    private static void Crypt(byte[] input, byte[] output, byte[][] key)
    {
        uint[] state = new uint[2];
        Ip(state, input);

        for (uint idx = 0; idx < 15; ++idx)
        {
            var t = state[1];
            state[1] = F(state[1], key[idx]) ^ state[0];
            state[0] = t;
        }

        state[0] = F(state[1], key[15]) ^ state[0];
        InvIp(state, output);
    }

    private static void TripleDesKeySetup(byte[] key, byte[][][] schedule, uint mode)
    {
        if (mode == EncryptMode)
        {
            KeySchedule(key[0..], schedule[0], mode);
            KeySchedule(key[8..], schedule[1], DecryptMode);
            KeySchedule(key[16..], schedule[2], mode);
        }
        else
        {
            KeySchedule(key[0..], schedule[2], mode);
            KeySchedule(key[8..], schedule[1], EncryptMode);
            KeySchedule(key[16..], schedule[0], mode);
        }
    }

    private static void TripleDesCrypt(byte[] input, byte[] output, byte[][][] key)
    {
        Crypt(input, output, key[0]);
        Crypt(output, output, key[1]);
        Crypt(output, output, key[2]);
    }
}
