using System.Security.Cryptography;

namespace PspRemote.Premo;

/// <summary>Key derivation, PREMO-Auth validation and payload encryption (docs/03 section 3).</summary>
public static class PremoCrypto
{
    public const int BlockSize = 16;

    public static byte[] DeriveKey(ReadOnlySpan<byte> pkey) => Xor(pkey, PremoKeys.Skey0);

    public static byte[] NewIv() => RandomNumberGenerator.GetBytes(BlockSize);

    public static byte[] NonceFromIv(ReadOnlySpan<byte> iv) => Xor(iv, PremoKeys.Skey2);

    public static byte[] IvFromNonce(ReadOnlySpan<byte> nonce) => Xor(nonce, PremoKeys.Skey2);

    public static Aes CreateAes(byte[] key)
    {
        var aes = Aes.Create();
        aes.Key = key;
        return aes;
    }

    /// <summary>PREMO-Auth = Base64(AES-128-CBC(key, iv, mac(6) || 00 x10)).</summary>
    public static string BuildAuth(ReadOnlySpan<byte> pspMac, byte[] key, byte[] iv)
    {
        if (pspMac.Length != 6) throw new ArgumentException("MAC must be 6 bytes", nameof(pspMac));
        Span<byte> block = stackalloc byte[BlockSize];
        block.Clear();
        pspMac.CopyTo(block);
        using var aes = CreateAes(key);
        aes.EncryptCbc(block, iv, block, PaddingMode.None);
        return Convert.ToBase64String(block);
    }

    public static bool TryValidateAuth(string? authB64, byte[] key, byte[] iv, out byte[] pspMac)
    {
        pspMac = [];
        if (string.IsNullOrEmpty(authB64)) return false;
        Span<byte> block = stackalloc byte[BlockSize];
        // 16 bytes are exactly 24 Base64 characters; anything else cannot be a valid Auth.
        if (authB64.Length != 24 || !Convert.TryFromBase64String(authB64, block, out int n) || n != BlockSize) return false;
        using var aes = CreateAes(key);
        aes.DecryptCbc(block, iv, block, PaddingMode.None);
        if (block[6..].IndexOfAnyExcept((byte)0) >= 0) return false;
        pspMac = block[..6].ToArray();
        return true;
    }

    /// <summary>Encrypts the first <c>len &amp; ~15</c> bytes; every packet restarts from the same IV.</summary>
    public static void EncryptPayloadInPlace(Span<byte> payload, Aes aes, ReadOnlySpan<byte> iv)
    {
        int n = payload.Length & ~(BlockSize - 1);
        if (n == 0) return;
        Span<byte> head = payload[..n];
        aes.EncryptCbc(head, iv, head, PaddingMode.None);
    }

    public static void EncryptPayloadInPlace(Span<byte> payload, byte[] key, byte[] iv)
    {
        using var aes = CreateAes(key);
        EncryptPayloadInPlace(payload, aes, iv);
    }

    public static void DecryptPayloadInPlace(Span<byte> payload, Aes aes, ReadOnlySpan<byte> iv)
    {
        int n = payload.Length & ~(BlockSize - 1);
        if (n == 0) return;
        Span<byte> head = payload[..n];
        aes.DecryptCbc(head, iv, head, PaddingMode.None);
    }

    private static byte[] Xor(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != BlockSize) throw new ArgumentException("expected 16 bytes");
        var r = new byte[BlockSize];
        for (int i = 0; i < BlockSize; i++) r[i] = (byte)(a[i] ^ b[i]);
        return r;
    }
}
