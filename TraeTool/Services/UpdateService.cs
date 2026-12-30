using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using TraeTool.ViewModels;

namespace TraeTool.Services;

/// <summary>一次可用的更新信息。Sha256 空 = 更新源未提供校验和。</summary>
public sealed record UpdateInfo(string Version, string? Notes, string PackageUrl, string? Sha256 = null);

/// <summary>检查结果：Update 非空=有新版；UpToDate=true=已最新；Error 非空=失败。</summary>
public sealed record UpdateCheck(UpdateInfo? Update, bool UpToDate, string? Error);

/// <summary>
/// 自动更新（更新源可配置）：
///  - GitHub Releases API（…/repos/owner/repo/releases/latest，取 tag_name + .zip 资产）
///  - 普通 version.json：{"version":"1.2.0","url":"https://…/TraeTool-1.2.0.zip","sha256":"…"}
/// 校验：更新源必须提供 SHA256（GitHub 资产 digest / 同名 .sha256 资产 / version.json 字段），
///       下载后比对不通过即拒绝安装；缺失校验和同样拒绝安装。
/// 安装 = 下载解压到暂存区 → 写一个等待本进程退出的 bat（xcopy 覆盖后重启）→ 退出。
/// </summary>
public static class UpdateService
{
    /// <summary>
    /// 内置默认更新源（留空 UpdateFeedUrl 时使用）。
    /// 指向本仓库 GitHub Releases；发布新版本时打 tag + 上传 zip 资产即可被客户端检测到。
    /// </summary>
    public const string DefaultFeedUrl = "https://api.github.com/repos/floaritay/TraeTool/releases/latest";

    private static HttpClient Http => HttpClients.Default;

