using System.IO;
using TraeTool.Services.Gateway;
using Xunit;

namespace TraeTool.Tests;

/// <summary>「账号×模型」冷却：同账号同模型冷却、不同模型/账号不受影响、过期失效、可持久化。</summary>
public class ModelCooldownTests
{
    private static string TempPath()
        => Path.Combine(Path.GetTempPath(), "traetool_mc_" + Guid.NewGuid().ToString("N") + ".json");

    private static void WithStore(Action body)
    {
        var path = TempPath();
        ModelCooldown.FilePathOverride = path;
        ModelCooldown.Reset();
        try { body(); }
        finally
        {
            ModelCooldown.Reset();
            ModelCooldown.FilePathOverride = null;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Same_account_model_is_cooling_others_not() => WithStore(() =>
    {
        var now = DateTimeOffset.UtcNow;
        ModelCooldown.Set("a1", "GLM-5.2", now.AddMinutes(5));

        Assert.True(ModelCooldown.IsCooling("a1", "glm-5.2", now));    // 大小写归一
        Assert.False(ModelCooldown.IsCooling("a1", "other-model", now)); // 不同模型不受影响
        Assert.False(ModelCooldown.IsCooling("a2", "glm-5.2", now));     // 不同账号不受影响
    });

    [Fact]
    public void Expired_entry_is_not_cooling() => WithStore(() =>
    {
        var now = DateTimeOffset.UtcNow;
        ModelCooldown.Set("a1", "m", now.AddSeconds(-1));
        Assert.False(ModelCooldown.IsCooling("a1", "m", now));
    });

    [Fact]
    public void Persists_across_cache_reload() => WithStore(() =>
    {
        ModelCooldown.Set("a1", "m", DateTimeOffset.UtcNow.AddMinutes(5));
        ModelCooldown.ClearCacheForTest();   // 丢弃内存缓存，下次从文件重载
        Assert.True(ModelCooldown.IsCooling("a1", "m", DateTimeOffset.UtcNow));
    });
}
