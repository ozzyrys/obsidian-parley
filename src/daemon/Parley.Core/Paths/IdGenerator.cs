using System.Security.Cryptography;

namespace Parley.Core.Paths;

public static class IdGenerator
{
    private static readonly char[] CrockfordAlphabet = "0123456789abcdefghjkmnpqrstvwxyz".ToCharArray();
    private static readonly Lock StateLock = new();
    private static long lastTimestampMs = -1;
    private static ulong randHi;
    private static ushort randLo;

    public static string NewThreadId() => string.Concat("thr_", NewUlid());
    public static string NewMessageId() => string.Concat("msg_", NewUlid());
    public static string NewSuggestionId() => string.Concat("sug_", NewUlid());
    public static string NewBatchId() => string.Concat("bat_", NewUlid());
    public static string NewPtySessionId() => string.Concat("pty_", NewUlid());

    public static string NewUlid() => NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static string NewUlid(long unixTimeMilliseconds)
    {
        ulong randHi;
        ushort randLo;

        lock (StateLock)
        {
            if (unixTimeMilliseconds == lastTimestampMs)
            {
                unchecked
                {
                    IdGenerator.randLo++;

                    if (IdGenerator.randLo == 0)
                    {
                        IdGenerator.randHi++;
                    }
                }
            }
            else
            {
                lastTimestampMs = unixTimeMilliseconds;
                Span<byte> randomBytes = stackalloc byte[10];
                RandomNumberGenerator.Fill(randomBytes);
                IdGenerator.randHi = ((ulong)randomBytes[0] << 56) | ((ulong)randomBytes[1] << 48) | ((ulong)randomBytes[2] << 40) | ((ulong)randomBytes[3] << 32) | ((ulong)randomBytes[4] << 24) | ((ulong)randomBytes[5] << 16) | ((ulong)randomBytes[6] << 8) | randomBytes[7];
                IdGenerator.randLo = (ushort)((randomBytes[8] << 8) | randomBytes[9]);
            }

            randHi = IdGenerator.randHi;
            randLo = IdGenerator.randLo;
        }

        Span<byte> src = stackalloc byte[16];
        var ts = (ulong)unixTimeMilliseconds;
        src[0] = (byte)(ts >> 40);
        src[1] = (byte)(ts >> 32);
        src[2] = (byte)(ts >> 24);
        src[3] = (byte)(ts >> 16);
        src[4] = (byte)(ts >> 8);
        src[5] = (byte)ts;

        src[6] = (byte)(randHi >> 56);
        src[7] = (byte)(randHi >> 48);
        src[8] = (byte)(randHi >> 40);
        src[9] = (byte)(randHi >> 32);
        src[10] = (byte)(randHi >> 24);
        src[11] = (byte)(randHi >> 16);
        src[12] = (byte)(randHi >> 8);
        src[13] = (byte)randHi;
        src[14] = (byte)(randLo >> 8);
        src[15] = (byte)randLo;

        Span<char> chars = stackalloc char[26];
        chars[0] = CrockfordAlphabet[(src[0] & 0b1110_0000) >> 5];
        chars[1] = CrockfordAlphabet[src[0] & 0b0001_1111];
        chars[2] = CrockfordAlphabet[(src[1] & 0b1111_1000) >> 3];
        chars[3] = CrockfordAlphabet[((src[1] & 0b0000_0111) << 2) | ((src[2] & 0b1100_0000) >> 6)];
        chars[4] = CrockfordAlphabet[(src[2] & 0b0011_1110) >> 1];
        chars[5] = CrockfordAlphabet[((src[2] & 0b0000_0001) << 4) | ((src[3] & 0b1111_0000) >> 4)];
        chars[6] = CrockfordAlphabet[((src[3] & 0b0000_1111) << 1) | ((src[4] & 0b1000_0000) >> 7)];
        chars[7] = CrockfordAlphabet[(src[4] & 0b0111_1100) >> 2];
        chars[8] = CrockfordAlphabet[((src[4] & 0b0000_0011) << 3) | ((src[5] & 0b1110_0000) >> 5)];
        chars[9] = CrockfordAlphabet[src[5] & 0b0001_1111];

        chars[10] = CrockfordAlphabet[(src[6] & 0b1111_1000) >> 3];
        chars[11] = CrockfordAlphabet[((src[6] & 0b0000_0111) << 2) | ((src[7] & 0b1100_0000) >> 6)];
        chars[12] = CrockfordAlphabet[(src[7] & 0b0011_1110) >> 1];
        chars[13] = CrockfordAlphabet[((src[7] & 0b0000_0001) << 4) | ((src[8] & 0b1111_0000) >> 4)];
        chars[14] = CrockfordAlphabet[((src[8] & 0b0000_1111) << 1) | ((src[9] & 0b1000_0000) >> 7)];
        chars[15] = CrockfordAlphabet[(src[9] & 0b0111_1100) >> 2];
        chars[16] = CrockfordAlphabet[((src[9] & 0b0000_0011) << 3) | ((src[10] & 0b1110_0000) >> 5)];
        chars[17] = CrockfordAlphabet[src[10] & 0b0001_1111];

        chars[18] = CrockfordAlphabet[(src[11] & 0b1111_1000) >> 3];
        chars[19] = CrockfordAlphabet[((src[11] & 0b0000_0111) << 2) | ((src[12] & 0b1100_0000) >> 6)];
        chars[20] = CrockfordAlphabet[(src[12] & 0b0011_1110) >> 1];
        chars[21] = CrockfordAlphabet[((src[12] & 0b0000_0001) << 4) | ((src[13] & 0b1111_0000) >> 4)];
        chars[22] = CrockfordAlphabet[((src[13] & 0b0000_1111) << 1) | ((src[14] & 0b1000_0000) >> 7)];
        chars[23] = CrockfordAlphabet[(src[14] & 0b0111_1100) >> 2];
        chars[24] = CrockfordAlphabet[((src[14] & 0b0000_0011) << 3) | ((src[15] & 0b1110_0000) >> 5)];
        chars[25] = CrockfordAlphabet[src[15] & 0b0001_1111];

        return new(chars);
    }
}