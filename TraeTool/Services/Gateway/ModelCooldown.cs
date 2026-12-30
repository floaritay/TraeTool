using System.IO;
using System.Text.Json;

namespace TraeTool.Services.Gateway;

/// <summary>
/// 「账号 × 模型」维度的短时冷却（用于 429 限流）：同一账号在同一模型上冷却时，
/// 换用其他模型不受影响。持久化到 data/model_cooldowns.json，跨进程重启保留。
/// key = accountId|model（模型名小写去空白），value = 解冻时刻（unix 毫秒）。
/// </summary>
public static class ModelCooldown
{
    private static readonly object Gate = new();
    private static Dictionary<string, long>? _map;
    private static bool _loaded;

    /// <summary>测试可覆盖的存储路径；为空时用 data/model_cooldowns.json。</summary>
    public static string? FilePathOverride { get; set; }

    private static string FilePath => FilePathOverride ?? Path.Combine(Paths.DataDir, "model_cooldowns.json");

    private static string Key(string accountId, string model)
        => accountId + "|" + (model ?? "").Trim().ToLowerInvariant();

    /// <summary>该账号在该模型上是否仍在冷却。</summary>
    public static bool IsCooling(string accountId, string model, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(accountId)) return false;
        var key = Key(accountId, model);
        lock (Gate)
        {
            var map = Load();
            if (!map.TryGetValue(key, out var untilMs)) return false;
            if (untilMs > now.ToUnixTimeMilliseconds()) return true;
            map.Remove(key);
            Save(map);
            return false;
        }
    }

    /// <summary>把账号×模型冷却到指定时刻。</summary>
    public static void Set(string accountId, string model, DateTimeOffset until)
    {
        if (string.IsNullOrEmpty(accountId)) return;
        lock (Gate)
        {
            var map = Load();
            map[Key(accountId, model)] = until.ToUnixTimeMilliseconds();
            Save(map);
        }
    }

    /// <summary>清空内存与落盘（测试/重置用）。</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _map = new Dictionary<string, long>(StringComparer.Ordinal);
            _loaded = true;
            try { if (File.Exists(FilePath)) File.Delete(FilePath); }
            catch { /* 删除失败忽略 */ }
        }
    }

    /// <summary>丢弃内存缓存，下次读取重新从文件加载（测试持久化用）。</summary>
    public static void ClearCacheForTest()
    {
        lock (Gate)
        {
            _map = null;
            _loaded = false;
        }
    }

    private static Dictionary<string, long> Load()
    {
        if (_loaded && _map != null) return _map;
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FilePath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(FilePath));
                if (parsed != null) map = new Dictionary<string, long>(parsed, StringComparer.Ordinal);
            }
        }
        catch { /* 损坏视为空 */ }
        _map = map;
        _loaded = true;
        return map;
    }

    private static void Save(Dictionary<string, long> map)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(map));
        }
        catch { /* 持久化失败不影响内存冷却 */ }
    }
}
