using System.Text.Json;
using TraeTool.Models;
using TraeTool.Services;
using Xunit;

namespace TraeTool.Tests;

/// <summary>账号批量导出：只输出非敏感元数据，绝不包含凭据。</summary>
public class AccountExportTests
{
    [Fact]
    public void Exports_only_non_sensitive_metadata()
    {
        var accounts = new[]
        {
            new Account
            {
                Id = "id1", Name = "n1", Group = "分组A", AccountUid = "uid1", Enabled = true,
                IsMember = true, RemainingCredits = 12.5, StudentVerified = true,
                Token = "SECRET_TOKEN", Session = "SECRET_SESSION", DeviceId = "1234567890",
            },
            new Account { Id = "id2", Name = "n2", Token = "OTHER_TOKEN", DeviceId = "abcdef" },
        };

        var json = AccountExport.Build(accounts);

        Assert.Contains("\"n1\"", json);
        Assert.Contains("\"uid1\"", json);
        Assert.Contains("12.5", json);
        Assert.DoesNotContain("SECRET_TOKEN", json);
        Assert.DoesNotContain("SECRET_SESSION", json);
        Assert.DoesNotContain("1234567890", json);
        Assert.DoesNotContain("OTHER_TOKEN", json);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
    }
}
