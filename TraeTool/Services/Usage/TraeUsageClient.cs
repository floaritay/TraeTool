using System.Net.Http;
using System.Text;
using System.Text.Json;
using TraeTool.Models;

namespace TraeTool.Services.Usage;

/// <summary>用量查询的本地日窗口。</summary>
public sealed record UsageWindow(DateTime Start, DateTime End);

/// <summary>
/// Trae 用量统计客户端（接口逆向自 www.trae.cn/dashboard#usage 页面）。
/// 认证与签到一致：Cloud-IDE-JWT + X-Cloudide-Session Cookie + Referer/Origin。
/// 双源分段（本地日 &gt;= 2026-12-22 走新接口 query_user_usage_primary/detail，&lt; 走旧接口
/// query_user_usage_group_by_session）；两段结果合并进 UsageStore。
/// 附带：POST /trae/api/v2/pay/expired_ents（资格包过期提醒）。
/// </summary>
public sealed class TraeUsageClient
{
    private const string BaseUrl = "https://api.trae.cn";
    private const string LegacyPath = "/trae/api/v1/pay/query_user_usage_group_by_session";
    private const string PrimaryPath = "/trae/api/v1/pay/query_user_usage_primary";

    /// <summary>新客户端用量口径切换日（本地日，含）起走新接口。</summary>
    public static readonly DateTime V2SwitchDate = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Local);

    private readonly HttpClient _http;

    public TraeUsageClient(HttpClient? http = null) => _http = http ?? HttpClients.Default;

    public string? LastError { get; private set; }

    /// <summary>把 [start, end] 按本地日切换到新旧两段；任一段为空即为 null。</summary>
    public static (UsageWindow? Legacy, UsageWindow? V2) SplitWindowsByLocalDate(DateTime start, DateTime end)
    {
        var s = start.ToLocalTime();
        var e = end.ToLocalTime();
        var mid = V2SwitchDate;
        if (e < mid) return (new UsageWindow(s, e), null);
        if (s >= mid) return (null, new UsageWindow(s, e));
        return (new UsageWindow(s, mid.AddSeconds(-1)), new UsageWindow(mid, e));
    }

    /// <summary>整段拉取：按切换日分段，旧段走旧接口，新段走新接口，合并返回。</summary>
    public async Task<List<UsageSessionRecord>> FetchAllAsync(
        string token, string? session, DateTime start, DateTime end, int pageSize = 20, int maxPages = 20)
    {
        var result = new List<UsageSessionRecord>();
        var (legacy, v2) = SplitWindowsByLocalDate(start, end);
        if (legacy is { } lw)
            result.AddRange(await FetchLegacyRangeAsync(token, session, lw, pageSize, maxPages));
        if (v2 is { } vw)
            result.AddRange(await FetchV2RangeAsync(token, session, vw));
        return result;
    }

    private async Task<List<UsageSessionRecord>> FetchLegacyRangeAsync(
        string token, string? session, UsageWindow window, int pageSize, int maxPages)
    {
        var items = new List<UsageSessionRecord>();
        long startSec = new DateTimeOffset(window.Start).ToUnixTimeSeconds();
        long endSec = new DateTimeOffset(window.End).ToUnixTimeSeconds();
        int page = 1, total = 1;
        while (page <= maxPages && (items.Count < total || total <= 0))
        {
            var r = await GetUsageSessionsAsync(token, session, startSec, endSec, page, pageSize);
            if (r.Items.Count > 0)
            {
                items.AddRange(r.Items);
                total = r.Total;
            }
            else break;
            if (r.Items.Count < pageSize) break;
            page++;
        }
        return items;
    }

    private async Task<List<UsageSessionRecord>> FetchV2RangeAsync(
        string token, string? session, UsageWindow window)
    {
        var items = new List<UsageSessionRecord>();
        const int pageSize = 20;   // 上游 v2 接口 page_size 上限 20
        const int maxPages = 50;
        for (var day = window.Start.Date; day <= window.End.Date; day = day.AddDays(1))
        {
            var date = day.ToString("yyyy-MM-dd");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (var page = 0; page < maxPages; page++)
            {
                var (pageItems, nextCursor, fullPage) = await GetUsagePrimaryPageAsync(token, session, date, cursor, pageSize);
                foreach (var it in pageItems)
                {
                    if (!seen.Add(it.Id)) continue;   // 跨页重复 primary_aggregation_id 去重
                    items.Add(ToRecord(it, day));
                }
                if (!fullPage) break;
                if (string.IsNullOrEmpty(nextCursor)) break;
                cursor = nextCursor;
            }
        }
        return items;
    }

    /// <summary>拉取一页按会话聚合的用量（旧接口）。</summary>
    public async Task<UsagePageResult> GetUsageSessionsAsync(
        string token, string? session, long startSeconds, long endSeconds, int pageNum, int pageSize = 20)
    {
        var result = new UsagePageResult();
        var body = $"{{\"start_time\":{startSeconds},\"end_time\":{endSeconds},\"page_size\":{pageSize},\"page_num\":{pageNum},\"usage_type\":[7]}}";
        try
        {
            using var req = NewRequest(LegacyPath, token, session, body);
            using var resp = await _http.SendAsync(req);
            var json = await resp.Content.ReadAsStringAsync();
            AppLog.Info("usage", $"query_usage page={pageNum} -> HTTP {(int)resp.StatusCode} len={json.Length}");
            if (string.IsNullOrWhiteSpace(json))
            {
                LastError = $"HTTP {(int)resp.StatusCode} 空响应";
                return result;
            }
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("total", out var totalEl))
            {
                LastError = "响应缺少 total 字段（可能接口失效/风控）";
                return result;
            }
            result.Total = ReadInt(totalEl);

            if (!doc.RootElement.TryGetProperty("user_usage_group_by_sessions", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
            {
                LastError = "响应缺少 user_usage_group_by_sessions 字段";
                return result;
            }
            foreach (var el in arr.EnumerateArray())
                result.Items.Add(ParseSession(el));
            return result;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            AppLog.Error("usage", "query_usage 异常: " + ex.Message);
            return result;
        }
    }

    private async Task<(List<V2Item> Items, string? NextCursor, bool FullPage)> GetUsagePrimaryPageAsync(
        string token, string? session, string date, string? cursor, int pageSize)
    {
        var items = new List<V2Item>();
        var body = new Dictionary<string, object?>
        {
            ["start_date"] = date,
            ["end_date"] = date,
            ["sort_order"] = "desc",
            ["page_size"] = pageSize,
        };
        if (!string.IsNullOrEmpty(cursor)) body["cursor"] = cursor;

        try
        {
            using var req = NewRequest(PrimaryPath, token, session, JsonSerializer.Serialize(body));
            using var resp = await _http.SendAsync(req);
            var json = await resp.Content.ReadAsStringAsync();
            AppLog.Info("usage", $"query_primary date={date} -> HTTP {(int)resp.StatusCode} len={json.Length}");
            if (string.IsNullOrWhiteSpace(json)) return (items, null, false);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var item = ParseV2PrimaryItem(el);
                    if (item != null) items.Add(item);
                }
            }
            var next = doc.RootElement.TryGetProperty("next_cursor", out var nc) &&
                       nc.ValueKind == JsonValueKind.String ? nc.GetString() : null;
            return (items, next, items.Count >= pageSize);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            AppLog.Error("usage", "query_primary 异常: " + ex.Message);
            return (items, null, false);
        }
    }

    /// <summary>资格包过期记录（临期/已过期提醒）。</summary>
    public async Task<List<ExpiredEnt>> GetExpiredEntsAsync(string token, string? session)
    {
        var list = new List<ExpiredEnt>();
        try
        {
            using var req = NewRequest("/trae/api/v2/pay/expired_ents", token, session, "{}");
            using var resp = await _http.SendAsync(req);
            var json = await resp.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(json)) return list;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("expired_ent_list", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var el in arr.EnumerateArray())
            {
                var ent = new ExpiredEnt
                {
                    Name = ReadString(el, "name") ?? "",
                    CreditsLimit = ReadDouble(el, "credits_limit", 0),
                    ExpireTimeMs = ReadLong(el, "expire_time_ms"),
                };
                if (!string.IsNullOrEmpty(ent.Name) || ent.CreditsLimit > 0)
                    list.Add(ent);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            AppLog.Error("usage", "expired_ents 异常: " + ex.Message);
        }
        return list;
    }

    private static HttpRequestMessage NewRequest(string path, string token, string? session, string body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
        req.Headers.TryAddWithoutValidation("Authorization", "Cloud-IDE-JWT " + token);
        if (!string.IsNullOrEmpty(session))
            req.Headers.TryAddWithoutValidation("Cookie", "X-Cloudide-Session=" + session);
        // 官网控制台按 Web 路由校验：浏览器 UA + sec-fetch，且不带 IDE 客户端指纹头
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        req.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/152.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.trae.cn/");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.trae.cn");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return req;
    }

    // ---------- 解析 ----------

    private sealed record V2Item(string Id, double Credits, List<string> Models, long TsMs);

    private static V2Item? ParseV2PrimaryItem(JsonElement el)
    {
        var id = ReadString(el, "primary_aggregation_id") ?? "";
        if (id.Length == 0) return null;
        var credits = ReadDouble(el, "usage_amount", 0);
        var models = new List<string>();
        if (el.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                var name = ReadString(m, "model")?.Trim();
                if (!string.IsNullOrEmpty(name)) models.Add(name);
            }
        }
        var tsMs = ReadLong(el, "last_occurred_at");
        return new V2Item(id, credits, models, tsMs);
    }

    private static UsageSessionRecord ToRecord(V2Item item, DateTime day)
    {
        var modelName = item.Models.Count switch
        {
            1 => item.Models[0],
            > 1 => "多个模型（" + string.Join("、", item.Models) + "）",
            _ => "未知模型",
        };
        return new UsageSessionRecord
        {
            SessionId = item.Id,
            UsageTime = item.TsMs > 0 ? item.TsMs / 1000 : new DateTimeOffset(day).ToUnixTimeSeconds(),
            ModelName = modelName,
            Mode = "",
            UseMaxMode = false,
            CreditsFloat = item.Credits,
            CostMoneyFloat = 0,
            UserInputPreview = "",
            FetchedAt = DateTime.Now,
        };
    }

    private static UsageSessionRecord ParseSession(JsonElement el)
    {
        var rec = new UsageSessionRecord
        {
            SessionId = ReadString(el, "session_id") ?? "",
            UsageTime = ReadLong(el, "usage_time"),
            ModelName = ReadString(el, "model_name") ?? "",
            Mode = ReadString(el, "mode") ?? "",
            UseMaxMode = ReadBool(el, "use_max_mode", false),
            CreditsFloat = ReadDouble(el, "credits_float", ReadDouble(el, "amount_float", 0)),
            CostMoneyFloat = ReadDouble(el, "cost_money_float", 0),
            UserInputPreview = ReadString(el, "user_input_preview") ?? "",
        };
        if (el.TryGetProperty("extra_info", out var extra) && extra.ValueKind == JsonValueKind.Object)
        {
            rec.InputToken = ReadLong(extra, "input_token");
            rec.OutputToken = ReadLong(extra, "output_token");
            rec.CacheReadToken = ReadLong(extra, "cache_read_token");
            rec.CacheWriteToken = ReadLong(extra, "cache_write_token");
        }
        rec.FetchedAt = DateTime.Now;
        return rec;
    }

    private static string? ReadString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long ReadLong(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var l2)) return l2;
        return 0;
    }

    private static double ReadDouble(JsonElement el, string name, double def = 0)
    {
        if (!el.TryGetProperty(name, out var v)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var d2)) return d2;
        return def;
    }

    private static int ReadInt(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var i)) return i;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var i2)) return i2;
        return 0;
    }

    private static bool ReadBool(JsonElement el, string name, bool def)
    {
        if (!el.TryGetProperty(name, out var v)) return def;
        return v.ValueKind == JsonValueKind.True;
    }
}
