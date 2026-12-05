using System;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace TokenGauge.Apple;

/// <summary>
/// SRP-6a client as Apple's web sign-in uses it: RFC 5054 2048-bit group, SHA-256, no username in x,
/// and the password stretched with PBKDF2 first. Mirrors pysrp (rfc5054_enable + no_username_in_x),
/// which is what the pyicloud library uses against the same endpoints.
/// </summary>
public sealed class SrpClient
{
    static readonly BigInteger N = FromBytes(Convert.FromHexString(
        "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050A37329CBB4A099ED8193E0757767A13D" +
        "D52312AB4B03310DCD7F48A9DA04FD50E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8" +
        "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A436C6481" +
        "F1D2B9078717461A5B9D32E688F87748544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6" +
        "AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB694B5C803D89F7AE435DE236D525F5475" +
        "9B65E372FCD68EF20FA7111F9E4AFF73"));
    static readonly BigInteger G = 2;
    static readonly int Width = ToBytes(N).Length; // 256

    readonly BigInteger _a;
    public BigInteger A { get; }

    /// <param name="aBytes">Fixed secret, for tests only. Normally 256 random bytes.</param>
    public SrpClient(byte[]? aBytes = null)
    {
        aBytes = (byte[])(aBytes ?? RandomNumberGenerator.GetBytes(256)).Clone();
        aBytes[0] |= 0x80;
        _a = FromBytes(aBytes);
        A = BigInteger.ModPow(G, _a, N);
    }

    public byte[] ABytes => ToBytes(A);

    /// <summary>Apple's password stretching: PBKDF2-HMAC-SHA256 over SHA-256(password) (hex text for "s2k_fo").</summary>
    public static byte[] DerivePassword(string password, byte[] salt, int iterations, string protocol)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        var input = protocol == "s2k_fo" ? Encoding.ASCII.GetBytes(Convert.ToHexString(digest).ToLowerInvariant()) : digest;
        return Rfc2898DeriveBytes.Pbkdf2(input, salt, iterations, HashAlgorithmName.SHA256, 32);
    }

    /// <summary>Returns the client proof M1 and the expected server proof M2 (pysrp's H_AMK).</summary>
    public (byte[] M1, byte[] M2) ProcessChallenge(string username, byte[] passwordKey, byte[] salt, byte[] bBytes)
    {
        var B = FromBytes(bBytes);
        if (B % N == 0) throw new CryptographicException("SRP: B inválido");

        var u = FromBytes(Hash(Pad(A), Pad(B)));
        if (u == 0) throw new CryptographicException("SRP: u inválido");

        var k = FromBytes(Hash(ToBytes(N), Pad(G)));
        var x = FromBytes(Hash(salt, Hash(Encoding.ASCII.GetBytes(":"), passwordKey)));
        var v = BigInteger.ModPow(G, x, N);

        var baseValue = ((B - k * v) % N + N) % N; // C# ModPow keeps the sign of a negative base
        var S = BigInteger.ModPow(baseValue, _a + u * x, N);
        var K = SHA256.HashData(ToBytes(S));

        var hN = SHA256.HashData(ToBytes(N));
        var hg = SHA256.HashData(Pad(G));
        var hNxorg = hN.Zip(hg, (p, q) => (byte)(p ^ q)).ToArray();

        var m1 = Hash(hNxorg, SHA256.HashData(Encoding.UTF8.GetBytes(username)), salt, ToBytes(A), ToBytes(B), K);
        var m2 = Hash(ToBytes(A), m1, K);
        return (m1, m2);
    }

    static byte[] Hash(params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in parts) h.AppendData(p);
        return h.GetHashAndReset();
    }

    /// <summary>Left-pads to the byte width of N (RFC 5054).</summary>
    static byte[] Pad(BigInteger n)
    {
        var b = ToBytes(n);
        if (b.Length >= Width) return b;
        var padded = new byte[Width];
        b.CopyTo(padded, Width - b.Length);
        return padded;
    }

    public static byte[] ToBytes(BigInteger n) =>
        n.IsZero ? Array.Empty<byte>() : n.ToByteArray(isUnsigned: true, isBigEndian: true);

    public static BigInteger FromBytes(byte[] b) => new(b, isUnsigned: true, isBigEndian: true);
}
