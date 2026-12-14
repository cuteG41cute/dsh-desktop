using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DshManager.Services;

/// <summary>「拖入的目录/文件复制到目标根」一次导入的结果。失败与跳过都必须可见，不许静默。</summary>
public sealed class FolderImportResult
{
    /// <summary>实际创建的目标（每个成功导入的源一个；文件导入时是文件路径）。</summary>
    public List<string> Destinations { get; } = new();

    /// <summary>成功复制的文件数与字节数。</summary>
    public long CopiedFiles { get; set; }
    public long CopiedBytes { get; set; }

    /// <summary>单文件失败清单：「相对路径: 原因」（占用/权限等，绝不吞）。</summary>
    public List<string> Failures { get; } = new();

    /// <summary>明确放弃的条目（如递归超深），同样列出来。</summary>
    public List<string> Skipped { get; } = new();

    /// <summary>致命错误（目标根不可用等）；非空时本次什么都没复制。</summary>
    public string Error { get; set; }

    public bool AnyProblem => Error != null || Failures.Count > 0 || Skipped.Count > 0;
}

/// <summary>会话工作目录（cwd）的解析来源。</summary>
public enum SessionCwdSource { NotFound, SessionProjCache, WorkspaceJson }

/// <summary>当前会话的工作目录解析结果。</summary>
public sealed class SessionCwd
{
    /// <summary>会话的 cwd（规范化后的绝对路径）；解析失败时为空。</summary>
    public string Cwd { get; set; } = "";

    /// <summary>cwd 是从哪个持久层拿到的。</summary>
    public SessionCwdSource Source { get; set; } = SessionCwdSource.NotFound;

    /// <summary>
    /// cwd 是否恰好是某个已登记工作区的路径（等价产品侧 workspaceRegistry.resolveByPath：
    /// 规范化后精确匹配、不创建）。命中时 Cwd 与工作区 path 一致。
    /// </summary>
    public bool RegisteredWorkspace { get; set; }
}

/// <summary>
/// 文件夹拖入的宿主侧复制逻辑（原生 OLE 路径用）：
///   1. <see cref="ResolveSessionCwd"/>：会话 id → cwd（读 DSH 自己持久化的
///      &lt;DSH_HOME&gt;\storages\session_projcache.json 与 workspace.json，不依赖页面内部状态）；
///   2. <see cref="ImportDrops"/>：把拖入的源目录/文件递归复制到目标根（工作区文件夹），
///      保留子目录结构、全部文件；同名冲突自动改名，绝不覆盖用户已有内容；
///      单文件失败（如 Word 占用）收集进 <see cref="FolderImportResult.Failures"/>。
/// 只依赖 BCL，方便脱离 UI 独立测试。
/// </summary>
public static class FolderDropImport
{
    /// <summary>递归深度上限：防符号链接环无限复制；超限记入 Skipped，不静默。</summary>
    public const int MaxDepth = 64;

    // ------------------------------------------------------------------ cwd 解析

    /// <summary>
    /// 解析 webview 当前会话的工作目录。数据源都是 DSH 服务端自己落盘的文件：
    ///   1. storages\session_projcache.json → tables.sessions[sessionId].identity.cwd
    ///   2. storages\workspace.json → sessionIds 含该会话的工作区 path
    /// 再拿 cwd 与 workspace.json 里已登记工作区做精确匹配（忽略大小写），
    /// 命中则 <see cref="SessionCwd.RegisteredWorkspace"/>=true。
    /// </summary>
    public static SessionCwd ResolveSessionCwd(string homeDir, string sessionId)
    {
        var result = new SessionCwd();
        if (string.IsNullOrWhiteSpace(homeDir) || string.IsNullOrWhiteSpace(sessionId)) return result;
        sessionId = sessionId.Trim();
        try
        {
            if (!Directory.Exists(homeDir)) return result;

            var workspaces = ReadWorkspaces(homeDir);

            // 1) session_projcache.json：session → cwd
            string cwd = null;
            try
            {
                var cacheFile = Path.Combine(homeDir, "storages", "session_projcache.json");
                if (File.Exists(cacheFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(cacheFile));
                    if (doc.RootElement.TryGetProperty("tables", out var tables) &&
                        tables.ValueKind == JsonValueKind.Object &&
                        tables.TryGetProperty("sessions", out var sessions) &&
                        sessions.ValueKind == JsonValueKind.Object &&
                        sessions.TryGetProperty(sessionId, out var entry) &&
                        entry.ValueKind == JsonValueKind.Object &&
                        entry.TryGetProperty("identity", out var identity) &&
                        identity.ValueKind == JsonValueKind.Object &&
                        identity.TryGetProperty("cwd", out var cwdNode) &&
                        cwdNode.ValueKind == JsonValueKind.String)
                    {
                        cwd = cwdNode.GetString();
                        result.Source = SessionCwdSource.SessionProjCache;
                    }
                }
            }
            catch { /* 缓存坏了/没这个会话：落到 workspace.json 再试 */ }

            // 2) workspace.json：按 sessionIds 反查工作区 path
            if (string.IsNullOrWhiteSpace(cwd))
            {
                var ws = workspaces.FirstOrDefault(w =>
                    w.SessionIds.Any(s => string.Equals(s, sessionId, StringComparison.Ordinal)));
                if (!string.IsNullOrWhiteSpace(ws.Path))   // WorkspaceRow 是 struct：FirstOrDefault 未命中时 Path 为 null
                {
                    cwd = ws.Path;
                    result.Source = SessionCwdSource.WorkspaceJson;
                }
            }

            if (string.IsNullOrWhiteSpace(cwd)) return result;

            result.Cwd = NormalizeDirectoryPath(cwd);
            result.RegisteredWorkspace = workspaces.Any(w =>
                !string.IsNullOrWhiteSpace(w.Path) && SameDirectory(w.Path, result.Cwd));
            return result;
        }
        catch
        {
            return new SessionCwd();
        }
    }

