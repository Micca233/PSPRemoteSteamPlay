using System.Security.Cryptography;
using PspRemote.Premo;

namespace PspRemote.Tests;

public class CryptoTests
{
    // NIST SP 800-38A, F.2.1 CBC-AES128.Encrypt
    private static readonly byte[] NistKey = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
    private static readonly byte[] NistIv = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
    private const string NistPlain =
        "6bc1bee22e409f96e93d7e117393172a" + "ae2d8a571e03ac9c9eb76fac45af8e51" +
        "30c81c46a35ce411e5fbc1191a0a52ef" + "f69f2445df4f9b17ad2b417be66c3710";
    private const string NistCipher =
        "7649abac8119b246cee98e9b12e9197d" + "5086cb9b507219ee95db113a917678b2" +
        "73bed6b8e3c1743b7116e69e22229516" + "3ff1caa1681fac09120eca307586e1a7";

    [Fact]
    public void EncryptPayload_MatchesNistVector()
    {
        byte[] data = Convert.FromHexString(NistPlain);
        PremoCrypto.EncryptPayloadInPlace(data, NistKey, NistIv);
        Assert.Equal(NistCipher, Convert.ToHexString(data).ToLowerInvariant());
    }

    [Fact]
    public void EncryptPayload_LeavesPartialTailBlockInClear()
    {
        byte[] data = [.. Convert.FromHexString(NistPlain), 0xA1, 0xA2, 0xA3, 0xA4, 0xA5];
        PremoCrypto.EncryptPayloadInPlace(data, NistKey, NistIv);
        Assert.Equal(NistCipher, Convert.ToHexString(data, 0, 64).ToLowerInvariant());
        Assert.Equal([0xA1, 0xA2, 0xA3, 0xA4, 0xA5], data[64..]);
    }

    [Fact]
    public void EncryptPayload_ShorterThanOneBlock_IsUnchanged()
    {
        byte[] data = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        PremoCrypto.EncryptPayloadInPlace(data, NistKey, NistIv);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15], data);
    }

    [Fact]
    public void DecryptPayload_ReversesEncrypt()
    {
        byte[] data = [.. Convert.FromHexString(NistPlain), 0xEE];
        using Aes aes = PremoCrypto.CreateAes(NistKey);
        PremoCrypto.EncryptPayloadInPlace(data, aes, NistIv);
        PremoCrypto.DecryptPayloadInPlace(data, aes, NistIv);
        Assert.Equal(NistPlain + "ee", Convert.ToHexString(data).ToLowerInvariant());
    }

    [Fact]
    public void DeriveKey_IsPkeyXorSkey0()
    {
        byte[] key = PremoCrypto.DeriveKey(new byte[16]);
        Assert.Equal("D1B212EB73866C7B12A75E0C04C6B891", Convert.ToHexString(key));
        byte[] pkey = Convert.FromHexString("D1B212EB73866C7B12A75E0C04C6B891");
        Assert.Equal(new byte[16], PremoCrypto.DeriveKey(pkey));
    }

    [Fact]
    public void Nonce_IsIvXorSkey2_AndRoundTrips()
    {
        Assert.Equal("652D8C90DE8717CF4FB3D8D301796B59", Convert.ToHexString(PremoCrypto.NonceFromIv(new byte[16])));
        byte[] iv = PremoCrypto.NewIv();
        Assert.Equal(iv, PremoCrypto.IvFromNonce(PremoCrypto.NonceFromIv(iv)));
    }

    [Fact]
    public void ValidateAuth_AcceptsAuthBuiltWithSameKey_AndReturnsMac()
    {
        byte[] key = PremoCrypto.DeriveKey(RandomNumberGenerator.GetBytes(16));
        byte[] iv = PremoCrypto.NewIv();
        byte[] mac = [0x00, 0x1D, 0xD9, 0x12, 0x34, 0x56];
        string auth = PremoCrypto.BuildAuth(mac, key, iv);

        Assert.Equal(24, auth.Length);
        Assert.True(PremoCrypto.TryValidateAuth(auth, key, iv, out byte[] got));
        Assert.Equal(mac, got);
    }

    [Fact]
    public void ValidateAuth_RejectsAuthBuiltWithAnotherPkey()
    {
        byte[] iv = Convert.FromHexString("00112233445566778899aabbccddeeff");
        byte[] goodKey = PremoCrypto.DeriveKey(Convert.FromHexString("000102030405060708090a0b0c0d0e0f"));
        byte[] otherKey = PremoCrypto.DeriveKey(Convert.FromHexString("ff0102030405060708090a0b0c0d0e0f"));
        string auth = PremoCrypto.BuildAuth([1, 2, 3, 4, 5, 6], otherKey, iv);
        Assert.False(PremoCrypto.TryValidateAuth(auth, goodKey, iv, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAAA")]                                  // 3 bytes
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")] // 32 bytes
    [InlineData("!!!!!!!!!!!!!!!!!!!!!!!!")]              // not Base64
    public void ValidateAuth_RejectsWrongLengthOrEncoding(string? auth)
    {
        Assert.False(PremoCrypto.TryValidateAuth(auth, NistKey, NistIv, out _));
    }

    [Fact]
    public void ValidateAuth_RejectsNonZeroTail()
    {
        var block = new byte[16];
        block[15] = 1; // bytes 6..15 must all be zero
        using Aes aes = PremoCrypto.CreateAes(NistKey);
        string auth = Convert.ToBase64String(aes.EncryptCbc(block, NistIv, PaddingMode.None));
        Assert.False(PremoCrypto.TryValidateAuth(auth, NistKey, NistIv, out _));
    }
}
