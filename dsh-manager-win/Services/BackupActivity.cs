using System;
using System.Collections.Generic;
using System.Linq;

namespace DshManager.Services;

/// <summary>
/// 备份/迁移/恢复的「进行中任务」登记处：所有长时间作业都会 Start → Progress/Log → Finish，
/// 仪表盘据此显示当前任务、进度和最近几行日志。
/// 只保留最后一个任务的状态（历史在 TaskLog 里）。
/// </summary>
public static class BackupActivity
{
    public sealed record Snapshot(
        bool Running,
        string Kind,        // 备份 / 恢复 / 导出 / 导入 / WebDAV
        string Title,       // 当前对象（实例 · 项目）
        int Done,
        int Total,
        string Message,     // 最近一条状态
        IReadOnlyList<string> LogTail,
        DateTime StartedAt,
        bool? LastOk,
        DateTime? FinishedAt);

    private static readonly object Gate = new();
    private static bool _running;
    private static string _kind = "";
    private static string _title = "";
    private static int _done;
    private static int _total;
    private static string _message = "";
    private static readonly List<string> _tail = new();
    private static DateTime _startedAt;
    private static bool? _lastOk;
    private static DateTime? _finishedAt;

    /// <summary>有人调用 Start/Progress/Finish 时触发（在调用线程上）。</summary>
    public static event Action Changed;

    public static void Start(string kind, string title, int total = 0)
    {
        lock (Gate)
        {
            _running = true;
            _kind = kind ?? "";
            _title = title ?? "";
            _done = 0;
            _total = Math.Max(0, total);
            _message = "开始…";
            _startedAt = DateTime.Now;
            _lastOk = null;
            _finishedAt = null;
            _tail.Clear();
        }
        Notify();
    }

    public static void Progress(int done, int total = -1)
    {
        lock (Gate)
        {
            _done = Math.Max(0, done);
            if (total >= 0) _total = Math.Max(0, total);
        }
        Notify();
    }

    public static void Status(string message, int done = -1, int total = -1)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(message)) _message = message.Trim();
            if (done >= 0) _done = done;
            if (total >= 0) _total = total;
        }
        Notify();
    }

    public static void Log(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (Gate)
        {
            foreach (var raw in line.Split('\n'))
            {
                var t = raw.TrimEnd('\r');
                if (t.Length == 0) continue;
                _tail.Add(t);
            }
            if (_tail.Count > 8) _tail.RemoveRange(0, _tail.Count - 8);
        }
        Notify();
    }

    public static void Finish(bool ok, string message)
    {
        lock (Gate)
        {
            _running = false;
            _lastOk = ok;
            _finishedAt = DateTime.Now;
            if (!string.IsNullOrWhiteSpace(message)) _message = message.Trim();
            if (ok && _total > 0) _done = _total;
        }
        Notify();
    }

    public static Snapshot Current()
    {
        lock (Gate)
            return new Snapshot(_running, _kind, _title, _done, _total, _message,
                _tail.ToArray(), _startedAt, _lastOk, _finishedAt);
    }

    private static void Notify()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