    private readonly record struct WorkspaceRow(string Id, string Path, List<string> SessionIds);

    private static List<WorkspaceRow> ReadWorkspaces(string homeDir)
    {
        var rows = new List<WorkspaceRow>();
        try
        {
            var file = Path.Combine(homeDir, "storages", "workspace.json");
            if (!File.Exists(file)) return rows;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("tables", out var tables) ||
                tables.ValueKind != JsonValueKind.Object ||
                !tables.TryGetProperty("workspaces", out var workspaces) ||
                workspaces.ValueKind != JsonValueKind.Object) return rows;
            foreach (var kv in workspaces.EnumerateObject())
            {
                var node = kv.Value;
                if (node.ValueKind != JsonValueKind.Object) continue;
                var path = node.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                    ? (p.GetString() ?? "") : "";
                var ids = new List<string>();
                if (node.TryGetProperty("sessionIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var id in arr.EnumerateArray())
                        if (id.ValueKind == JsonValueKind.String) ids.Add(id.GetString() ?? "");
                }
                rows.Add(new WorkspaceRow(kv.Name, path, ids));
            }
        }
        catch { }
        return rows;
    }

    /// <summary>目录路径规范化：去首尾空白、转全路径、去尾部分隔符（保留盘根）。</summary>
    internal static string NormalizeDirectoryPath(string path)
    {
        var p = (path ?? "").Trim().Trim('"');
        if (p.Length == 0) return "";
        try { p = Path.GetFullPath(p); } catch { }
        var root = Path.GetPathRoot(p) ?? "";
        if (p.Length > root.Length) p = p.TrimEnd('\\', '/');
        return p;
    }

    private static bool SameDirectory(string a, string b) =>
        string.Equals(NormalizeDirectoryPath(a), NormalizeDirectoryPath(b), StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ 目标命名

    /// <summary>清洗非法文件名字符；空结果回退到默认名。</summary>
    internal static string SanitizeName(string raw, bool isDirectory)
    {
        var name = (raw ?? "").Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name == "." || name == "..") name = isDirectory ? "folder" : "file";
        return name;
    }

    /// <summary>
    /// 在目标根里分配一个**不与现有内容冲突**的路径：优先用原名；被占则追加
    /// -yyyyMMdd-HHmmss（文件插在扩展名前）；再被占追加 -2、-3…。绝不返回已存在的路径，
    /// 因此永远不会覆盖用户已有文件。返回 null 表示极端情况下分配失败（会记入失败清单）。
    /// </summary>
    internal static string AllocateDestination(string rootDir, string rawName, bool isDirectory)
    {
        var name = SanitizeName(rawName, isDirectory);
        string stem, ext;
        if (isDirectory) { stem = name; ext = ""; }
        else
        {
            stem = Path.GetFileNameWithoutExtension(name);
            ext = Path.GetExtension(name);
            if (string.IsNullOrEmpty(stem)) { stem = "file"; ext = ""; }
        }
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var first = Path.Combine(rootDir, stem + ext);
        if (!Exists(first)) return first;
        var timed = Path.Combine(rootDir, stem + "-" + stamp + ext);
        if (!Exists(timed)) return timed;
        for (var i = 2; i < 100000; i++)
        {
            var next = Path.Combine(rootDir, stem + "-" + stamp + "-" + i + ext);
            if (!Exists(next)) return next;
        }
        return null;
    }

    private static bool Exists(string path)
    {
        try { return Directory.Exists(path) || File.Exists(path); }
        catch { return true; } // 探测不了就当存在，宁可改名也不覆盖
    }

