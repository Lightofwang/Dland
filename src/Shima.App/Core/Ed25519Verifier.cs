using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace Shima.Core;

/// <summary>
/// Pure-BCL RFC 8032 §5.1.7 Ed25519 signature verifier using <see cref="BigInteger"/> and <see cref="SHA512"/>.
/// Enforces canonical scalar (<c>S &lt; L</c>) and canonical point (<c>y &lt; p</c>) checks with zero third-party dependencies.
/// </summary>
public static class Ed25519Verifier
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;

    private static readonly BigInteger L =
        (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);

    private static readonly BigInteger PMinus5Div8 = (P - 5) >> 3;
    private static readonly BigInteger SqrtMinus1 = BigInteger.ModPow(2, (P - 1) >> 2, P);

    // d = -121665 / 121666 mod p
    private static readonly BigInteger D = Mod(-121665 * BigInteger.ModPow(121666, P - 2, P));
    private static readonly BigInteger TwoD = Mod(2 * D);

    // RFC 8032 §5.1 base point B
    private static readonly BigInteger Bx =
        BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202", CultureInfo.InvariantCulture);

    private static readonly BigInteger By = Mod(4 * BigInteger.ModPow(5, P - 2, P));
    private static readonly ExtPoint BasePoint = new(Bx, By, BigInteger.One, Mod(Bx * By));

    private readonly record struct ExtPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T)
    {
        public static readonly ExtPoint Identity = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
    }

    /// <summary>
    /// Verifies an Ed25519 detached signature against <paramref name="publicKey32"/> and <paramref name="message"/>.
    /// </summary>
    public static bool Verify(
        ReadOnlySpan<byte> publicKey32,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature64)
    {
        if (publicKey32.Length != 32 || signature64.Length != 64)
            return false;

        var rEnc = signature64[..32];
        var sEnc = signature64[32..];

        // RFC 8032 §5.1.7: reject non-canonical scalars (S >= L) to prevent signature malleability.
        var s = new BigInteger(sEnc, isUnsigned: true, isBigEndian: false);
        if (s >= L)
            return false;

        if (!TryDecodePoint(publicKey32, out var pointA))
            return false;

        if (!TryDecodePoint(rEnc, out var pointR))
            return false;

        // k = SHA-512(R || A || message) mod L
        Span<byte> digest = stackalloc byte[64];
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
        {
            hasher.AppendData(rEnc);
            hasher.AppendData(publicKey32);
            hasher.AppendData(message);
            hasher.GetHashAndReset(digest);
        }

        var k = new BigInteger(digest, isUnsigned: true, isBigEndian: false) % L;

        // Verify [S]B == R + [k]A in extended twisted Edwards coordinates.
        var lhs = ScalarMul(BasePoint, s);
        var rhs = Add(pointR, ScalarMul(pointA, k));
        return PointsEqual(lhs, rhs);
    }

    private static bool TryDecodePoint(ReadOnlySpan<byte> encoded32, out ExtPoint point)
    {
        point = default;
        if (encoded32.Length != 32)
            return false;

        Span<byte> yBytes = stackalloc byte[32];
        encoded32.CopyTo(yBytes);
        var signBit = (yBytes[31] & 0x80) != 0 ? 1 : 0;
        yBytes[31] &= 0x7F;

        var y = new BigInteger(yBytes, isUnsigned: true, isBigEndian: false);
        if (y >= P)
            return false;

        // x^2 = (y^2 - 1) / (d*y^2 + 1) mod p = u / v mod p
        var y2 = Mod(y * y);
        var u = Mod(y2 - BigInteger.One);
        var v = Mod((D * y2) + BigInteger.One);
        if (v.IsZero)
            return false;

        var v2 = Mod(v * v);
        var v3 = Mod(v2 * v);
        var v7 = Mod(Mod(v3 * v3) * v);
        var uv3 = Mod(u * v3);
        var uv7 = Mod(u * v7);

        var x = Mod(uv3 * BigInteger.ModPow(uv7, PMinus5Div8, P));
        var vx2 = Mod(v * Mod(x * x));
        if (vx2 != u)
        {
            if (vx2 == Mod(-u))
            {
                x = Mod(x * SqrtMinus1);
            }
            else
            {
                return false;
            }
        }

        if (x.IsZero && signBit == 1)
            return false;

        if ((x.IsEven ? 0 : 1) != signBit)
            x = P - x;

        point = new ExtPoint(x, y, BigInteger.One, Mod(x * y));
        return true;
    }

    private static ExtPoint Add(in ExtPoint p1, in ExtPoint p2)
    {
        var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
        var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
        var c = Mod(Mod(p1.T * TwoD) * p2.T);
        var d = Mod((p1.Z << 1) * p2.Z);
        var e = Mod(b - a);
        var f = Mod(d - c);
        var g = Mod(d + c);
        var h = Mod(b + a);

        return new ExtPoint(
            X: Mod(e * f),
            Y: Mod(g * h),
            Z: Mod(f * g),
            T: Mod(e * h));
    }

    private static ExtPoint Double(in ExtPoint p1)
    {
        var a = Mod(p1.X * p1.X);
        var b = Mod(p1.Y * p1.Y);
        var c = Mod((p1.Z * p1.Z) << 1);
        var h = Mod(a + b);
        var xy = Mod(p1.X + p1.Y);
        var e = Mod(h - (xy * xy));
        var g = Mod(a - b);
        var f = Mod(c + g);

        return new ExtPoint(
            X: Mod(e * f),
            Y: Mod(g * h),
            Z: Mod(f * g),
            T: Mod(e * h));
    }

    private static ExtPoint ScalarMul(ExtPoint point, BigInteger scalar)
    {
        var result = ExtPoint.Identity;
        var addend = point;
        var k = scalar;

        while (k > 0)
        {
            if (!k.IsEven)
                result = Add(result, addend);

            k >>= 1;
            if (k > 0)
                addend = Double(addend);
        }

        return result;
    }

    private static bool PointsEqual(in ExtPoint a, in ExtPoint b)
    {
        if (a.Z.IsZero || b.Z.IsZero)
            return false;

        var xz1 = Mod(a.X * b.Z);
        var xz2 = Mod(b.X * a.Z);
        if (xz1 != xz2)
            return false;

        var yz1 = Mod(a.Y * b.Z);
        var yz2 = Mod(b.Y * a.Z);
        return yz1 == yz2;
    }

    private static BigInteger Mod(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }
}
