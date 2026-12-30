using System.Text;
using TraeTool.Services.Gateway;
using Xunit;

namespace TraeTool.Tests;

/// <summary>cloud_agent AES-256-GCM 加密与准入头派生。</summary>
public class TraeAgentCryptoTests
{
    private static byte[] Key() => Convert.FromHexString(TraeAgentCrypto.ReferenceBaseKeyHex);

    [Fact]
    public void Roundtrip_with_fixed_vector()
    {
        var salt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var nonce = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        var plain = Encoding.UTF8.GetBytes("{\"hello\":\"世界\"}");

        var enc = TraeAgentCrypto.Encrypt(Key(), plain, salt, nonce, 1_700_000_000_123);
        var back = TraeAgentCrypto.Decrypt(Key(), salt, enc.BodyB64, enc.RequestedAt);

        Assert.NotNull(back);
        Assert.Equal(plain, back);
        Assert.Equal("0102030405060708", enc.Pin);
        Assert.Equal("1700000000", enc.RequestedAt);
        Assert.Equal("1700000000123", enc.RequestedAtMs);
    }

    [Fact]
    public void Wrong_key_fails_to_decrypt()
    {
        var salt = new byte[8];
        var nonce = new byte[12];
        var enc = TraeAgentCrypto.Encrypt(Key(), Encoding.UTF8.GetBytes("secret"), salt, nonce, 1_700_000_000_000);

        var wrong = new byte[32];
        Array.Fill(wrong, (byte)0xAB);
        Assert.Null(TraeAgentCrypto.Decrypt(wrong, salt, enc.BodyB64, enc.RequestedAt));
    }

    [Fact]
    public void Body_layout_is_nonce_ciphertext_tag()
    {
        var plain = Encoding.UTF8.GetBytes("abc");
        var nonce = new byte[12];

        var enc = TraeAgentCrypto.Encrypt(Key(), plain, new byte[8], nonce, 1_000);
        var packed = Convert.FromBase64String(enc.BodyB64);

        Assert.Equal(12 + plain.Length + 16, packed.Length);
        Assert.Equal(nonce, packed.AsSpan(0, 12).ToArray());
    }

    [Fact]
    public void Parse_key_hex_accepts_prefix_and_rejects_bad()
    {
        Assert.True(TraeAgentCrypto.TryParseKeyHex(TraeAgentCrypto.ReferenceBaseKeyHex, out var k));
        Assert.Equal(32, k.Length);
        Assert.True(TraeAgentCrypto.TryParseKeyHex("  0x" + TraeAgentCrypto.ReferenceBaseKeyHex + " ", out _));
        Assert.False(TraeAgentCrypto.TryParseKeyHex(TraeAgentCrypto.ReferenceBaseKeyHex[..62], out _));
        Assert.False(TraeAgentCrypto.TryParseKeyHex(TraeAgentCrypto.ReferenceBaseKeyHex[..62] + "zz", out _));
        Assert.False(TraeAgentCrypto.TryParseKeyHex(null, out _));
    }

    [Fact]
    public void Helios_and_medusa_shapes()
    {
        Assert.Equal("1:00-abc-def-01", TraeAgentCrypto.HeliosHeaderValue("00-abc-def-01"));
        Assert.Equal("mreq_123", TraeAgentCrypto.MedusaHeaderValue("req_123"));
    }

    [Theory]
    [InlineData("403 Forbidden {\"code\":4011}", true)]
    [InlineData("access_rejected [U002]", true)]
    [InlineData("code 40011 rejected", false)]
    [InlineData("code 40110 rejected", false)]
    [InlineData("plain 403", false)]
    public void Admission_detection_boundaries(string body, bool expected)
        => Assert.Equal(expected, TraeAgentCrypto.IsAdmissionRejected(body));

    [Fact]
    public void Encryption_layer_failure_detection()
    {
        Assert.True(TraeAgentCrypto.IsEncryptionLayerFailure("crypto decrypt failed"));
        Assert.True(TraeAgentCrypto.IsEncryptionLayerFailure("base64 decode failed"));
        Assert.False(TraeAgentCrypto.IsEncryptionLayerFailure("8000001 no user input prompt template"));
        Assert.False(TraeAgentCrypto.IsEncryptionLayerFailure(null));
    }
}