    // ------------------------------------------------------------------ 复制

    /// <summary>
    /// 把拖入的源路径（目录或文件）复制到 targetRoot 下：目录递归全量复制（保留子目录结构），
    /// 文件直接放目标根。每个失败都进 <see cref="FolderImportResult.Failures"/>（「相对路径: 原因」），
    /// 每个主动放弃都进 <see cref="FolderImportResult.Skipped"/>。没有任何文件数/字节数上限——
    /// 复制发生在本地磁盘，不需要旧 base64 方案的 50MB/300 文件截断。
    /// </summary>
    public static FolderImportResult ImportDrops(string[] sourcePaths, string targetRoot)
    {
        var result = new FolderImportResult();
        try
        {
            if (string.IsNullOrWhiteSpace(targetRoot))
            {
                result.Error = "没有可用的目标目录";
                return result;
            }
            if (!Directory.Exists(targetRoot))
            {
                result.Error = "目标目录不存在：" + targetRoot;
                return result;
            }
            if (sourcePaths == null || sourcePaths.Length == 0)
            {
                result.Error = "拖入内容为空";
                return result;
            }
            foreach (var src in sourcePaths)
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                try
                {
                    if (Directory.Exists(src)) ImportDirectory(src, targetRoot, result);
                    else if (File.Exists(src)) ImportFile(src, targetRoot, result);
                    else result.Failures.Add(src + ": 路径不存在");
                }
                catch (Exception ex)
                {
                    result.Failures.Add(NameOf(src) + ": " + ex.Message);
                }
            }
        }
        catch (Exception ex) { result.Error = ex.Message; }
        return result;
    }

    private static string NameOf(string path)
    {
        try { return Path.GetFileName(path.TrimEnd('\\', '/')); }
        catch { return path; }
    }

    private static void ImportDirectory(string src, string targetRoot, FolderImportResult result)
    {
        var name = NameOf(src);
        var dest = AllocateDestination(targetRoot, name, isDirectory: true);
        if (dest == null)
        {
            result.Failures.Add(name + ": 无法分配不冲突的目录名");
            return;
        }
        Directory.CreateDirectory(dest);
        result.Destinations.Add(dest);
        CopyTree(src, dest, name, 0, result);
    }

    private static void ImportFile(string src, string targetRoot, FolderImportResult result)
    {
        var name = NameOf(src);
        var dest = AllocateDestination(targetRoot, name, isDirectory: false);
        if (dest == null)
        {
            result.Failures.Add(name + ": 无法分配不冲突的文件名");
            return;
        }
        try
        {
            File.Copy(src, dest, false);
            result.Destinations.Add(dest);
            result.CopiedFiles++;
            try
            {
                result.CopiedBytes += new FileInfo(src).Length;
                File.SetLastWriteTime(dest, File.GetLastWriteTime(src));
            }
            catch { }
        }
        catch (Exception ex) { result.Failures.Add(name + ": " + ex.Message); }
    }

    private static void CopyTree(string srcDir, string destDir, string relPrefix, int depth, FolderImportResult result)
    {
        if (depth > MaxDepth)
        {
            result.Skipped.Add(relPrefix + ": 递归深度超过 " + MaxDepth + "（可能是符号链接环），已放弃");
            return;
        }
        string[] subDirs, files;
        try { subDirs = Directory.GetDirectories(srcDir); }
        catch (Exception ex) { result.Failures.Add(relPrefix + ": 无法枚举子目录: " + ex.Message); return; }
        try { files = Directory.GetFiles(srcDir); }
        catch (Exception ex) { result.Failures.Add(relPrefix + ": 无法枚举文件: " + ex.Message); return; }

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var rel = relPrefix + "/" + fileName;
            var dest = Path.Combine(destDir, fileName);
            try
            {
                File.Copy(file, dest, false);   // overwrite:false —— 目标目录是新建的，正常不会冲突
                result.CopiedFiles++;
                try
                {
                    result.CopiedBytes += new FileInfo(file).Length;
                    File.SetLastWriteTime(dest, File.GetLastWriteTime(file));
                }
                catch { }
            }
            catch (Exception ex) { result.Failures.Add(rel + ": " + ex.Message); }
        }
        foreach (var sub in subDirs)
        {
            var subName = Path.GetFileName(sub);
            var rel = relPrefix + "/" + subName;
            var dest = Path.Combine(destDir, subName);
            try { Directory.CreateDirectory(dest); }
            catch (Exception ex) { result.Failures.Add(rel + ": 无法创建子目录: " + ex.Message); continue; }
            CopyTree(sub, dest, rel, depth + 1, result);
        }
    }
}
