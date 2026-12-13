using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DshManager.Services;

/// <summary>
/// 新建实例 = 在指定目录里装一份 @deepseek-ai/dsh（用系统 node/npm），然后登记到 instances.json。
/// Windows 上没有 Linux 那套「自带 node 的便携实例」约定，这里直接用系统 node：
/// 更简单，也跟本机现有安装一致（现在跑的就是 C:\Program Files\nodejs\node.exe）。
/// </summary>
public static class InstanceInstaller
{
    public static string FindNpm()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            var dir = part.Trim();
            var cmd = Path.Combine(dir, "npm.cmd");
            if (File.Exists(cmd)) return cmd;
        }
        return "";
    }

    public static string FindNode()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            var exe = Path.Combine(part.Trim(), "node.exe");
            if (File.Exists(exe)) return exe;
        }
        return "";
    }

    /// <summary>
    /// 在 dir 里安装 dsh。version 为空或 "latest" 就装最新版。
    /// 返回 (ok, 说明)。log 会收到 npm 的实时输出（用来显示在对话框里）。
    /// localTarball 非空且文件存在时：跳过从 registry 拉包，直接用本地 tgz 安装
    /// （npm install "&lt;tarball&gt;" --prefix dir），依赖解析仍走 registry。
    /// </summary>
    public static async Task<(bool Ok, string Message)> InstallAsync(
        string dir, string version, Action<string> log, int port,
        string nodeVersion = VersionCatalog.SystemNode, string localTarball = null)
    {
        var npm = FindNpm();
        if (string.IsNullOrWhiteSpace(dir)) return (false, "没有指定安装目录");
        if (string.IsNullOrEmpty(npm))
        {
            // 干净系统没有 Node：先下载便携 Node，用实例自带的 npm
            log("系统里没有 npm，先安装便携 Node …");
            var (nok0, nmsg0) = await VersionCatalog.InstallPortableNodeAsync(dir, "latest", log);
            if (!nok0) return (false, "没有 npm，且便携 Node 安装失败：" + nmsg0);
            npm = Path.Combine(dir, "node", "npm.cmd");
            if (!File.Exists(npm)) return (false, "便携 Node 里找不到 npm.cmd：" + npm);
        }
        var spec = string.IsNullOrWhiteSpace(version) || version == "latest"
            ? "@deepseek-ai/dsh@latest"
            : "@deepseek-ai/dsh@" + version.Trim();
        var useLocal = !string.IsNullOrWhiteSpace(localTarball) && File.Exists(localTarball);
        if (useLocal)
        {
            // 本地包缓存命中（或刚下载好）：npm 不用再从 registry 拉这个包本体
            log("使用本地安装包：" + localTarball);
            spec = localTarball;
        }

        try
        {
            Directory.CreateDirectory(dir);
            // 便携 Node：选了具体版本就真下载到 <dir>\node\（对齐 Linux 的实例自带 node）
            var (nok, nmsg) = await VersionCatalog.InstallPortableNodeAsync(dir, nodeVersion, log);
            if (!nok) return (false, nmsg);
            if (!string.IsNullOrEmpty(nodeVersion) && nodeVersion != VersionCatalog.SystemNode)
                log(nmsg);
            log("目录：" + dir);
            log("命令：npm install " + spec + " --prefix …");
            var psi = new ProcessStartInfo(npm)
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = dir,
            };
            psi.ArgumentList.Add("install");
            psi.ArgumentList.Add(spec);
            psi.ArgumentList.Add("--prefix");
            psi.ArgumentList.Add(dir);
            psi.ArgumentList.Add("--no-audit");
            psi.ArgumentList.Add("--no-fund");
            psi.ArgumentList.Add("--loglevel=error");
            // 实例自带了便携 Node 时，npm 也用它的（PATH 前置，npm.cmd 会调 node）
            var instNodeDir = Path.Combine(dir, "node");
            if (File.Exists(Path.Combine(instNodeDir, "node.exe")))
                psi.Environment["PATH"] = instNodeDir + ";" +
                    (Environment.GetEnvironmentVariable("PATH") ?? "");

            ProxyConfig.ApplyTo(psi);
            var proc = new Process { StartInfo = psi };
            var buffer = new StringBuilder();
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) { lock (buffer) buffer.AppendLine(e.Data); log(e.Data); } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (buffer) buffer.AppendLine(e.Data); log(e.Data); } };
            if (!proc.Start()) return (false, "npm 没有启动起来");
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(10));
            // 心跳：npm 拉依赖/装包时可能长时间一个字都不吐（--loglevel=error 尤其安静），
            // 上层界面靠这条日志确认「还活着」，而不是静止在某个阶段不动。
            using var hbCts = new System.Threading.CancellationTokenSource();
            var sw = Stopwatch.StartNew();
            var heartbeat = Task.Run(async () =>
            {
                while (!hbCts.IsCancellationRequested && !proc.HasExited)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(15), hbCts.Token); } catch { break; }
                    if (proc.HasExited) break;
                    try { log("[dsh-manager] 安装中… 已等待 " + (int)sw.Elapsed.TotalSeconds + "s"); } catch { }
                }
            });
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { }
                return (false, "安装超过 10 分钟，已中止");
            }
            finally
            {
                hbCts.Cancel();
                // 等心跳任务真正结束，再让 using 作用域的 hbCts 在方法收尾时释放：
                // 否则有窄窗口——循环在 Dispose 之后读 IsCancellationRequested 会抛 ObjectDisposedException。
                try { await heartbeat; } catch { }
            }
            if (proc.ExitCode != 0)
                return (false, "npm 退出码 " + proc.ExitCode + "：" + LastLines(buffer.ToString(), 3));

            var entry = Path.Combine(dir, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
            if (!File.Exists(entry)) return (false, "装完了但找不到 bin.js（目录结构变了？）");
            log("完成：" + entry);

            SeedIsolatedHome(dir, log);
            var versionText = ReadVersion(Path.Combine(dir, "node_modules", "@deepseek-ai", "dsh", "package.json"));
            var id = "own@" + DshDiscovery.StableHash(dir);
            InstanceRegistry.Add(new RegistryEntry
            {
                Id = id,
                Label = new DirectoryInfo(dir).Name,
                Dir = dir,
                Port = port,
                DshVersion = versionText,
                NodeVersion = nodeVersion ?? "",
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            });
            return (true, "已创建实例 " + new DirectoryInfo(dir).Name + "（dsh " + versionText + "）");
        }
        catch (Exception ex)
        {
            return (false, "安装失败：" + ex.Message);
        }
    }

    public const string SourceRepo = "https://github.com/deepseek-ai/deepseek-harness.git";
    public const string PnpmVersion = "11.28.5";
    /// <summary>国内 npm 镜像（官方源失败时自动切换）。</summary>
    public const string NpmMirror = "https://registry.npmmirror.com";
    /// <summary>官方仓库的国内镜像（GitHub 克隆失败时自动切换）。</summary>
    public const string GitMirrorRepo = "https://gitee.com/mirrors/deepseek-harness.git";

    /// <summary>源码实例的入口（repo 里的 CLI，用 tsx 直接跑 TS）。</summary>
    public static string SourceEntry(string dir) =>
        Path.Combine(dir, "app", "apps", "cli", "src", "bin.ts");

    /// <summary>
    /// 从官方仓库克隆一份**全新**实例：git clone → 装 pnpm 到实例目录 → pnpm install → pnpm run build。
    /// 全程只用实例目录里的 portable Node，不碰系统的 npm/pnpm 全局状态。
    /// </summary>
    /// <summary>
    /// 判断 app 目录是不是一份**可用**的源码检出：.git/HEAD 存在，且工作区里有 package.json。
    /// （中断的 git clone 会留下只有 objects/ 的 .git，光看 .git 存在会误判。）
    /// </summary>
    // 同一个目录只允许一次安装在跑：两次并发会互相删目录（一次把另一次的 app 清掉，
    // 另一边就变成「在空目录里 pnpm install」→ ERR_PNPM_NO_PKG_MANIFEST）。
    private static readonly HashSet<string> ActiveDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly object ActiveGate = new object();

    private static bool TryEnter(string dir)
    {
        lock (ActiveGate)
        {
            return ActiveDirs.Add(Path.GetFullPath(dir));
        }
    }

    private static void Exit(string dir)
    {
        lock (ActiveGate)
        {
            try { ActiveDirs.Remove(Path.GetFullPath(dir)); } catch { }
        }
    }

    /// <summary>
    /// 删除实例自己的子目录（app / tools / node 等）。
    /// 常见失败原因：上一次的 git.exe / node 进程还捏着句柄（Windows 下会拒绝删除），
    /// 或者 .git/objects 里有只读文件。这里做三件事：清只读 → 重试三次 → 还删不掉就改名挪开，
    /// 绝不让「目的路径已存在且不为空」把 clone 挡死。
    /// </summary>
    /// <summary>
    /// pnpm/npm 的代理参数：只设 HTTP(S)_PROXY 环境变量在 pnpm 上不保险（实测仍会直连），
    /// 必须显式给 --config.proxy / --config.https-proxy；顺便把重试次数放宽。
    /// </summary>
    private static void AddPnpmNetworkArgs(System.Collections.Generic.List<string> args, Action<string> log,
        bool npmStyle = false)
    {
        var proxy = ProxyConfig.Current;
        args.Add("--fetch-retries=5");
        args.Add("--fetch-timeout=120000");
        if (proxy != null)
        {
            // npm 和 pnpm 的参数名不一样：npm 是 --proxy/--https-proxy，
            // pnpm 要写成 --config.xxx（写成 --config.https-proxy 给 npm 会被当成未知参数直接失败）。
            args.Add((npmStyle ? "--proxy=" : "--config.proxy=") + proxy);
            args.Add((npmStyle ? "--https-proxy=" : "--config.https-proxy=") + proxy);
        }
        log("网络策略：" + ProxyConfig.Describe());
    }

    private static void TryDelete(string path, Action<string> log)
    {
        for (var i = 0; Directory.Exists(path) && i < 3; i++)
        {
            try
            {
                ClearReadOnly(path);
                Directory.Delete(path, true);
            }
            catch (Exception ex)
            {
                log("清理 " + path + " 失败（第 " + (i + 1) + " 次）：" + ex.Message);
                System.Threading.Thread.Sleep(400);
            }
        }
        if (!Directory.Exists(path)) return;
        try
        {
            var aside = path + ".old-" + DateTime.Now.ToString("HHmmss");
            Directory.Move(path, aside);
            log("目录被占用，已挪到：" + aside);
            try { Directory.Delete(aside, true); } catch { }
        }
        catch (Exception ex)
        {
            log("目录挪走也失败：" + ex.Message);
        }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attr = File.GetAttributes(file);
                    if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool IsUsableCheckout(string app)
    {
        try
        {
            if (!File.Exists(Path.Combine(app, ".git", "HEAD"))) return false;
            if (!File.Exists(Path.Combine(app, "package.json"))) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Ok, string Message)> InstallSourceAsync(
        string dir, string nodeVersion, Action<string> log, int port, string gitRef = "master",
        bool flatNodeModules = false)
    {
        if (!TryEnter(dir))
            return (false, "这个目录已经有一次安装在跑，等它结束再试（别同时点两次创建）");
        try
        {
            Directory.CreateDirectory(dir);
            var (nok, nmsg) = await VersionCatalog.InstallPortableNodeAsync(dir, nodeVersion, log);
            if (!nok) return (false, nmsg);
            var node = Path.Combine(dir, "node", "node.exe");
            var npm = Path.Combine(dir, "node", "npm.cmd");
            if (!File.Exists(node)) return (false, "实例里没有 node.exe（请选择具体 Node 版本，源码实例必须自带 Node）");

            var app = Path.Combine(dir, "app");
            // 「有 .git 就算克隆好了」是错的：克隆被中断时会留下一个只有 objects/ 的空 .git，
            // 下次重试就跳过 clone，直接在空目录里 pnpm install → ERR_PNPM_NO_PKG_MANIFEST。
            // 这里要求「.git 完整 + 工作区里有 package.json」，缺一个就当没克隆过、删掉重来。
            if (Directory.Exists(app) && !IsUsableCheckout(app))
            {
                log("检测到上次没克隆完整（缺 package.json 或 .git 不完整），清理后重新克隆：" + app);
                TryDelete(app, log);
            }

            var tools = Path.Combine(dir, "tools");
            var pnpmCjs = Path.Combine(tools, "node_modules", "pnpm", "bin", "pnpm.cjs");

            async Task<bool> EnsurePnpmAsync()
            {
                if (File.Exists(pnpmCjs)) return true;
                if (Directory.Exists(tools) && !File.Exists(pnpmCjs))
                {
                    log("实例里的 pnpm 不完整，清理后重新安装：" + tools);
                    TryDelete(tools, log);
                }
                log("在实例目录里装 pnpm " + PnpmVersion + "（不装全局）…");
                var pargs = new System.Collections.Generic.List<string>
                {
                    "install", "pnpm@" + PnpmVersion, "--prefix", tools,
                    "--no-audit", "--no-fund", "--loglevel=error",
                };
                AddPnpmNetworkArgs(pargs, log, npmStyle: true);
                var (pok, pmsg) = await RunAsync(npm, pargs.ToArray(), dir, log, TimeSpan.FromMinutes(20), node);
                if (!pok)
                {
                    log("pnpm 安装失败（" + pmsg + "），改用国内镜像重试 …");
                    pargs.Add("--registry=" + NpmMirror);
                    (pok, pmsg) = await RunAsync(npm, pargs.ToArray(), dir, log, TimeSpan.FromMinutes(20), node);
                }
                if (!pok) { log("pnpm 安装失败：" + pmsg); return false; }
                if (!File.Exists(pnpmCjs)) { log("pnpm 没装上：" + pnpmCjs); return false; }
                return true;
            }

            log("网络策略：" + ProxyConfig.Describe());

            async Task<bool> EnsureCheckoutAsync(string reference)
            {
                if (IsUsableCheckout(app))
                {
                    log("仓库已存在且完整，跳过 clone：" + app);
                    return true;
                }
                TryDelete(app, log);
                log("克隆官方仓库：" + SourceRepo);
                log("使用仓库版本：" + reference);

                // 走代理时 git 偶尔会报 `fatal: expected 'packfile'`（HTTP/2 + 代理的经典组合问题），
                // 强制 HTTP/1.1 并重试 3 次；每次失败都清干净再试。
                var okClone = false;
                var msgClone = "";
                for (var attempt = 1; attempt <= 3 && !okClone; attempt++)
                {
                    if (attempt > 1)
                    {
                        log("clone 失败（" + msgClone + "），第 " + attempt + " 次重试 …");
                        TryDelete(app, log);
                        await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
                    }
                    var args = new System.Collections.Generic.List<string>
                    {
                        "-c", "http.version=HTTP/1.1",
                        "clone", "--depth", "1", "--branch", reference, SourceRepo, app,
                    };
                    var (aok, amsg) = await RunAsync("git", args.ToArray(), dir, log, TimeSpan.FromMinutes(30));
                    okClone = aok;
                    msgClone = amsg;
                    if (!aok && reference != "master" && attempt == 1)
                    {
                        log("版本 " + reference + " 拉不下来，改用默认分支 …");
                        TryDelete(app, log);
                        var again = await RunAsync("git", new[]
                        {
                            "-c", "http.version=HTTP/1.1", "clone", "--depth", "1", SourceRepo, app,
                        }, dir, log, TimeSpan.FromMinutes(30));
                        okClone = again.Ok; msgClone = again.Message;
                    }
                    if (okClone && !IsUsableCheckout(app))
                    {
                        log("克隆结果不完整（工作区里没有 package.json），按失败处理");
                        okClone = false;
                        msgClone = "工作区不完整";
                    }
                }
                if (!okClone)
                {
                    TryDelete(app, log);
                    log("GitHub 克隆失败，尝试国内镜像：" + GitMirrorRepo);
                    var margs = new System.Collections.Generic.List<string>
                    {
                        "-c", "http.version=HTTP/1.1",
                        "clone", "--depth", "1", "--branch", reference, GitMirrorRepo, app,
                    };
                    var (mok, mmsg) = await RunAsync("git", margs.ToArray(), dir, log, TimeSpan.FromMinutes(30));
                    okClone = mok;
                    msgClone = mmsg;
                }
                if (!okClone) { log("git clone 失败：" + msgClone); return false; }
                if (!IsUsableCheckout(app))
                {
                    log("克隆结果不完整（工作区里没有 package.json），多半是网络中断");
                    return false;
                }
                return true;
            }

            var reference = string.IsNullOrWhiteSpace(gitRef) ? "master" : gitRef.Trim();
            if (!await EnsureCheckoutAsync(reference)) return (false, "克隆官方仓库失败（网络中断或版本不存在），重试一次通常就好");
            if (!await EnsurePnpmAsync()) return (false, "pnpm 安装失败");

            var store = Path.Combine(dir, "pnpm-store");
            var installed = false;
            for (var attempt = 1; attempt <= 2 && !installed; attempt++)
            {
                log("pnpm install（store 也在实例目录里）" + (attempt > 1 ? "，第 " + attempt + " 次尝试" : "") + " …");
                var iargs = new System.Collections.Generic.List<string>
                {
                    pnpmCjs, "install", "--config.store-dir=" + store,
                    "--config.node-linker=" + (flatNodeModules ? "hoisted" : "isolated"),
                };
                if (attempt > 1)
                {
                    iargs.Add("--registry=" + NpmMirror);
                    log("依赖安装走国内镜像：" + NpmMirror);
                }
                AddPnpmNetworkArgs(iargs, log);
                var (iok, imsg) = await RunAsync(node, iargs.ToArray(), app, log, TimeSpan.FromMinutes(60), node);
                installed = iok;
                if (iok) break;
                // 典型症状：pnpm 在空目录里跑（NO_PKG_MANIFEST）。这多半是克隆出来的工作区
                // 被中途删掉/没落地——清掉重新克隆一次再试，比让用户自己找目录手动删靠谱。
                if ((imsg ?? "").Contains("NO_PKG_MANIFEST") || !File.Exists(Path.Combine(app, "package.json")))
                {
                    log("pnpm 找不到 package.json（工作区不完整），清理后重新克隆再试一次 …");
                    if (!await EnsureCheckoutAsync(reference)) { log("重新克隆失败"); break; }
                    continue;
                }
                break;
            }
            if (!installed) return (false, "pnpm install 失败");

            log("pnpm run build（这一步最慢，可能要十几分钟）…");
            // 注意：**不要**把代理/重试参数塞给 `pnpm run build` —— 它们会被转发给
            // 仓库自己的构建脚本（tsx scripts/build.ts），那边的参数解析器会直接报错退出。
            log("网络策略：" + ProxyConfig.Describe());
            var (bok, bmsg) = await RunAsync(node, new[] { pnpmCjs, "run", "build" },
                app, log, TimeSpan.FromMinutes(90), node);
            if (!bok) return (false, "构建失败：" + bmsg);

            var entry = SourceEntry(dir);
            if (!File.Exists(entry)) return (false, "构建完成但找不到 CLI 入口：" + entry);
            log("完成：" + entry);

            var ver = ReadVersion(Path.Combine(app, "package.json"));
            InstanceRegistry.Add(new RegistryEntry
            {
                Id = "own@" + DshDiscovery.StableHash(dir),
                Label = new DirectoryInfo(dir).Name,
                Dir = dir,
                Port = port,
                DshVersion = ver,
                NodeVersion = nodeVersion ?? "",
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            });
            SeedIsolatedHome(dir, log);
            return (true, "已创建源码实例 " + new DirectoryInfo(dir).Name + "（仓库版本 " + ver + "）");
        }
        catch (Exception ex)
        {
            return (false, "源码实例安装失败：" + ex.Message);
        }
        finally
        {
            Exit(dir);
        }
    }

    /// <summary>跑一个子进程，把输出逐行喂给 log。nodeDir 非空时前置到 PATH（用实例自带 node）。</summary>
    private static async Task<(bool Ok, string Message)> RunAsync(
        string exe, string[] args, string workDir, Action<string> log,
        TimeSpan timeout, string nodeDir = null)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new System.Text.UTF8Encoding(false),
                StandardErrorEncoding = new System.Text.UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workDir,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            if (!string.IsNullOrEmpty(nodeDir))
            {
                psi.Environment["PATH"] = Path.GetDirectoryName(nodeDir) + ";" + Path.GetDirectoryName(exe)
                                          + ";" + (Environment.GetEnvironmentVariable("PATH") ?? "");
                psi.Environment["COREPACK_ENABLE_STRICT"] = "0";
                psi.Environment["PNPM_HOME"] = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(nodeDir)) ?? "", "tools");
            }
            var tail = new StringBuilder();
            var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) { log(e.Data); lock (tail) { tail.AppendLine(e.Data); } } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { log(e.Data); lock (tail) { tail.AppendLine(e.Data); } } };
            if (!proc.Start()) return (false, "进程没起来：" + exe);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            using var cts = new System.Threading.CancellationTokenSource(timeout);
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { }
                return (false, "超时（" + (int)timeout.TotalMinutes + " 分钟）");
            }
            if (proc.ExitCode != 0) return (false, "退出码 " + proc.ExitCode + "：" + LastLines(tail.ToString(), 3));
            return (true, "ok");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 给新实例建**全新的** DSH_HOME：只创建空目录，不从全局家目录搬任何东西。
    /// 新实例 = 干净环境：没有别人的工作区/会话/插件/设置，
    /// 首次启动由 dsh 自己生成默认配置（模型凭据也在该实例里单独配）。
    /// </summary>
    private static void SeedIsolatedHome(string dir, Action<string> log)
    {
        try
        {
            var home = Path.Combine(dir, "dsh-home");
            Directory.CreateDirectory(home);
            log("已建全新数据目录：" + home + "（不继承任何会话/工作区/插件/设置）");
        }
        catch (Exception ex)
        {
            log("创建数据目录失败（将沿用全局 .dsh）：" + ex.Message);
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    private static string LastLines(string text, int n)
    {
        var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
        return string.Join(" / ", lines.Skip(Math.Max(0, lines.Count - n)));
    }

    private static string ReadVersion(string pkgPath)
    {
        try
        {
            var raw = File.ReadAllText(pkgPath).TrimStart('\uFEFF');
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("version", out var v) ? (v.GetString() ?? "") : "";
        }
        catch { return ""; }
    }
}
