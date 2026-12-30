using System.Text.Json;

namespace TraeTool.Services.Gateway;

/// <summary>请求体映射：客户端模型名 → 上游 config_name / model_name，以及请求头里的版本标识。</summary>
public sealed partial class TraeChatUpstream
{
    /// <summary>请求体里的 ide 版本标识（与上游注册的客户端版本一致）。</summary>
    public const string IdeVersion = "0.1.50";
    public const string IdeVersionCode = "20260811";

    /// <summary>
    /// 上游 resolveByUsage 的 function 入参；取自 batch_get_detail_param 的 function_configs[0].function。
    /// 未命中 <see cref="SoloAgentModels"/> 的模型用这个视图。
    /// </summary>
    public const string DefaultFunction = "solo_work_lite";

    /// <summary>仅在 solo_agent 视图可用的模型（大小写不敏感）；视图不符上游报 4001/4023。</summary>
    private static readonly string[] SoloAgentModels =
    [
        "doubao-seed-code", "glm-5.3-flash", "qwen3.8-flash",
        "deepseek-v4.1-flash", "kimi-k2.8-preview",
    ];

    /// <summary>客户端模型名 → (canonical config_name, 上游内部 model_name)；未收录按 {model}__dev 规则。</summary>
    private static readonly Dictionary<string, (string Config, string Model)> ModelPairs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["doubao-seed-evolving"] = ("Doubao-Seed-Evolving", "Doubao-Seed-Evolving__dev"),
            ["doubao-seed-2.1-pro"] = ("Doubao-Seed-2.1-Pro", "Doubao-Seed-2.1-Pro__dev"),
            ["seed-code-pro-0430"] = ("Doubao-Seed-2.1-Pro", "Doubao-Seed-2.1-Pro__dev"),
            ["doubao-seed-2.1-turbo"] = ("Doubao-Seed-2.1-Turbo", "Doubao-Seed-2.1-Turbo__dev"),
            ["doubao-seed-code"] = ("Doubao-Seed-Code", "Doubao-Seed-Code__dev"),
            ["glm-5.3-flash"] = ("glm-5.3-flash", "glm-5.3-flash__dev"),
            ["qwen3.8-flash"] = ("qwen3.8-flash", "qwen3.8-flash__dev"),
            ["glm-5.2"] = ("glm-5.2", "glm-5.2__dev"),
            ["glm-5.3"] = ("glm-5.3", "glm-5.3__dev"),
            ["glm-5"] = ("glm-5", "glm-5__dev"),
            ["glm-5-turbo"] = ("glm-5-turbo", "glm-5-turbo__dev"),
            ["deepseek-v4.1-flash"] = ("deepseek-v4.1-flash", "deepseek-v4.1-flash__dev"),
            ["deepseek-v4-flash"] = ("DeepSeek-V4-Flash", "deepseek_v4_flash__dev"),
            ["deepseek-v4-flash-official"] = ("DeepSeek-V4-Flash-Official", "DeepSeek-V4-Flash-Official__dev"),
            ["deepseek-v4-pro"] = ("DeepSeek-V4-Pro", "deepseek_v4_pro__dev"),
            ["deepseek-v4-pro-official"] = ("DeepSeek-V4-Pro-Official", "DeepSeek-V4-Pro-Official__dev"),
            ["kimi-k2.6"] = ("kimi-k2.6", "kimi-k2.6__dev"),
            ["kimi-k2.7-code"] = ("kimi-k2.7-code", "kimi-k2.7-code__dev"),
            ["kimi-k2.8-preview"] = ("kimi-k2.8-preview", "kimi-k2.8-preview__dev"),
            ["kimi-k3"] = ("kimi-k3", "kimi-k3__dev"),
            ["minimax-m3"] = ("minimax-m3", "minimax-m3__dev"),
            ["qwen3.8-max"] = ("qwen3.8-max", "qwen3.8-max__dev"),
            ["qwen-3.7-plus"] = ("qwen-3.7-plus", "qwen-3.7-plus__dev"),
        };

    /// <summary>按模型名定 function。</summary>
    private static string FunctionForModel(string model)
        => Array.IndexOf(SoloAgentModels, model.Trim().ToLowerInvariant()) >= 0
            ? "solo_agent"
            : DefaultFunction;

    /// <summary>解析 (config_name, model_name)；未收录按 model_name = {model}__dev。</summary>
    private static (string Config, string Model) ResolveModelPair(string model)
    {
        var name = (model ?? "").Trim();
        return ModelPairs.TryGetValue(name, out var pair) ? pair : (name, name + "__dev");
    }

    /// <summary>
    /// cloud_agent（create_agent_task）请求体。字段与官方 3.4.x 客户端对齐：
    /// conversation_id / session_id / user_id / agent_type / config_name / model_name /
    /// function / config_source / agent_version(v3) / mode_type / access_type / device_id /
    /// ide_version / user_input.messages[{type,text_content}] / render_context.variables /
    /// available_tool_list / mcp_tool_list / mcp_tool_name。
    /// 消息按 cloud_agent 口径扁平化为单一 prompt（system/历史/当前请求分段）。
    /// available_tool_list 补足至 16 项占位槽（上游准入阈值）。
    /// </summary>
    public static string BuildBody(ChatRequest request, string? userUid, string? deviceId)
    {
        var model = (request.Model ?? "").Trim();
        var (configName, modelName) = ResolveModelPair(model);
        var function = FunctionForModel(model);

        var firstUser = request.Messages.FirstOrDefault(m => m.Role == "user")?.Content ?? "";
        var prompt = FlattenForCloudAgent(request.Messages);

        var tools = ParseTools(request.ToolsJson, request.ToolChoiceJson);
        var mcpTools = new List<Dictionary<string, object?>>();
        var mcpToolNames = new List<string>();
        foreach (var t in tools)
        {
            mcpTools.Add(new Dictionary<string, object?>
            {
                ["name"] = t.Name,
                ["full_label"] = "mcp__local__" + t.Name,
                ["label"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = t.Schema,
            });
            mcpToolNames.Add(t.Name);
        }
        var available = mcpTools.Select(t => (string)t["full_label"]!).ToList();
        PadAvailableToolList(available);
        object mcpToolList = mcpTools.Count == 0
            ? Array.Empty<object>()
            : new object[]
            {
                new Dictionary<string, object?>
                {
                    ["server_name"] = "local",
                    ["server_label"] = "local",
                    ["description"] = "",
                    ["tools"] = mcpTools,
                },
            };
        var mcpToolName = new Dictionary<string, object?> { ["local"] = mcpToolNames };

        var inputId = Convert.ToHexString(TraeAgentCrypto.RandomBytes(12)).ToLowerInvariant();
        var body = new Dictionary<string, object?>
        {
            ["conversation_id"] = DeriveConversationId(userUid, firstUser),
            ["session_id"] = Guid.NewGuid().ToString(),
            ["user_id"] = userUid ?? "",
            ["agent_type"] = function,
            ["agent_id"] = function,
            ["agent_name"] = function,
            ["config_name"] = configName,
            ["model_name"] = modelName,
            ["function"] = function,
            ["config_source"] = 1,
            ["agent_version"] = TraeAgentCrypto.ProtocolVersion,
            ["mode_type"] = 0,
            ["access_type"] = 1,
            ["device_id"] = deviceId ?? "",
            ["ide_version"] = TraeAgentCrypto.AgentVersion,
            ["user_input"] = new Dictionary<string, object?>
            {
                ["id"] = inputId,
                // content 缺失/为 null 时归一化为空串文本分片，不产生 null
                ["messages"] = new object[]
                {
                    new Dictionary<string, object?> { ["type"] = "text", ["text_content"] = prompt },
                },
            },
            ["render_context"] = new Dictionary<string, object?>
            {
                ["variables"] = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["user_input"] = prompt,
                    ["date"] = DateTime.Now.ToString("yyyy-MM-dd"),
                    ["workspace_path"] = "",
                }),
            },
            ["available_tool_list"] = available,
            ["mcp_tool_list"] = mcpToolList,
            ["mcp_tool_name"] = mcpToolName,
        };
        // 透传客户端输出/采样控制（迁移后不再丢失）
        if (request.MaxTokens.HasValue) body["max_tokens"] = request.MaxTokens.Value;
        if (request.Temperature.HasValue) body["temperature"] = request.Temperature.Value;
        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// 旧端点（llm_utils_chat）请求体，作为可配置回退（默认不启用）。
    /// 必需字段：config_name / model_name / function / max_tokens / prompt_max_tokens /
    /// conversation_id / session_id / user_id / device_id / project_id / mode / ide+app 标识。
    /// messages[].content 必须是对象数组（字符串会 400/code 4001）。
    /// </summary>
    public static string BuildLegacyBody(ChatRequest request, string? userUid, string? deviceId)
    {
        var model = (request.Model ?? "").Trim();
        var (configName, modelName) = ResolveModelPair(model);

        var body = new Dictionary<string, object?>
        {
            ["config_name"] = configName,
            ["model_name"] = modelName,
            ["model"] = model,
            ["function"] = FunctionForModel(model),
            ["stream"] = true,
            ["max_tokens"] = request.MaxTokens ?? 4096,
            ["prompt_max_tokens"] = 168000,
            ["mode"] = "FunctionCall",
            ["conversation_id"] = Guid.NewGuid().ToString(),
            ["session_id"] = Guid.NewGuid().ToString(),
            ["project_id"] = Guid.NewGuid().ToString(),
            ["user_id"] = userUid ?? "",
            ["device_id"] = deviceId ?? "",
            ["ide_version"] = IdeVersion,
            ["ide_version_code"] = IdeVersionCode,
            ["app_id"] = AppId,
            ["package_type"] = "stable_cn",
            ["messages"] = request.Messages.Select(m => new
            {
                role = m.Role,
                // content 为空时归一化为空文本对象数组，不产生 null
                content = new[] { new { type = "text", text = m.Content ?? "" } },
            }).ToArray(),
        };
        if (request.Temperature.HasValue) body["temperature"] = request.Temperature.Value;
        return JsonSerializer.Serialize(body);
    }

    /// <summary>available_tool_list 占位槽下限（上游准入阈值）。</summary>
    private const int MinToolSlots = 16;

    private static void PadAvailableToolList(List<string> available)
    {
        var existing = new HashSet<string>(available, StringComparer.Ordinal);
        for (var i = 0; available.Count < MinToolSlots; i++)
        {
            var name = "__trae_client_tool_slot_" + i;
            if (existing.Add(name)) available.Add(name);
        }
    }

    /// <summary>工具名净化：仅保留字母/数字/下划线/连字符，其余替换为下划线。</summary>
    private static string SanitizeToolName(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name.Trim())
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        return sb.Length == 0 ? "tool" : sb.ToString();
    }

    /// <summary>解析 OpenAI tools[]（兼容 {function:{...}} 与扁平两种形态）；tool_choice 仅本地过滤。</summary>
    private static List<(string Name, string Description, string Schema)> ParseTools(
        string? toolsJson, string? toolChoiceJson)
    {
        var result = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(toolsJson)) return result;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(toolsJson); }
        catch { return result; }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            var choiceNone = ToolChoiceIsNone(toolChoiceJson);
            var choiceName = ToolChoiceFunctionName(toolChoiceJson);
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                var fn = t.ValueKind == JsonValueKind.Object && t.TryGetProperty("function", out var f)
                    ? f : t;
                if (fn.ValueKind != JsonValueKind.Object) continue;
                var name = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString() ?? "" : "";
                if (name.Trim().Length == 0) continue;
                if (choiceNone) continue;
                if (choiceName != null && !string.Equals(name, choiceName, StringComparison.Ordinal)) continue;
                var desc = fn.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString() ?? "" : "";
                var schema = fn.TryGetProperty("parameters", out var p) ? p.GetRawText() : "{}";
                result.Add((SanitizeToolName(name), desc, schema));
            }
        }
        return result;
    }

    private static bool ToolChoiceIsNone(string? choiceJson)
    {
        if (string.IsNullOrWhiteSpace(choiceJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(choiceJson);
            return doc.RootElement.ValueKind == JsonValueKind.String &&
                   string.Equals(doc.RootElement.GetString(), "none", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? ToolChoiceFunctionName(string? choiceJson)
    {
        if (string.IsNullOrWhiteSpace(choiceJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(choiceJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object &&
                fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                return name.GetString();
        }
        catch { /* 忽略非法 tool_choice */ }
        return null;
    }

    /// <summary>把 OpenAI messages 扁平化为 cloud_agent 的单一 prompt。</summary>
    private static string FlattenForCloudAgent(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0) return "";
        if (messages.Count == 1) return messages[0].Content ?? "";

        var sb = new System.Text.StringBuilder();
        var systems = messages.Where(m => m.Role == "system").ToList();
        if (systems.Count > 0)
        {
            sb.Append("[System Instructions]\n");
            foreach (var s in systems) sb.Append(s.Content).Append('\n');
        }
        var turns = messages.Where(m => m.Role != "system").ToList();
        var last = turns.LastOrDefault();
        if (turns.Count > 1)
        {
            sb.Append("[Conversation History]\n");
            foreach (var m in turns.Take(turns.Count - 1))
                sb.Append(m.Role).Append(": ").Append(m.Content).Append('\n');
        }
        if (last != null)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(last.Role == "user" ? "[Current User Request]\n" : "[Tool Result]\n");
            sb.Append(last.Content);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>conversation_id 稳定派生：sha256("agentv3|uid|首条用户文本") 前 16 字节 + v4 位。</summary>
    private static string DeriveConversationId(string? uid, string firstUserText)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var digest = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"agentv3|{uid}|{firstUserText}"));
        var b = new byte[16];
        Array.Copy(digest, b, 16);
        b[6] = (byte)((b[6] & 0x0f) | 0x40);
        b[8] = (byte)((b[8] & 0x3f) | 0x80);
        var h = Convert.ToHexString(b).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }
}
