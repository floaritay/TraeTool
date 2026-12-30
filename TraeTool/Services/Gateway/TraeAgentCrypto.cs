using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TraeTool.Services;

namespace TraeTool.Services.Gateway;

/// <summary>cloud_agent 请求加密信封：请求体与配套请求头值。</summary>
public sealed record EncryptedRequest(string BodyB64, string Pin, string RequestedAt, string RequestedAtMs);

/// <summary>
/// cloud_agent（create_agent_task）的 AES-256-GCM 请求体加密与准入头派生。
/// 算法：session_key = base_key[0..8] ⊕ salt ‖ base_key[8..32]；nonce 12 字节随机；
/// AAD = X-Requested-At（unix 秒 ASCII）；请求体 = base64(nonce ‖ ciphertext ‖ tag)。
/// </summary>
public static class TraeAgentCrypto
{
    public const string AgentTaskPath = "/api/agent/v3/create_agent_task";
    public const string LegacyChatPath = "/api/agent/v3/llm_utils_chat";
    public const string AgentVersion = "3.4.42";
    public const string AgentVersionCode = "20261217";
    public const string ProtocolVersion = "v3";
    public const string BaseKeyEnv = "TRAE_AGENT_BASE_KEY";
    public const string BaseKeySlotFile = "trae_agent_base_key.txt";

    /// <summary>参考用 BASE_KEY（64 hex）：仅作测试向量与参考，解析链不默认启用。</summary>
    public const string ReferenceBaseKeyHex =
        "6195f24ca4d430f8a4833de7db8dac37d148a084e7464a351ffa68585c16b955";

    /// <summary>随机 salt/nonce/当前时间加密。</summary>
    public static EncryptedRequest Encrypt(byte[] key, byte[] plaintext)
        => Encrypt(key, plaintext, RandomBytes(8), RandomBytes(12), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>可注入 salt/nonce/时间的加密（便于固定向量单测）。</summary>
    public static EncryptedRequest Encrypt(byte[] key, byte[] plaintext, byte[] salt, byte[] nonce, long nowMs)
    {
        if (key.Length != 32) throw new ArgumentException("key 必须是 32 字节", nameof(key));
        if (salt.Length != 8) throw new ArgumentException("salt 必须是 8 字节", nameof(salt));
        if (nonce.Length != 12) throw new ArgumentException("nonce 必须是 12 字节", nameof(nonce));

        var requestedAt = (nowMs / 1000).ToString(CultureInfo.InvariantCulture);
        var requestedAtMs = nowMs.ToString(CultureInfo.InvariantCulture);

        var sessionKey = SessionKey(key, salt);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(sessionKey, tagSizeInBytes: 16))
            gcm.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.ASCII.GetBytes(requestedAt));

        var packed = new byte[nonce.Length + ciphertext.Length + tag.Length];
        Array.Copy(nonce, 0, packed, 0, nonce.Length);
        Array.Copy(ciphertext, 0, packed, nonce.Length, ciphertext.Length);
        Array.Copy(tag, 0, packed, nonce.Length + ciphertext.Length, tag.Length);

        var pin = Convert.ToHexString(salt).ToLowerInvariant();
        return new EncryptedRequest(Convert.ToBase64String(packed), pin, requestedAt, requestedAtMs);
    }

    /// <summary>解密（测试与自校验用）；失败返回 null。</summary>
    public static byte[]? Decrypt(byte[] key, byte[] salt, string bodyB64, string requestedAt)
    {
        try
        {
            var packed = Convert.FromBase64String(bodyB64);
            if (packed.Length < 12 + 16) return null;
            var nonce = packed.AsSpan(0, 12).ToArray();
            var tag = packed.AsSpan(packed.Length - 16, 16).ToArray();
            var ciphertext = packed.AsSpan(12, packed.Length - 12 - 16).ToArray();

            var plaintext = new byte[ciphertext.Length];
            using var gcm = new AesGcm(SessionKey(key, salt), tagSizeInBytes: 16);
            gcm.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.ASCII.GetBytes(requestedAt));
            return plaintext;
        }
        catch { return null; }
    }

    private static byte[] SessionKey(byte[] key, byte[] salt)
    {
        var sessionKey = new byte[32];
        for (var i = 0; i < 8; i++) sessionKey[i] = (byte)(key[i] ^ salt[i]);
        Array.Copy(key, 8, sessionKey, 8, 24);
        return sessionKey;
    }

    public static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    /// <summary>解析 64 位 hex（容忍 0x 前缀与首尾空白）；长度/字符不符返回 false。</summary>
    public static bool TryParseKeyHex(string? hex, out byte[] key)
    {
        key = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length != 64) return false;
        var bytes = new byte[32];
        for (var i = 0; i < 32; i++)
        {
            if (!byte.TryParse(s.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        }
        key = bytes;
        return true;
    }

    /// <summary>
    /// 解析 BASE_KEY：手动配置 &gt; 环境变量 TRAE_AGENT_BASE_KEY &gt; 本地落盘槽；
    /// 均无返回 null（走明文通道）。内置参考常量不参与本链。
    /// </summary>
    public static byte[]? ResolveBaseKey(string? manual)
    {
        if (TryParseKeyHex(manual, out var k)) return k;
        if (TryParseKeyHex(Environment.GetEnvironmentVariable(BaseKeyEnv), out var e)) return e;
        try
        {
            var path = Path.Combine(Paths.DataDir, BaseKeySlotFile);
            if (File.Exists(path) && TryParseKeyHex(File.ReadAllText(path), out var f)) return f;
        }
        catch { /* 读取失败视为未配置 */ }
        return null;
    }

    /// <summary>trace-id 形态：00-&lt;32hex&gt;-&lt;32hex&gt;-01。</summary>
    public static string NewTraceId() => $"00-{Hex32()}-{Hex32()}-01";

    /// <summary>request-id 形态：req_&lt;32hex&gt;。</summary>
    public static string NewRequestId() => "req_" + Hex32();

    /// <summary>X-Helios 头值（上游准入校验，任意非空值可通过）：1:&lt;trace&gt;。</summary>
    public static string HeliosHeaderValue(string traceId) => "1:" + traceId;

    /// <summary>X-Medusa 头值：m&lt;request&gt;。</summary>
    public static string MedusaHeaderValue(string requestId) => "m" + requestId;

    private static string Hex32() => Convert.ToHexString(RandomBytes(16)).ToLowerInvariant();

    /// <summary>上游加密层拒绝形态（可判定为「需要加密」）。</summary>
    public static bool IsEncryptionLayerFailure(string? body)
        => body != null && (
            body.Contains("crypto decrypt failed", StringComparison.Ordinal) ||
            body.Contains("base64 decode failed", StringComparison.Ordinal) ||
            body.Contains("Signature invalid", StringComparison.Ordinal));

    /// <summary>403 准入拒绝：响应体含独立数字 4011 或 U002。</summary>
    public static bool IsAdmissionRejected(string? body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        if (body.Contains("U002", StringComparison.Ordinal)) return true;
        if (body.Contains("access_rejected", StringComparison.Ordinal)) return true;
        for (var at = body.IndexOf("4011", StringComparison.Ordinal); at >= 0;
             at = body.IndexOf("4011", at + 1, StringComparison.Ordinal))
        {
            var end = at + 4;
            if (end < body.Length && char.IsAsciiDigit(body[end])) continue;
            if (at > 0 && char.IsAsciiDigit(body[at - 1])) continue;
            return true;
        }
        return false;
    }
}