    public static Version CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);

    public static string CurrentVersionText
    {
        get
        {
            var v = CurrentVersion;
            return v.Revision > 0 ? $"v{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
                 : v.Build > 0 ? $"v{v.Major}.{v.Minor}.{v.Build}"
                 : $"v{v.Major}.{v.Minor}";
        }
    }

    public static async Task<UpdateCheck> CheckAsync(string? feedUrl)
    {
        // 用户未配置 → 用内置默认源（开源发布后 DefaultFeedUrl 生效，URL 永久免填）
        if (string.IsNullOrWhiteSpace(feedUrl)) feedUrl = DefaultFeedUrl;
        if (string.IsNullOrWhiteSpace(feedUrl))
            return new UpdateCheck(null, false, "未配置更新源（项目尚未内置默认源；可填写 GitHub Releases API 或 version.json 地址）");
        try
        {
            string version;
            string? notes = null;
            string? url;
            string? sha256 = null;
            if (feedUrl.Contains("api.github.com/repos", StringComparison.OrdinalIgnoreCase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, feedUrl.Trim());
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                req.Headers.TryAddWithoutValidation("User-Agent", "TraeTool");
                using var resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                    return new UpdateCheck(null, false, $"更新源返回 HTTP {(int)resp.StatusCode}");
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                version = (root.TryGetProperty("tag_name", out var t) ? t.GetString() : "")?.TrimStart('v', 'V') ?? "";
                if (root.TryGetProperty("body", out var b)) notes = b.GetString();
                url = null;
                var zips = new List<(string Name, string Url, string? Digest)>();
                var shaAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        var assetUrl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            // GitHub 资产摘要（形如 "sha256:<hex>"）
                            string? digest = null;
                            if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
                                digest = NormalizeHash(d.GetString());
                            if (assetUrl != null) zips.Add((name, assetUrl, digest));
                        }
                        else if (name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) && assetUrl != null)
                        {
                            // 同名 .sha256 资产，键为对应 zip 的文件名
                            shaAssets[name[..^".sha256".Length]] = assetUrl;
                        }
                    }
                }
                // 同一 release 可能同时挂「目录包」与「单文件包」：优先单文件包（真正的单 exe 分发）。
                // 下载地址与校验和必须来自同一个包，混用两个包的摘要会永久校验失败。
                var chosen = SelectPackage(zips, shaAssets);
                url = chosen.Url;
                sha256 = chosen.Digest;
                if (string.IsNullOrEmpty(url))
                    return new UpdateCheck(null, false, "更新源里没有 .zip 安装包资产");
                if (sha256 == null && shaAssets.TryGetValue(chosen.Name, out var shaAsset))
                {
                    try { sha256 = NormalizeHash(await Http.GetStringAsync(shaAsset)); }
                    catch (Exception ex) { AppLog.Error("update", "读取 .sha256 资产失败: " + ex.Message); }
                }
            }
            else
            {
                var json = await Http.GetStringAsync(feedUrl.Trim());
                using var doc = JsonDocument.Parse(json);
                version = doc.RootElement.GetProperty("version").GetString() ?? "";
                url = doc.RootElement.GetProperty("url").GetString();
                if (doc.RootElement.TryGetProperty("notes", out var n)) notes = n.GetString();
                if (doc.RootElement.TryGetProperty("sha256", out var s)) sha256 = NormalizeHash(s.GetString());
                if (string.IsNullOrEmpty(url))
                    return new UpdateCheck(null, false, "version.json 缺少 url 字段");
            }

            if (!Version.TryParse(version, out var ver))
                return new UpdateCheck(null, false, $"无法解析版本号：{version}");
            if (ver <= CurrentVersion)
                return new UpdateCheck(null, true, null);
            return new UpdateCheck(new UpdateInfo(version, notes, url!, sha256), false, null);
        }
        catch (Exception ex)
        {
            return new UpdateCheck(null, false, "检查更新失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 从一组 zip 资产中挑选安装包：优先 `*-singlefile.zip`，其次其它。同优先级内先取带校验和
    /// （资产自带 digest 或存在同名 .sha256 资产）的；都没有校验和时退回该优先级第一个。
    /// 下载地址与校验和必须来自同一个包，故只返回同一资产的 Name/Url/Digest。
    /// </summary>
    public static (string Name, string Url, string? Digest) SelectPackage(
        IEnumerable<(string Name, string Url, string? Digest)> zips,
        IReadOnlyDictionary<string, string> shaAssets)
    {
        bool SingleFile(string name) => name.EndsWith("-singlefile.zip", StringComparison.OrdinalIgnoreCase);
        bool HasChecksum((string Name, string Url, string? Digest) z) => z.Digest != null || shaAssets.ContainsKey(z.Name);

        var list = zips.ToList();
        var preferred = list.Where(z => SingleFile(z.Name)).ToList();
        var rest = list.Where(z => !SingleFile(z.Name)).ToList();

        var p = preferred.FirstOrDefault(HasChecksum);
        if (p.Url != null) return p;
        var r = rest.FirstOrDefault(HasChecksum);
        if (r.Url != null) return r;
        var pf = preferred.FirstOrDefault();
        if (pf.Url != null) return pf;
        return rest.FirstOrDefault();
    }

    /// <summary>下载并解压到暂存区；返回 staging 目录或错误文本。更新源给出校验和时强制比对。</summary>
    public static async Task<(string? Staging, string? Error)> DownloadAndStageAsync(
        UpdateInfo info, IProgress<string>? progress = null)
    {
        try
        {
            var root = Path.Combine(Paths.Root, "update");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            Directory.CreateDirectory(root);
            var zip = Path.Combine(root, "pkg.zip");

            progress?.Report("下载更新包…");
            var bytes = await Http.GetByteArrayAsync(info.PackageUrl);
            if (bytes.Length < 1024) return (null, "更新包异常（过小）");

            if (string.IsNullOrEmpty(info.Sha256))
            {
                AppLog.Error("update", "更新源未提供 SHA256，拒绝安装");
                return (null, "更新源未提供 SHA256 校验和，已拒绝安装（请改用提供校验和的更新源）");
            }

            progress?.Report("校验更新包完整性…");
            var actual = Sha256Hex(bytes);
            if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Error("update", $"更新包 SHA256 不匹配：期望 {info.Sha256}，实际 {actual}");
                return (null, "更新包完整性校验失败（SHA256 不匹配），已拒绝安装");
            }
            AppLog.Info("update", "更新包 SHA256 校验通过");

            await File.WriteAllBytesAsync(zip, bytes);

            progress?.Report("解压中…");
            var staging = Path.Combine(root, "staging");
            ZipFile.ExtractToDirectory(zip, staging);

            // 常见 zip 外包一层文件夹 → 下钻
            var entries = Directory.GetFileSystemEntries(staging);
            if (entries.Length == 1 && Directory.Exists(entries[0])) staging = entries[0];

            if (!File.Exists(Path.Combine(staging, "TraeTool.exe")))
                return (null, "更新包中未找到 TraeTool.exe");
            return (staging, null);
        }
        catch (Exception ex)
        {
            return (null, "下载/解压失败：" + ex.Message);
        }
    }

    /// <summary>版本比较：candidate 是否高于 current（解析失败返回 false）。</summary>
    public static bool IsNewerVersion(string candidate, Version current)
        => Version.TryParse(candidate?.Trim().TrimStart('v', 'V'), out var v) && v > current;

    /// <summary>字节流 SHA256（小写十六进制）。</summary>
    public static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>归一化校验和写法：取 sha256sum 文本首段，剥离 "sha256:" 前缀，转小写。</summary>
    public static string? NormalizeHash(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var token = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        if (token.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            token = token["sha256:".Length..];
        token = token.Trim().ToLowerInvariant();
        return token.Length == 64 && token.All(IsHex) ? token : null;
    }

    private static bool IsHex(char c)
        => c is >= '0' and <= '9' or >= 'a' and <= 'f';

    /// <summary>
    /// 写入「等本进程退出」的 bat 段（含 :wait/:run 标签，ASCII）：
    /// 按 PID + 映像名探测，PID 被其他进程复用时不误判为本进程仍存活；
    /// 命中计数到 300 次（约 5 分钟）后强制继续，避免无限等待。
    /// 映像名含 bat 无法安全书写的字符时退化为仅按 PID 探测。
    /// </summary>
    private static void AppendWaitForExit(StringBuilder sb, int pid, string exePath)
    {
        var exeName = Path.GetFileName(exePath);
        var canMatchImage = exeName.Length > 0 &&
            exeName.All(c => char.IsLetterOrDigit(c) || " ._-()[]".IndexOf(c) >= 0);
        sb.AppendLine(":wait");
        if (canMatchImage)
            sb.AppendLine(
                $"tasklist /FI \"PID eq {pid}\" /FI \"IMAGENAME eq {exeName}\" 2>nul | find /I \"{exeName}\" >nul");
        else
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul");
        sb.AppendLine("if errorlevel 1 goto run");
        sb.AppendLine("set /a n+=1");
        sb.AppendLine("if %n% geq 300 goto run");
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("goto wait");
        sb.AppendLine(":run");
    }

    /// <summary>
    /// 暂存目录是否是单文件包：根目录没有任何 .dll、也没有 runtimes 目录。
    /// 目录模式包根目录带大量程序集 dll，可据此区分；用于决定安装时是否清理旧目录残留的程序文件。
    /// </summary>
    public static bool IsSingleFilePackage(string stagingDir)
    {
        if (!File.Exists(Path.Combine(stagingDir, "TraeTool.exe"))) return false;
        if (Directory.GetFiles(stagingDir, "*.dll").Length > 0) return false;
        if (Directory.Exists(Path.Combine(stagingDir, "runtimes"))) return false;
        return true;
    }

    /// <summary>
    /// 生成安装脚本：等本进程退出 → xcopy 覆盖 →（可选）清理旧目录残留 → 启动新版本 → 自删。
    /// cleanStale=true 用于把旧「目录模式」安装升级为「单文件」：单个 exe 不依赖旁路 dll，
    /// 覆盖后清掉旧 dll/runtimes，避免新进程按旧探测路径加载到过期程序集；只在 xcopy 成功后才清，
    /// 失败则保留旧版本可回退。脚本必须纯 ASCII（避免 CN locale 下编码损坏）。
    /// </summary>
    public static string BuildApplyScript(int pid, string exePath, string stagingDir, string appDir, bool cleanStale)
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal");
        AppendWaitForExit(sb, pid, exePath);
        sb.AppendLine($"set \"STG={stagingDir}\"");
        sb.AppendLine($"set \"APP={appDir}\"");
        sb.AppendLine("xcopy /s /e /y \"%STG%\\*\" \"%APP%\\\" >nul");
        sb.AppendLine("if errorlevel 1 goto installfailed");
        if (cleanStale)
        {
            sb.AppendLine("del /q \"%APP%\\*.dll\" 2>nul");
            sb.AppendLine("del /q \"%APP%\\*.pdb\" 2>nul");
            sb.AppendLine("del /q \"%APP%\\TraeTool.deps.json\" 2>nul");
            sb.AppendLine("del /q \"%APP%\\TraeTool.runtimeconfig.json\" 2>nul");
            sb.AppendLine("if exist \"%APP%\\runtimes\" rmdir /s /q \"%APP%\\runtimes\"");
        }
        sb.AppendLine($"start \"\" \"{exePath}\"");
        sb.AppendLine("goto installdone");
        sb.AppendLine(":installfailed");
        sb.AppendLine($"start \"\" \"{exePath}\" --update-failed");
        sb.AppendLine(":installdone");
        sb.AppendLine("endlocal");
        sb.AppendLine("del \"%~f0\"");
        return sb.ToString();
    }

    /// <summary>
    /// 写等待脚本并重启安装：bat 等本进程退出 → xcopy 覆盖 → 启动新版本 → 自删。
    /// 必须经 AppServices.ForceExit 退出（CloseToTray 开着时 OnClosing 会拦截普通 Close）。
    /// 返回 false = 目标目录不可写（多为装在 Program Files 且未提权），未退出、未安装。
    /// 覆盖失败时脚本仍拉起旧版本并带 --update-failed，由应用下次启动提示。
    /// </summary>
    public static bool ApplyAndRestart(string stagingDir)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位当前 exe");
        var appDir = Path.GetDirectoryName(exe)!;
        if (!IsDirectoryWritable(appDir))
        {
            AppLog.Error("update", $"目标目录不可写，已取消安装：{appDir}");
            return false;
        }
        var pid = Environment.ProcessId;
        var bat = Path.Combine(Path.GetTempPath(), $"traetool_update_{pid}.bat");
        // 单文件包安装时清理旧目录模式残留的程序文件（覆盖成功后才清，见 BuildApplyScript）
        var cleanStale = IsSingleFilePackage(stagingDir);
        File.WriteAllText(bat, BuildApplyScript(pid, exe, stagingDir, appDir, cleanStale), Encoding.ASCII);

        AppLog.Info("update", $"安装脚本已写入 {pid}→{appDir}{(!cleanStale ? "" : "（单文件包，覆盖后清理旧程序文件）")}，准备退出安装");
        ViewModels.AppServices.ForceExit = true;
        Process.Start(new ProcessStartInfo(bat) { UseShellExecute = true });
        System.Windows.Application.Current?.Shutdown();
        return true;
    }

    /// <summary>目标目录是否可写（在目录内试建后删一个探针文件）。</summary>
    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".traetool_write_probe");
            using (new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 原地重启（无文件覆盖）：等待本进程退出 → 重新启动 → 自删脚本。
    /// 导入备份等“改完需重启生效”的场景用。
    /// </summary>
    public static void RestartApp()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位当前 exe");
        var pid = Environment.ProcessId;
        var bat = Path.Combine(Path.GetTempPath(), $"traetool_restart_{pid}.bat");

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal");
        AppendWaitForExit(sb, pid, exe);
        sb.AppendLine($"start \"\" \"{exe}\"");
        sb.AppendLine("endlocal");
        sb.AppendLine("del \"%~f0\"");
        File.WriteAllText(bat, sb.ToString(), Encoding.ASCII);

        AppLog.Info("update", "写入重启脚本 pid=" + pid);
        ViewModels.AppServices.ForceExit = true;
        Process.Start(new ProcessStartInfo(bat) { UseShellExecute = true });
        System.Windows.Application.Current?.Shutdown();
    }
}
