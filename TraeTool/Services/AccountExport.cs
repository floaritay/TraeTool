using System.Text.Json;
using TraeTool.Models;

namespace TraeTool.Services;

/// <summary>
/// 账号清单导出：只输出非敏感元数据（名称/分组/UID/启用/会员/剩余积分等），
/// 不含 Token / Session / DeviceId 等凭据。
/// </summary>
public static class AccountExport
{
    /// <summary>把账号列表序列化为 JSON 数组字符串（非敏感字段）。</summary>
    public static string Build(IEnumerable<Account> accounts)
    {
        var rows = accounts.Select(a => new
        {
            id = a.Id,
            name = a.Name,
            group = a.Group,
            uid = a.AccountUid,
            enabled = a.Enabled,
            isMember = a.IsMember,
            studentVerified = a.StudentVerified,
            remainingCredits = a.RemainingCredits,
        }).ToList();
        return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true });
    }
}
