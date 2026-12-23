using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace CursorFade;

/// <summary>GitHub Releases 上的最新版本信息。</summary>
internal sealed class UpdateInfo
{
    public Version Version = new(0, 0, 0);
    public string Tag = string.Empty;
    public string ReleaseUrl = string.Empty;
    public string? AssetName;
    public string? AssetUrl;
    public string? Notes;
    /// <summary>渠道来源：web=网页跳转（不占 API 配额）、api=GitHub API 兜底。</summary>
    public string Source = "api";
}

/// <summary>下载并解压好的待更新程序。</summary>
internal sealed class PreparedUpdate
{
    public string ExePath = string.Empty;
    /// <summary>更新完成后可整目录清理的临时目录（为空则不清理）。</summary>
    public string? CleanupDir;
}

/// <summary>
/// 在线更新：查询 GitHub Releases、下载发布包、通过临时 PowerShell 脚本在旧进程退出后替换 exe 并重启。
/// 只在用户主动点击"检查更新"时访问网络，程序后台不会联网。
/// </summary>
internal static class Updater
{
    private const string Repo = "BJH-CN/CursorFade";
    private const string LatestApiUrl = $"https://api.github.com/repos/{Repo}/releases/latest";

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    public static string ReleasesPageUrl => $"https://github.com/{Repo}/releases";

    /// <summary>最近一次检查失败的说明（成功时清空），供界面展示更准确的提示。</summary>
    public static string LastError { get; private set; } = string.Empty;

    /// <summary>拉取最新 Release；优先走网页跳转（不占 API 配额），失败再走 API 兜底。网络失败返回 null。</summary>
    public static async Task<UpdateInfo?> FetchLatestAsync(CancellationToken ct = default)
    {
        LastError = string.Empty;
        var web = await FetchFromWebAsync(ct);
        if (web != null) return web;
        return await FetchFromApiAsync(ct);
    }

