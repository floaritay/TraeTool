using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using TraeTool.Models;
using TraeTool.Services;
using TraeTool.Services.Gateway;
using Xunit;

namespace TraeTool.Tests;

/// <summary>上游适配器的纯逻辑部分：SSE/JSON 响应解析与请求头写入。</summary>
public class TraeChatUpstreamTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request);
    }

    /// <summary>按客户端实际返回帧格式构造的 SSE（event: meta / event: output / [DONE]）。</summary>
    private static string RealSse(params string[] outputs)
    {
        var nl = "\n";
        var sb = new StringBuilder();
        sb.Append("event: meta").Append(nl);
        sb.Append("data: {\"id\":\"202611071737064849629CE12C6C0DD1E7\",\"model\":\"S-CodeFusionContext\",\"ab_versions\":[\"\"]}");
        sb.Append(nl).Append(nl);
        foreach (var text in outputs)
        {
            sb.Append("event: output").Append(nl);
            sb.Append("data: {\"created\":0,\"choices\":[{\"text\":\"").Append(Escape(text)).Append("\"}]}");
            sb.Append(nl).Append(nl);
        }
        sb.Append("event: done").Append(nl);
        sb.Append("data: [DONE]").Append(nl).Append(nl);
        return sb.ToString();
    }
    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    [Fact]
    public void ParseResponse_recognizes_sse_and_reads_choices_text()
    {
        var res = TraeChatUpstream.ParseResponse(RealSse("hello "), "trae");

        Assert.True(res.Ok, res.Error?.Message);
        Assert.Equal("hello ", res.Completion!.Content);
        Assert.Equal("stop", res.Completion.FinishReason);
        Assert.Equal("trae", res.Completion.Model);
    }

    [Fact]
    public void ParseSse_concatenates_multiple_output_frames()
    {
        var res = TraeChatUpstream.ParseResponse(RealSse("abc", "def", "gHi"), "m");

        Assert.True(res.Ok, res.Error?.Message);
        Assert.Equal("abcdefgHi", res.Completion!.Content);
    }

    [Fact]
    public void ParseSse_picks_up_finish_reason_from_choice()
    {
        var sse = """
            event: output
            data: {"choices":[{"text":"x","finish_reason":"length"}]}

            """;
        var res = TraeChatUpstream.ParseResponse(sse, "m");

        Assert.True(res.Ok, res.Error?.Message);
        Assert.Equal("length", res.Completion!.FinishReason);
    }

    [Fact]
    public void ParseSse_without_text_is_format_error()
    {
        var res = TraeChatUpstream.ParseResponse("event: meta\ndata: {\"id\":\"1\"}\n\n", "m");

        Assert.False(res.Ok);
        Assert.Equal("upstream_error", res.Error!.Type);
        Assert.Contains("没有可用文本", res.Error.Message);
    }

    [Fact]
    public void ParseSse_garbage_data_in_output_is_error()
    {
        var res = TraeChatUpstream.ParseResponse("event: output\ndata: {not json}\n\n", "m");

        Assert.False(res.Ok);
        Assert.Contains("不是合法 JSON", res.Error!.Message);
    }

    [Fact]
    public void ParseResponse_routes_json_body_to_json_branch()
    {
        var res = TraeChatUpstream.ParseResponse(
            """{"choices":[{"message":{"role":"assistant","content":"chat text"},"finish_reason":"stop"}]}""", "m");

        Assert.True(res.Ok, res.Error?.Message);
        Assert.Equal("chat text", res.Completion!.Content);
    }

    [Fact]
    public void ParseResponse_accepts_completion_style_text_field()
    {
        var res = TraeChatUpstream.ParseResponse(
            """{"choices":[{"text":"inline text"}]}""", "m");

        Assert.True(res.Ok, res.Error?.Message);
        Assert.Equal("inline text", res.Completion!.Content);
    }

    [Fact]
    public void ParseResponse_unrecognized_json_reports_excerpt()
    {
        var res = TraeChatUpstream.ParseResponse("""{"code":0,"message":"whatever"}""", "m");

        Assert.False(res.Ok);
        Assert.Contains("响应格式与预期不符", res.Error!.Message);
        Assert.Contains("\"code\":0", res.Error.Message);
    }

    [Fact]
    public void Observed_headers_include_cloud_ide_jwt_and_static_client_id()
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/x");
        var account = new Account { Token = "jwt-token", Session = "sess", DeviceId = "1000000000000009" };

        TraeChatUpstream.ApplyObservedHeaders(msg, account);

        Assert.True(msg.Headers.TryGetValues("authorization", out var auth));
        // 鉴权方案是 Cloud-IDE-JWT（Bearer 会被上游判未认证）
        Assert.Equal("Cloud-IDE-JWT jwt-token", auth!.First());
        Assert.True(msg.Headers.TryGetValues("x-app-id", out var appId));
        Assert.NotEmpty(appId!);
        Assert.True(msg.Headers.TryGetValues("x-device-id", out var deviceId));
        Assert.Equal("1000000000000009", deviceId!.First());
        Assert.True(msg.Headers.TryGetValues("x-request-id", out var reqId));
        Assert.NotEmpty(reqId!);
    }

    [Fact]
    public void BuildBody_emits_openai_shaped_json()
    {
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, false, 0.5, 128);
        var json = TraeChatUpstream.BuildLegacyBody(req, "uid-1", "1000000000000001");

        Assert.Contains(Q("model") + ":" + Q("m"), json);
        Assert.Contains(Q("role") + ":" + Q("user"), json);
        Assert.Contains(Q("content") + ":[{" + Q("type") + ":" + Q("text") + "," + Q("text") + ":" + Q("hi") + "}]", json);
        Assert.Contains(Q("temperature") + ":0.5", json);
        Assert.Contains(Q("max_tokens") + ":128", json);
    }

    [Fact]
    public void BuildBody_carries_required_upstream_fields()
    {
        var json = TraeChatUpstream.BuildLegacyBody(
            new ChatRequest("DeepSeek-V4-Flash", new[] { new ChatMessage("user", "hi") }, false, null, null),
            "uid-1", "1000000000000001");

        Assert.Contains(Q("config_name") + ":" + Q("DeepSeek-V4-Flash"), json);
        Assert.Contains(Q("model_name") + ":" + Q("deepseek_v4_flash__dev"), json);
        Assert.Contains(Q("function") + ":" + Q("solo_work_lite"), json);
        Assert.Contains(Q("prompt_max_tokens") + ":168000", json);
        Assert.Contains(Q("max_tokens") + ":4096", json);
        Assert.Contains(Q("mode") + ":" + Q("FunctionCall"), json);
        Assert.Contains(Q("user_id") + ":" + Q("uid-1"), json);
        Assert.Contains(Q("device_id") + ":" + Q("1000000000000001"), json);
        Assert.Contains(Q("stream") + ":true", json);
    }

    [Fact]
    public void BuildBody_maps_solo_agent_models_to_their_view()
    {
        var json = TraeChatUpstream.BuildLegacyBody(
            new ChatRequest("deepseek-v4.1-flash", new[] { new ChatMessage("user", "hi") }, false, null, null),
            null, null);

        Assert.Contains(Q("config_name") + ":" + Q("deepseek-v4.1-flash"), json);
        Assert.Contains(Q("model_name") + ":" + Q("deepseek-v4.1-flash__dev"), json);
        Assert.Contains(Q("function") + ":" + Q("solo_agent"), json);
    }

    [Fact]
    public void BuildBody_unknown_model_follows_dev_naming_rule()
    {
        var json = TraeChatUpstream.BuildLegacyBody(
            new ChatRequest("brand-new-model", new[] { new ChatMessage("user", "hi") }, false, null, null),
            null, null);

        Assert.Contains(Q("config_name") + ":" + Q("brand-new-model"), json);
        Assert.Contains(Q("model_name") + ":" + Q("brand-new-model__dev"), json);
        Assert.Contains(Q("function") + ":" + Q("solo_work_lite"), json);
    }

    /// <summary>拼 JSON 片段（避免在测试里写转义字符串）。</summary>
    private static string Q(string s) => "\"" + s + "\"";

    [Fact]
    public void ParseSse_error_frame_surfaces_upstream_code_and_message()
    {
        var sse = @"id:1
event:error
data:{""code"":2001,""message"":""[LLMUtilsChat.resolveByUsage] function is empty, cannot resolve model by usage="",""extra"":null}

id:2
event:done
data:{""finish_reason"":""stop""}
";
        var res = TraeChatUpstream.ParseSse(sse, "m");

        Assert.False(res.Ok);
        Assert.Contains("2001", res.Error!.Message);
        Assert.Contains("resolveByUsage", res.Error.Message);
        Assert.Contains("function is empty", res.Error.Message);
    }

    [Fact]
    public void ParseSse_done_without_text_reports_upstream_empty()
    {
        var sse = @"event:done
data:{""finish_reason"":""stop""}
";
        var res = TraeChatUpstream.ParseSse(sse, "m");

        Assert.False(res.Ok);
        Assert.Contains("完成但没有文本", res.Error!.Message);
    }

    // ---------- cloud_agent（create_agent_task）请求体 ----------

    [Fact]
    public void BuildBody_cloud_agent_carries_protocol_and_user_input()
    {
        var json = TraeChatUpstream.BuildBody(
            new ChatRequest("deepseek-v4.1-flash", new[] { new ChatMessage("user", "hi") }, false, null, null),
            "uid-1", "1000000000000001");

        Assert.Contains(Q("agent_version") + ":" + Q("v3"), json);
        Assert.Contains(Q("ide_version") + ":" + Q("3.4.42"), json);
        Assert.Contains(Q("config_source") + ":1", json);
        Assert.Contains(Q("user_input") + ":{", json);
        Assert.Contains(Q("text_content") + ":" + Q("hi"), json);
        Assert.Contains(Q("available_tool_list") + ":[", json);
        Assert.Contains(Q("render_context") + ":{", json);
        Assert.Contains(Q("conversation_id"), json);
    }

    [Fact]
    public void BuildBody_maps_tools_into_mcp_roster()
    {
        var tools = """[{"type":"function","function":{"name":"get_weather","description":"d","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}}]""";
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, false, null, null, tools, "\"auto\"");
        var json = TraeChatUpstream.BuildBody(req, "uid", "dev");

        Assert.Contains(Q("mcp_tool_list") + ":[{", json);
        Assert.Contains(Q("name") + ":" + Q("get_weather"), json);
        Assert.Contains(Q("full_label") + ":" + Q("mcp__local__get_weather"), json);
        Assert.Contains(Q("available_tool_list") + ":[" + Q("mcp__local__get_weather"), json);
        Assert.Contains("__trae_client_tool_slot_", json);
    }

    [Fact]
    public void BuildBody_tool_choice_none_drops_tool_definitions()
    {
        var tools = """[{"type":"function","function":{"name":"get_weather","parameters":{}}},{"type":"function","function":{"name":"get_time","parameters":{}}}]""";
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, false, null, null, tools, "\"none\"");
        var json = TraeChatUpstream.BuildBody(req, "uid", "dev");

        Assert.DoesNotContain("mcp__local__get_weather", json);
        Assert.DoesNotContain("mcp__local__get_time", json);
        Assert.Contains("__trae_client_tool_slot_0", json);
    }

    [Fact]
    public void BuildBody_content_null_produces_no_null_text()
    {
        var json = TraeChatUpstream.BuildBody(
            new ChatRequest("m", new[] { new ChatMessage("user", "") }, false, null, null),
            "uid", "dev");

        Assert.DoesNotContain(Q("text_content") + ":null", json);
        Assert.Contains(Q("text_content") + ":" + Q(""), json);
    }

    [Fact]
    public void BuildLegacyBody_content_null_produces_empty_text_segment()
    {
        var json = TraeChatUpstream.BuildLegacyBody(
            new ChatRequest("m", new[] { new ChatMessage("user", "") }, false, null, null),
            "uid", "dev");

        Assert.Contains(Q("content") + ":[{" + Q("type") + ":" + Q("text") + "," + Q("text") + ":" + Q("") + "}]", json);
    }

    // ---------- 准入头 / 加密头 ----------

    [Fact]
    public void Observed_headers_include_admission_headers()
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/x");
        var account = new Account { Token = "jwt-token", AccountUid = "uid-9", DeviceId = "1000000000000009" };

        TraeChatUpstream.ApplyObservedHeaders(msg, account);

        Assert.True(msg.Headers.TryGetValues("x-uid", out var uid));
        Assert.Equal("uid-9", uid!.First());
        Assert.True(msg.Headers.TryGetValues("x-machine-id", out _));
        Assert.True(msg.Headers.TryGetValues("x-harness", out var harness));
        Assert.Equal("1", harness!.First());
        Assert.True(msg.Headers.TryGetValues("x-bridge-transport", out _));
        Assert.True(msg.Headers.TryGetValues("x-agent-host-type", out _));
        Assert.True(msg.Headers.TryGetValues("x-tt-trace-id", out _));
        Assert.True(msg.Headers.TryGetValues("x-helios", out var helios));
        Assert.StartsWith("1:", helios!.First());
        Assert.True(msg.Headers.TryGetValues("x-medusa", out var medusa));
        Assert.StartsWith("m", medusa!.First());
        Assert.False(msg.Headers.TryGetValues("X-Request-Pin", out _));
    }

    [Fact]
    public void Encryption_headers_add_pin_and_timestamps()
    {
        var key = Convert.FromHexString(TraeAgentCrypto.ReferenceBaseKeyHex);
        var enc = TraeAgentCrypto.Encrypt(key, Encoding.UTF8.GetBytes("{}"),
            new byte[8], new byte[12], 1_700_000_000_000);
        var msg = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/x");

        TraeChatUpstream.ApplyEncryptionHeaders(msg, enc);

        Assert.True(msg.Headers.TryGetValues("X-Request-Pin", out var pin));
        Assert.Equal(16, pin!.First().Length);
        Assert.True(msg.Headers.TryGetValues("X-Requested-At", out var at));
        Assert.Equal("1700000000", at!.First());
        Assert.True(msg.Headers.TryGetValues("X-Requested-At-Ms", out var atMs));
        Assert.Equal("1700000000000", atMs!.First());
    }

    [Fact]
    public async Task Plaintext_rejected_by_encryption_layer_retries_encrypted()
    {
        var seen = new List<bool>();
        var handler = new FakeHandler(request =>
        {
            seen.Add(request.Headers.Contains("X-Request-Pin"));
            if (seen.Count == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("crypto decrypt failed"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(RealSse("ok"), Encoding.UTF8, "text/event-stream"),
            });
        });

        var prevKey = TraeChatUpstream.ManualBaseKey;
        TraeAgentMode.Reset();
        TraeChatUpstream.ManualBaseKey = TraeAgentCrypto.ReferenceBaseKeyHex;
        try
        {
            var upstream = new TraeChatUpstream(new HttpClient(handler));
            var account = new Account { Token = "t", DeviceId = "dev", AccountUid = "u" };
            var req = new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, true, null, null);

            var text = new StringBuilder();
            await foreach (var d in upstream.StreamAsync(account, req, CancellationToken.None))
                if (d.Content is { Length: > 0 } c) text.Append(c);

            Assert.Equal("ok", text.ToString());
            Assert.False(seen[0]);                 // 首次明文：不带 X-Request-Pin
            Assert.True(seen[1]);                  // 重试加密：带 X-Request-Pin
            Assert.True(TraeAgentMode.EncryptionRequired);
        }
        finally
        {
            TraeChatUpstream.ManualBaseKey = prevKey;
            TraeAgentMode.Reset();
        }
    }

    [Fact]
    public async Task Encrypted_mode_first_request_carries_pin()
    {
        var seen = new List<bool>();
        var handler = new FakeHandler(_ =>
        {
            seen.Add(_.Headers.Contains("X-Request-Pin"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(RealSse("ok"), Encoding.UTF8, "text/event-stream"),
            });
        });

        var prevKey = TraeChatUpstream.ManualBaseKey;
        TraeAgentMode.SetEncryptionRequired(true);
        TraeChatUpstream.ManualBaseKey = TraeAgentCrypto.ReferenceBaseKeyHex;
        try
        {
            var upstream = new TraeChatUpstream(new HttpClient(handler));
            var account = new Account { Token = "t", DeviceId = "dev", AccountUid = "u" };
            var req = new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, true, null, null);

            await foreach (var _ in upstream.StreamAsync(account, req, CancellationToken.None)) { }

            Assert.True(seen[0]);                  // 已置加密标志：首次即带 pin
        }
        finally
        {
            TraeChatUpstream.ManualBaseKey = prevKey;
            TraeAgentMode.Reset();
        }
    }

    [Fact]
    public async Task Legacy_endpoint_flag_uses_old_path_and_body()
    {
        Uri? seenUri = null;
        string? seenBody = null;
        var handler = new FakeHandler(request =>
        {
            seenUri = request.RequestUri;
            seenBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(RealSse("ok"), Encoding.UTF8, "text/event-stream"),
            });
        });

        var prev = TraeChatUpstream.UseLegacyEndpoint;
        TraeChatUpstream.UseLegacyEndpoint = true;
        TraeChatUpstream.ManualBaseKey = TraeAgentCrypto.ReferenceBaseKeyHex;
        TraeAgentMode.Reset();
        try
        {
            var upstream = new TraeChatUpstream(new HttpClient(handler));
            var account = new Account { Token = "t", DeviceId = "dev", AccountUid = "u" };
            var req = new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, true, null, null);

            await foreach (var _ in upstream.StreamAsync(account, req, CancellationToken.None)) { }

            Assert.Contains("/api/agent/v3/llm_utils_chat", seenUri!.AbsolutePath);
            Assert.Contains("\"mode\":\"FunctionCall\"", seenBody);
            Assert.DoesNotContain("\"agent_version\"", seenBody);
        }
        finally
        {
            TraeChatUpstream.UseLegacyEndpoint = prev;
            TraeChatUpstream.ManualBaseKey = null;
            TraeAgentMode.Reset();
        }
    }

    [Fact]
    public void Conversation_id_is_stable_per_account_and_first_user_text()
    {
        static string ConvId(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("conversation_id").GetString()!;
        }

        var req = new ChatRequest("m", new[] { new ChatMessage("user", "hello") }, false, null, null);
        var a = ConvId(TraeChatUpstream.BuildBody(req, "uid-1", "dev"));
        var b = ConvId(TraeChatUpstream.BuildBody(req, "uid-1", "dev"));
        var otherText = ConvId(TraeChatUpstream.BuildBody(
            new ChatRequest("m", new[] { new ChatMessage("user", "another") }, false, null, null), "uid-1", "dev"));
        var otherUid = ConvId(TraeChatUpstream.BuildBody(req, "uid-2", "dev"));

        Assert.Equal(a, b);             // 同账号 + 同首条用户文本 → 稳定
        Assert.NotEqual(a, otherText);  // 首条文本变 → 变
        Assert.NotEqual(a, otherUid);   // 换账号 → 变
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", a);
    }

    [Fact]
    public void BuildBody_cloud_agent_carries_max_tokens_and_temperature()
    {
        var json = TraeChatUpstream.BuildBody(
            new ChatRequest("m", new[] { new ChatMessage("user", "hi") }, false, 0.3, 128),
            "uid", "dev");

        Assert.Contains(Q("max_tokens") + ":128", json);
        Assert.Contains(Q("temperature") + ":0.3", json);
    }
}
