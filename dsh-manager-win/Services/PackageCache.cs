using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DshManager.Services;

/// <summary>
/// dsh 安装包的本地缓存：首次升级某个版本时从 registry 把 tgz 下载到
/// %LOCALAPPDATA%\dsh-manager\pkg-cache\<version>\，之后同版本升级直接命中缓存、
/// 跳过网络下载，用缓存文件在实例里本地安装。
/// 下载优先官方 registry，失败回退国内镜像；下载中至少每 500ms 回调一次进度，
/// 60 秒收不到新字节就判这条连接死了、换下一个源重试（对齐 Node 下载的经验）。
/// </summary>
public static class PackageCache
{
    private const string PackageName = "@deepseek-ai/dsh";

    // 连接超时单独设短（15s）：挂死的连接不能让整个下载干等 10 分钟。
    private static readonly HttpClient Http = new HttpClient(ProxyConfig.Configure(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }))
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    static PackageCache()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("dsh-manager");
    }

    // 版本号白名单：首字符字母数字，其余为字母数字/./+/-（覆盖 semver 与常见预发布/构建标识）。
    // 版本号会被拼进缓存目录路径，其它东西（路径分隔符、..、通配符等）一律拒绝，
    // 防止路径穿越或非法路径落盘。
    private static readonly System.Text.RegularExpressions.Regex VersionPattern =
        new System.Text.RegularExpressions.Regex("^[0-9A-Za-z][0-9A-Za-z.+-]*$");

    /// <summary>版本号是否合法（白名单校验）；空/空白为非法。"latest" 本身合法，但升级流程不给它走缓存。</summary>
    public static bool IsValidVersion(string version) =>
        !string.IsNullOrWhiteSpace(version) && VersionPattern.IsMatch(version.Trim());

    /// <summary>缓存根目录。</summary>
    public static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "dsh-manager", "pkg-cache");

    /// <summary>最终缓存文件路径：&lt;root&gt;\&lt;version&gt;\dsh-&lt;version&gt;.tgz。</summary>
    public static string TarballPath(string version)
    {
        var v = (version ?? "").Trim();
        return Path.Combine(Path.Combine(CacheRoot, v), "dsh-" + v + ".tgz");
    }

    /// <summary>命中判定：文件存在、大小 &gt; 0 且 gzip 头完好才算命中（半截的 .part 不算）。</summary>
    public static bool TryGetCached(string version, out string path)
    {
        path = "";
        try
        {
            if (!IsValidVersion(version)) return false;
            var p = TarballPath(version);
            if (!File.Exists(p) || new FileInfo(p).Length <= 0) return false;
            // 廉价的内容自检：.tgz 一定是 gzip（头两字节 1F 8B）。文件被外部改写/截断到
            // 头都不在了，就当未命中重新下载，而不是等 npm 安装报错后再自愈。
            var head = new byte[2];
            using (var fs = File.OpenRead(p))
            {
                if (fs.Read(head, 0, 2) != 2 || head[0] != 0x1F || head[1] != 0x8B) return false;
            }
            path = p;
            return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 确保 <paramref name="version"/> 的 tgz 在缓存里。
    /// 命中 → 立刻返回 (true, path, "命中本地缓存")，不下载。
    /// 未命中 → 先查 registry 元数据取 dist.tarball（查不到就按规则拼 URL），
    /// 官方源失败回退国内镜像；流式下载到 .part，完成后原子改名为最终文件。
    /// onProgress(已读, 总长) 在下载期间至少每 500ms 回调一次；Content-Length 缺失时总长传 -1。
    /// 下载失败不抛异常，返回 (false, "", 原因)。
    /// </summary>
    public static async Task<(bool Ok, string Path, string Message)> EnsureAsync(
        string version, Action<long, long> onProgress, Action<string> log,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(version))
            return (false, "", "版本号为空，无法缓存");
        var v = version.Trim();
        if (!IsValidVersion(v))
            return (false, "", "版本号非法（只允许字母数字与 . + -），拒绝拼缓存路径：" + version);
        try
        {
            if (TryGetCached(v, out var hit))
            {
                log("本地缓存命中：" + hit);
                return (true, hit, "命中本地缓存");
            }

            var dir = Path.Combine(CacheRoot, v);
            Directory.CreateDirectory(dir);
            var final = TarballPath(v);
            var part = final + ".part";
            try { if (File.Exists(part)) File.Delete(part); } catch { }

            var lastErr = "";
            foreach (var registry in new[] { "https://registry.npmjs.org", InstanceInstaller.NpmMirror })
            {
                var isMirror = registry.Contains("npmmirror", StringComparison.OrdinalIgnoreCase);
                foreach (var url in await ResolveTarballUrlsAsync(registry, v, log))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        log((isMirror ? "从国内镜像下载：" : "从官方源下载：") + url);
                        await DownloadAsync(url, part, onProgress, ct);
                        File.Move(part, final, true);
                        var size = new FileInfo(final).Length;
                        log("下载完成：" + final + "（" + (size / 1048576.0).ToString("0.0") + " MB）");
                        return (true, final, "已下载到本地缓存");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        // 外部 ct 没取消却抛了 OCE：是 Http.Timeout（10 分钟总超时）在
                        // 连接/响应头阶段触发（下载循环内部的超时已在 DownloadAsync 里转成可读文案）。
                        // 这里也给出可读原因，别让空消息的 OCE 落进下面的通用 catch。
                        lastErr = "请求超时或被取消（连接/响应头阶段）";
                        log("这个源失败：" + lastErr);
                        try { if (File.Exists(part)) File.Delete(part); } catch { }
                    }
                    catch (Exception ex)
                    {
                        lastErr = ex.Message;
                        log("这个源失败：" + ex.Message);
                        try { if (File.Exists(part)) File.Delete(part); } catch { }
                    }
                }
            }
            return (false, "", "所有下载源都失败：" + lastErr);
        }
        catch (OperationCanceledException)
        {
            return (false, "", "下载被取消");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    /// <summary>
    /// 取这个版本的 tgz 下载地址候选列表：
    /// 先 GET registry 的包元数据（/…/&lt;version&gt; 的 dist.tarball 字段最稳），
    /// 失败就按 scoped 包的文件名规则拼 URL（@deepseek-ai/dsh → dsh-&lt;version&gt;.tgz）。
    /// </summary>
    private static async Task<System.Collections.Generic.List<string>> ResolveTarballUrlsAsync(
        string registry, string version, Action<string> log)
    {
        var urls = new System.Collections.Generic.List<string>();
        // 元数据 GET 单独包一个短超时（25 秒）：registry 接受连接但不回响应时，
        // 不能让它挂到 Http.Timeout 的 10 分钟才回退——超时即走下面「按规则拼 URL」的兜底。
        // 这个超时只管元数据请求，不影响下载本身的 60 秒停滞检测与 10 分钟总超时。
        using var metaCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            using var resp = await Http.GetAsync(
                registry + "/" + PackageName + "/" + version, HttpCompletionOption.ResponseHeadersRead, metaCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(
                    await resp.Content.ReadAsStreamAsync(metaCts.Token), cancellationToken: metaCts.Token);
                if (doc.RootElement.TryGetProperty("dist", out var dist) &&
                    dist.TryGetProperty("tarball", out var tar) &&
                    !string.IsNullOrWhiteSpace(tar.GetString()))
                {
                    urls.Add(tar.GetString());
                    // 元数据给的是 CDN 地址时，也拼一个 registry 本体的候选，双保险
                    var guessed = registry + "/" + PackageName + "/-/dsh-" + version + ".tgz";
                    if (!urls.Contains(guessed)) urls.Add(guessed);
                    return urls;
                }
            }
            log("取 registry 元数据失败（HTTP " + (int)resp.StatusCode + "），按规则拼下载地址");
        }
        catch (OperationCanceledException)
        {
            log("取 registry 元数据超时（25 秒），按规则拼下载地址");
        }
        catch (Exception ex)
        {
            log("取 registry 元数据出错：" + ex.Message + "，按规则拼下载地址");
        }
        urls.Add(registry + "/" + PackageName + "/-/" + "dsh-" + version + ".tgz");
        return urls;
    }

    /// <summary>流式下载到一个临时文件（.part）。进度回调至少每 500ms 一次。</summary>
    private static async Task DownloadAsync(string url, string part, Action<long, long> onProgress, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new Exception("HTTP " + (int)resp.StatusCode + " " + url);
        var total = resp.Content.Headers.ContentLength ?? -1L;

        await using var fs = new FileStream(part, FileMode.Create, FileAccess.Write,
            FileShare.None, 1 << 16, useAsync: true);
        await using var src = await resp.Content.ReadAsStreamAsync(ct);

        var buf = new byte[81920];
        // 进度单元放数组里好让心跳任务跨线程读（Volatile 不能用于局部变量）
        var gotCell = new long[] { 0 };
        var totalCell = new long[] { total };

        // 心跳：下载循环卡住（服务器慢/连接半死）时也保证上层每 500ms 收到一次回调
        using var tickerCts = new CancellationTokenSource();
        var ticker = Task.Run(async () =>
        {
            while (!tickerCts.IsCancellationRequested)
            {
                try { await Task.Delay(500, tickerCts.Token); } catch { break; }
                try { onProgress?.Invoke(Volatile.Read(ref gotCell[0]), Volatile.Read(ref totalCell[0])); }
                catch { }
            }
        });

        // 卡住检测：60 秒收不到新字节就当这条连接死了，抛给上层换源重试
        using var stall = new CancellationTokenSource();
        stall.CancelAfter(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stall.Token);
        int n;
        try
        {
            while ((n = await src.ReadAsync(buf, 0, buf.Length, linked.Token)) > 0)
            {
                await fs.WriteAsync(buf, 0, n, linked.Token);
                gotCell[0] += n;
                stall.CancelAfter(TimeSpan.FromSeconds(60));
                try { onProgress?.Invoke(gotCell[0], Volatile.Read(ref totalCell[0])); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            // 三种取消各给各的可读文案，别让空消息的 OCE 直接穿进上层的通用 catch：
            // 1) 外部 ct（用户取消）→ 原样抛出，上层统一处理；
            // 2) 停滞令牌触发（60 秒无新字节）→ 明确原因，上层换源重试；
            // 3) 都不是 → Http.Timeout（10 分钟总超时）触发，同样给出可读原因。
            if (ct.IsCancellationRequested) throw;
            if (stall.IsCancellationRequested)
                throw new Exception("下载停滞（60 秒无新字节）：" + url);
            throw new Exception("下载超时（10 分钟总超时未完成）：" + url);
        }
        finally
        {
            tickerCts.Cancel();
            try { await ticker; } catch { }
        }
        if (!ct.IsCancellationRequested && linked.IsCancellationRequested)
            throw new Exception("下载停滞（60 秒无新字节）：" + url);
        if (total > 0 && gotCell[0] < total)
            throw new Exception("下载不完整（" + gotCell[0] + " / " + total + " 字节）");
        try { onProgress?.Invoke(gotCell[0], Volatile.Read(ref totalCell[0])); } catch { }
    }
}