    /// <summary>
    /// 不依赖 GitHub API 的路径：请求 releases/latest 网页取 302 跳转里的 tag，
    /// 再按发布命名规则拼出二进制包地址并用 HEAD 验证；普通网页下载不受“未登录 API 60 次/小时”限制。
    /// </summary>
    private static async Task<UpdateInfo?> FetchFromWebAsync(CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("CursorFade-Updater");
            using var resp = await http.GetAsync($"https://github.com/{Repo}/releases/latest", HttpCompletionOption.ResponseHeadersRead, ct);
            int code = (int)resp.StatusCode;
            if (code < 300 || code >= 400) return null;
            var loc = resp.Headers.Location;
            if (loc == null) return null;

            string locStr = loc.IsAbsoluteUri ? loc.AbsoluteUri : loc.ToString();
            const string marker = "/releases/tag/";
            int idx = locStr.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            string tag = Uri.UnescapeDataString(locStr[(idx + marker.Length)..]);
            int cut = tag.IndexOfAny(new[] { '?', '#', '/' });
            if (cut >= 0) tag = tag[..cut];
            if (!TryParseVersion(tag, out var version)) return null;

            string assetName = $"CursorFade-{tag}-win-x64.zip";
            string assetUrl = $"https://github.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}";

            // 用 HEAD 确认发布包里确实有这个二进制包；不存在则交给 API 兜底按资源列表寻找
            using var verify = CreateHttpClient(TimeSpan.FromSeconds(20));
            verify.DefaultRequestHeaders.UserAgent.ParseAdd("CursorFade-Updater");
            using var headReq = new HttpRequestMessage(HttpMethod.Head, assetUrl);
            using var headResp = await verify.SendAsync(headReq, ct);
            if (!headResp.IsSuccessStatusCode) return null;

            return new UpdateInfo
            {
                Version = version,
                Tag = tag,
                ReleaseUrl = $"https://github.com/{Repo}/releases/tag/{Uri.EscapeDataString(tag)}",
                AssetName = assetName,
                AssetUrl = assetUrl,
                Source = "web",
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task<UpdateInfo?> FetchFromApiAsync(CancellationToken ct)
    {
        try
        {
            using var http = CreateHttpClient(TimeSpan.FromSeconds(15));
            http.DefaultRequestHeaders.UserAgent.ParseAdd("CursorFade-Updater");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await http.GetStringAsync(LatestApiUrl, ct);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out var version))
            {
                LastError = "GitHub 返回的版本信息无法解析";
                return null;
            }

            var info = new UpdateInfo
            {
                Version = version,
                Tag = tag,
                ReleaseUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? ReleasesPageUrl : ReleasesPageUrl,
                Notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null,
                Source = "api",
            };

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                // 优先选二进制发布包（文件名含 win 且不含 src），避免误下载源码包
                string? bestZipName = null, bestZipUrl = null;
                string? fallbackZipName = null, fallbackZipUrl = null;
                string? exeName = null, exeUrl = null;
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    if (name.Length == 0 || url.Length == 0) continue;
                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        bool isSrc = name.Contains("src", StringComparison.OrdinalIgnoreCase);
                        bool hasWin = name.Contains("win", StringComparison.OrdinalIgnoreCase);
                        if (!isSrc && hasWin && bestZipUrl == null) { bestZipName = name; bestZipUrl = url; }
                        else if (!isSrc && fallbackZipUrl == null) { fallbackZipName = name; fallbackZipUrl = url; }
                    }
                    else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exeUrl == null)
                    {
                        exeName = name; exeUrl = url;
                    }
                }
                if (bestZipUrl != null) { info.AssetName = bestZipName; info.AssetUrl = bestZipUrl; }
                else if (fallbackZipUrl != null) { info.AssetName = fallbackZipName; info.AssetUrl = fallbackZipUrl; }
                else if (exeUrl != null) { info.AssetName = exeName; info.AssetUrl = exeUrl; }
            }
            return info;
        }
        catch (HttpRequestException ex)
        {
            LastError = ex.StatusCode == System.Net.HttpStatusCode.Forbidden
                ? "GitHub API 请求次数超限（未登录每小时 60 次），请稍后重试或手动前往 Releases 页面下载"
                : "无法连接 GitHub（可能是网络受限），可稍后重试或手动前往 Releases 页面下载";
            return null;
        }
        catch (TaskCanceledException)
        {
            LastError = "连接 GitHub 超时，可稍后重试或手动前往 Releases 页面下载";
            return null;
        }
        catch (Exception ex)
        {
            LastError = $"检查更新失败：{ex.Message}";
            return null;
        }
    }

    public static bool IsNewer(Version latest, Version current)
    {
        if (latest.Major != current.Major) return latest.Major > current.Major;
        if (latest.Minor != current.Minor) return latest.Minor > current.Minor;
        return latest.Build > current.Build;
    }

    private static bool TryParseVersion(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    /// <summary>下载发布资源并解压，返回解压出的 CursorFade.exe 路径。</summary>
    public static async Task<PreparedUpdate> DownloadAndPrepareAsync(UpdateInfo info, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(info.AssetUrl)) throw new InvalidOperationException("该 Release 没有可用的 zip/exe 资源");
        var root = Path.Combine(Path.GetTempPath(), "CursorFadeUpdate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var assetName = string.IsNullOrEmpty(info.AssetName) ? "download.bin" : Path.GetFileName(info.AssetName);
        var assetPath = Path.Combine(root, assetName);

        using (var http = CreateHttpClient(TimeSpan.FromMinutes(10)))
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("CursorFade-Updater");
            using var resp = await http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = new FileStream(assetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await resp.Content.CopyToAsync(fs, ct);
        }

        if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var extractDir = Path.Combine(root, "extracted");
            ZipFile.ExtractToDirectory(assetPath, extractDir, overwriteFiles: true);
            var exe = Directory.EnumerateFiles(extractDir, "CursorFade.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null) throw new InvalidDataException("更新包中未找到 CursorFade.exe");
            return new PreparedUpdate { ExePath = exe, CleanupDir = root };
        }

        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return new PreparedUpdate { ExePath = assetPath, CleanupDir = root };

        throw new InvalidDataException("不支持的更新包格式：" + assetName);
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
        => new() { Timeout = timeout, DefaultRequestHeaders = { { "Cache-Control", "no-cache" } } };

    /// <summary>
    /// 启动一个隐藏的 PowerShell 脚本：等待当前进程退出 →（可选）覆盖 exe → 启动目标程序。
    /// 用于"重启本程序"和自动更新，避免固定延时与单实例锁竞争。
    /// </summary>
    public static bool LaunchHelper(int oldPid, string newExe, string destExe, bool copy, string? cleanupDir, int waitSeconds = 30)
    {
        try
        {
            var helperDir = Path.Combine(Path.GetTempPath(), "CursorFadeUpdate");
            Directory.CreateDirectory(helperDir);
            var script = Path.Combine(helperDir, $"helper-{Guid.NewGuid():N}.ps1");
            const string content = """
param([int]$OldPid, [string]$NewExe, [string]$DestExe, [int]$DoCopy, [string]$CleanupDir, [int]$WaitSec)
$deadline = (Get-Date).AddSeconds($WaitSec)
while ((Get-Process -Id $OldPid -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {
    Start-Sleep -Milliseconds 200
}
if (Get-Process -Id $OldPid -ErrorAction SilentlyContinue) { exit 0 }
if ($DoCopy -eq 1) {
    $ok = $false
    for ($i = 0; $i -lt 25; $i++) {
        try {
            Copy-Item -LiteralPath $NewExe -Destination $DestExe -Force -ErrorAction Stop
            $ok = $true
            break
        } catch {
            Start-Sleep -Milliseconds 300
        }
    }
    if (-not $ok) {
        Start-Process -FilePath $DestExe
        exit 1
    }
}
Start-Sleep -Milliseconds 300
Start-Process -FilePath $DestExe
if ($CleanupDir -ne "-") {
    Start-Sleep -Milliseconds 1200
    Remove-Item -LiteralPath $CleanupDir -Recurse -Force -ErrorAction SilentlyContinue
}
""";
            File.WriteAllText(script, content, new UTF8Encoding(false));

            var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\" " +
                       $"-OldPid {oldPid} -NewExe \"{newExe}\" -DestExe \"{destExe}\" -DoCopy {(copy ? 1 : 0)} -CleanupDir \"{cleanupDir ?? "-"}\" -WaitSec {waitSeconds}";
            Process.Start(new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = helperDir,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
