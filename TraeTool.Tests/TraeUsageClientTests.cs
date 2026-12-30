using System.Net;
using System.Net.Http;
using System.Text;
using TraeTool.Services.Usage;
using Xunit;

namespace TraeTool.Tests;

/// <summary>用量双源分段：旧接口回归 + 新接口补回 + 总量对账 + 去重。</summary>
public class TraeUsageClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, string> router) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(router(request), Encoding.UTF8, "application/json"),
            });
    }

    private static TraeUsageClient Client(Func<HttpRequestMessage, string> router)
        => new(new HttpClient(new StubHandler(router)));

    private static DateTime Local(int y, int mo, int d) => new(y, mo, d, 0, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Split_windows_boundaries()
    {
        var mid = Local(2026, 12, 22);

        var (l1, v1) = TraeUsageClient.SplitWindowsByLocalDate(mid.AddDays(-2), mid.AddSeconds(-1));
        Assert.NotNull(l1);
        Assert.Null(v1);

        var (l2, v2) = TraeUsageClient.SplitWindowsByLocalDate(mid, mid.AddDays(1));
        Assert.Null(l2);
        Assert.NotNull(v2);

        var (l3, v3) = TraeUsageClient.SplitWindowsByLocalDate(mid.AddDays(-1), mid.AddDays(1));
        Assert.NotNull(l3);
        Assert.NotNull(v3);
        Assert.Equal(mid.AddSeconds(-1), l3!.End);
        Assert.Equal(mid, v3!.Start);
    }

    [Fact]
    public async Task Legacy_window_unchanged_matches_old_parser()
    {
        const string legacyJson =
            "{\"total\":2,\"user_usage_group_by_sessions\":[" +
            "{\"session_id\":\"s1\",\"usage_time\":1700000100,\"model_name\":\"m1\",\"credits_float\":1.5,\"extra_info\":{\"input_token\":10}}," +
            "{\"session_id\":\"s2\",\"usage_time\":1700000200,\"model_name\":\"m2\",\"credits_float\":2.5}]}";
        var client = Client(req => req.RequestUri!.AbsolutePath.Contains("group_by_session") ? legacyJson : "{}");

        var day = Local(2026, 12, 20);
        long start = new DateTimeOffset(day).ToUnixTimeSeconds();
        long end = new DateTimeOffset(day.AddSeconds(86399)).ToUnixTimeSeconds();

        var control = await client.GetUsageSessionsAsync("t", null, start, end, 1, 20);
        var fetched = await client.FetchAllAsync("t", null, day, day.AddSeconds(86399));

        Assert.Equal(2, control.Items.Count);
        Assert.Equal(control.Items.Count, fetched.Count);
        Assert.Equal(control.Items.Sum(x => x.CreditsFloat), fetched.Sum(x => x.CreditsFloat));
        Assert.Equal(new[] { "s1", "s2" }, fetched.Select(x => x.SessionId).ToArray());
    }

    [Fact]
    public async Task V2_window_recovers_rows_old_path_misses()
    {
        const string legacyEmpty = "{\"total\":0,\"user_usage_group_by_sessions\":[]}";
        const string primary =
            "{\"items\":[" +
            "{\"primary_aggregation_id\":\"a1\",\"usage_amount\":3.0,\"models\":[{\"model\":\"gpt-x\"}],\"last_occurred_at\":1766400000000}," +
            "{\"primary_aggregation_id\":\"a2\",\"usage_amount\":4.5,\"models\":[{\"model\":\"gpt-y\"},{\"model\":\"gpt-z\"}],\"last_occurred_at\":1766400100000}]," +
            "\"next_cursor\":null}";
        var client = Client(req =>
            req.RequestUri!.AbsolutePath.Contains("group_by_session") ? legacyEmpty
            : req.RequestUri.AbsolutePath.Contains("query_user_usage_primary") ? primary
            : "{}");

        var day = Local(2026, 12, 23);
        long startSec = new DateTimeOffset(day).ToUnixTimeSeconds();
        long endSec = new DateTimeOffset(day.AddSeconds(86399)).ToUnixTimeSeconds();

        var oldPath = await client.GetUsageSessionsAsync("t", null, startSec, endSec, 1, 20);
        var fetched = await client.FetchAllAsync("t", null, day, day.AddSeconds(86399));

        Assert.Empty(oldPath.Items);                     // 旧路径对新窗口漏计
        Assert.True(fetched.Count >= 1);                 // 新路径补回
        Assert.Equal(2, fetched.Count);
        Assert.Equal(7.5, fetched.Sum(x => x.CreditsFloat), 9);   // 总量对账
    }

    [Fact]
    public async Task V2_dedupes_repeated_primary_id_across_pages()
    {
        static string Page(int from, int to, string? cursor)
        {
            var sb = new StringBuilder("{\"items\":[");
            for (var i = from; i <= to; i++)
            {
                if (i > from) sb.Append(',');
                sb.Append("{\"primary_aggregation_id\":\"a").Append(i)
                  .Append("\",\"usage_amount\":1.0,\"models\":[{\"model\":\"m\"}],\"last_occurred_at\":1766400000000}");
            }
            sb.Append("],\"next_cursor\":").Append(cursor == null ? "null" : "\"" + cursor + "\"").Append('}');
            return sb.ToString();
        }

        var calls = 0;
        var client = Client(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("group_by_session")) return "{}";
            calls++;
            return calls == 1 ? Page(0, 49, "c1") : Page(49, 98, null);
        });

        var day = Local(2026, 12, 23);
        var fetched = await client.FetchAllAsync("t", null, day, day.AddSeconds(86399));

        // a49 在两页重复，只计一次：50 + 50 - 1 = 99
        Assert.Equal(99, fetched.Count);
        Assert.Equal(99, fetched.Select(x => x.SessionId).Distinct().Count());
    }

    [Fact]
    public async Task V2_continues_paging_when_cursor_present_even_if_page_short()
    {
        static string Page(int from, int count, string? next)
        {
            var sb = new StringBuilder("{\"items\":[");
            for (var i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"primary_aggregation_id\":\"u").Append(from + i)
                  .Append("\",\"usage_amount\":1.0,\"models\":[{\"model\":\"m\"}],\"last_occurred_at\":1766400000000}");
            }
            sb.Append("],\"next_cursor\":").Append(next == null ? "null" : "\"" + next + "\"").Append('}');
            return sb.ToString();
        }

        var calls = 0;
        var client = Client(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("group_by_session")) return "{}";
            calls++;
            return calls == 1 ? Page(0, 18, "c1") : Page(18, 2, null);
        });

        var day = Local(2026, 12, 23);
        var fetched = await client.FetchAllAsync("t", null, day, day.AddSeconds(86399));

        Assert.Equal(20, fetched.Count);   // 本页仅 18 条但仍有 next_cursor → 必须续页
        Assert.Equal(2, calls);
    }
}
