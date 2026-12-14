using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace DshManager
{
    /// <summary>
    /// 会话窗口里的「右栏预览增强」：图片/PDF 缩放平移、右键保存/复制/显示、文件拖出保存。
    /// JS 侧脚本沿用旧桌面版（web/preview-tools.js），这里补齐宿主侧处理。
    /// </summary>
    public partial class DshWebWindow
    {
        /// <summary>
        /// 预览/文件增强的注入：**按实例的 dsh 版本分流**。
        ///   0.1.x  → 旧 UI：用旧桌面版那份 preview-tools.js（它当年就是为这套 DOM 写的）
        ///   >=0.2.x → 新 UI：只用我们自己新写的 image-pan / file-dragout（缩放和右键交给官方）
        /// 拿不到版本时按「新 UI」处理，并在 web.log 里留一行标记，方便以后排查。
        /// </summary>
        private void AttachPreviewTools(CoreWebView2 core)
        {
            try
            {
                core.WebMessageReceived += OnPreviewMessage;
                // 顶掉 WebView2 自带的右键菜单（“保存网页/打印/检查”），预览区和交付卡由 preview-menu.js 接管
                try { core.Settings.AreDefaultContextMenusEnabled = false; } catch { }
                // 粘贴要用 navigator.clipboard.readText()，需要放行剪贴板读取权限
                try
                {
                    core.PermissionRequested += (_, e) =>
                    {
                        try
                        {
                            if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead) e.State = CoreWebView2PermissionState.Allow;
                        }
                        catch { }
                    };
                }
                catch { }
                var version = _inst.DshVersion ?? "";
                var legacy = IsLegacyUi(version);
                Diag("preview profile: dsh=" + (string.IsNullOrWhiteSpace(version) ? "?" : version)
                     + (legacy ? " -> legacy(0.1.x)" : " -> modern(>=0.2)"));

                if (legacy)
                {
                    // 旧 UI：整包交给旧脚本（缩放/右键/拖出都是它自己那套）
                    var legacyScript = LoadPreviewScript("preview-tools.js");
                    if (!string.IsNullOrEmpty(legacyScript))
                    {
                        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(legacyScript);
                        Diag("preview-tools injected (legacy, " + legacyScript.Length + " chars)");
                    }
                }
                else
                {
                    // 新 UI：只补官方没有的那两半
                    if (Services.AppSettings.WebPan)
                    {
                        var panScript = LoadPreviewScript("image-pan.js");
                        if (!string.IsNullOrEmpty(panScript))
                        {
                            _ = core.AddScriptToExecuteOnDocumentCreatedAsync(panScript);
                            Diag("image-pan injected (" + panScript.Length + " chars)");
                        }
                    }
                    // 可编辑控件（会话输入框/搜索框）的右键菜单：剪切/复制/粘贴/全选
                    var textMenuScript = LoadPreviewScript("text-menu.js");
                    if (!string.IsNullOrEmpty(textMenuScript))
                    {
                        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(textMenuScript);
                        Diag("text-menu injected (" + textMenuScript.Length + " chars)");
                    }
                    // 文件夹拖入：产品靠 __DSH_HOST_PATHS__ 判断“桌面端”，补上这个桥
                    var folderScript = LoadPreviewScript("folder-drop.js");
                    if (!string.IsNullOrEmpty(folderScript))
                    {
                        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(folderScript);
                        Diag("folder-drop injected (" + folderScript.Length + " chars)");
                    }
                    // DIAG(临时，不入库)：每次导航后探测注入脚本是否真的活在页面里、桥在不在、
                    // 关键选择器还在不在（0.3.0 DOM 变动会在这里露出来）。
                    core.NavigationCompleted += async (_, __) =>
                    {
                        try
                        {
                            var probe = await core.ExecuteScriptAsync(
                                "JSON.stringify({hp:!!window.__dshHostPaths," +
                                "bridge:!!(window.chrome&&window.chrome.webview&&window.chrome.webview.postMessage)," +
                                "frames:window.length," +
                                "composer:!!document.querySelector('[data-composer-input]')," +
                                "sessEl:!!document.querySelector('[data-conversation-session]')})");
                            Diag("folder-drop probe: " + probe);
                        }
                        catch (Exception ex) { Diag("folder-drop probe failed: " + ex.Message); }
                    };
                    // 预览区/交付卡的右键菜单（保存到桌面、复制路径、资源管理器显示）
                    var menuScript = LoadPreviewScript("preview-menu.js");
                    if (!string.IsNullOrEmpty(menuScript))
                    {
                        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(menuScript);
                        Diag("preview-menu injected (" + menuScript.Length + " chars)");
                    }
                    if (Services.AppSettings.WebDragOut)
                    {
                        // 顶栏插件芯片：窗口窄时收进「插件」抽屉
        // 顶栏芯片抽屉：逻辑照抄手机端（芯片本体固定定位，不改容器）
        var chipsScript = LoadPreviewScript("chips-drawer.js");
        if (!string.IsNullOrEmpty(chipsScript))
        {
            _ = core.AddScriptToExecuteOnDocumentCreatedAsync(chipsScript);
            Diag("chips-drawer injected (" + chipsScript.Length + " chars)");
            core.NavigationCompleted += async (_, __) =>
            {
                try
                {
                    var alive = await core.ExecuteScriptAsync("String(!!window.__dshChipsDrawer)");
                    Diag("chips-drawer alive=" + alive);
                }
                catch (Exception ex) { Diag("chips-drawer check failed: " + ex.Message); }
            };
        }

        var dragScript = LoadPreviewScript("file-dragout.js");
                        if (!string.IsNullOrEmpty(dragScript))
                        {
                            _ = core.AddScriptToExecuteOnDocumentCreatedAsync(dragScript);
                            Diag("file-dragout injected (" + dragScript.Length + " chars)");
                        }
                    }
                }
            }
            catch (Exception ex) { Diag("preview inject failed: " + ex.Message); }
        }

        /// <summary>0.1.x（含 0.1.5-rc.1）是旧 UI；0.2.x 起换成了现在的 DOM。</summary>
        private static bool IsLegacyUi(string version)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(version)) return false;
                var core = version.Trim();
                var dash = core.IndexOf('-');
                if (dash > 0) core = core.Substring(0, dash);
                var parts = core.Split('.');
                if (parts.Length < 2) return false;
                if (!int.TryParse(parts[0], out var major)) return false;
                if (!int.TryParse(parts[1], out var minor)) return false;
                return major == 0 && minor <= 1;
            }
            catch { return false; }
        }

        /// <summary>导航完成后探测一次 DOM 特征，确认当前版本和注入策略匹配。</summary>
        private async void ProbePreviewDomOnce(CoreWebView2 core)
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(1500);
                var js = @"(function(){
  var files = !!document.querySelector('[data-files-path]');
  var zoomFrame = !!document.querySelector('[data-document-zoom-mode],[class*=_scrollport]');
  var legacyImg = !!document.querySelector('[data-image-preview]');
  window.chrome.webview.postMessage(JSON.stringify({type:'dsh-dom-probe',
     files:files, zoomFrame:zoomFrame, legacyImg:legacyImg}));
})();";
                await core.ExecuteScriptAsync(js);
            }
            catch { }
        }

        private static string LoadPreviewScript(string file = "preview-tools.js")
        {
            try
            {
                var asm = typeof(DshWebWindow).Assembly;
                var name = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(file, StringComparison.OrdinalIgnoreCase));
                if (name == null) return null;
                using var s = asm.GetManifestResourceStream(name);
                using var r = new StreamReader(s, Encoding.UTF8);
                return r.ReadToEnd();
            }
            catch { return null; }
        }

        private void OnPreviewMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string json = null;
            try { json = e.TryGetWebMessageAsString(); } catch { }
            if (string.IsNullOrWhiteSpace(json)) return;

            if (json.Contains("\"dshcd\""))
            {
                Diag("chips-drawer: " + json);
                return;
            }

            if (json.Contains("\"dsh-dom-probe\""))
            {
                Diag("dom probe: " + (json.Length > 400 ? json.Substring(0, 400) : json));
                return;
            }
            if (json.Contains("\"dsh-dom-dump\""))
            {
                Diag("DOMDUMP " + (json.Length > 6000 ? json.Substring(0, 6000) : json));
                return;
            }
            if (json.Contains("\"dsh-drag-out\"")) { StartFileDrag(json); return; }
            // DIAG(临时，不入库)：页面侧拖入链路的逐环诊断（dragenter/drop/takeover 等）
            if (json.Contains("\"dsh-folder-diag\""))
            {
                Diag("folder diag: " + (json.Length > 700 ? json.Substring(0, 700) : json));
                return;
            }
            if (json.Contains("\"dsh-folder-drag\""))
            {
                // 页面发现这次拖动里有“文件夹” → 请宿主接管拖放（AllowExternalDrop=false），
                // 这样 OLE 会把 drop 交给本窗口，我们才拿得到真实绝对路径。
                bool on = json.Contains("\"on\":1");
                Diag("folder drag " + (on ? "begin -> host takes over" : "end -> webview handles drops again"));
                SetExternalDrop(on);
                return;
            }
            if (json.Contains("\"dsh-folder-drop-fallback\""))
            {
                // 页面请求了接管但 drop 仍落回了页面（开关没来得及生效）：产品按“目录只给名字”的
                // 旧桥处理了这次拖入。记下日志方便排查（正常路径下宿主应拿到 OLE drop）。
                Diag("folder drop fallback: takeover not effective, page handled it (name-only reference)");
                return;
            }
            if (json.Contains("\"dsh-folder-drop\""))
            {
                // 新流程：页面在 drop 的 capture 阶段拦下了含目录的拖放（产品收不到），
                // 用我们 DragOver 时捕获的源路径直接复制到工作区，不需要翻 AllowExternalDrop。
                HandleFolderDropRequest();
                return;
            }
            if (json.Contains("\"dsh-save-file\"") || json.Contains("\"dsh-save-image\"")
                || json.Contains("\"dsh-copy-image\"") || json.Contains("\"dsh-reveal\""))
            {
                HandleImageMessage(json);
                return;
            }
            // DIAG(临时，不入库)：任何没被上面分支认领的 dsh-folder* 消息都不许静默
            if (json.Contains("dsh-folder"))
            {
                Diag("folder msg (unrouted): " + (json.Length > 300 ? json.Substring(0, 300) : json));
            }
        }

        // ---------------------------------------------------------------- 拖出到系统

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, System.UIntPtr dwExtraInfo);

        private static volatile bool _dragging;

        /// <summary>
        /// 把文件/目录拖出到系统。**这块以前坑过**：如果消息到得晚（用户已经松手），
        /// DoDragDrop 会在“没有按键按下”的状态下进入 OLE 拖动循环，等不到 drop 也等不到 Esc，
        /// 整个 UI 线程就卡死（表现为「管理器未响应」）。所以这里加了三道保险：
        ///   ① 只认 1.2 秒内发出的拖动请求（JS 里带 ts）；
        ///   ② 要求此刻左键仍按下；
        ///   ③ 进入拖动后起一个看门狗，超过 8 秒还没结束就发 Esc 取消。
        /// </summary>
        private void StartFileDrag(string json)
        {
            var src = DecodeB64(Field(json, "pathB64"));
            if (string.IsNullOrEmpty(src)) return;
            if (!File.Exists(src) && !Directory.Exists(src)) return;

            var ts = 0L;
            try { long.TryParse(Field(json, "ts"), out ts); } catch { }
            if (ts > 0)
            {
                var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts;
                if (age > 1200)
                {
                    Diag("drag out skipped (stale message, " + age + "ms) " + src);
                    return;
                }
            }

            // 左键必须还按着，否则 DoDragDrop 会挂住
            if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                Diag("drag out skipped (left button already up) " + src);
                Watchdog.Breadcrumb("drag-out skipped (button up)");
                return;
            }

            try
            {
                var data = new DataObject();
                var files = new System.Collections.Specialized.StringCollection { src };
                data.SetFileDropList(files);
                try { data.SetText(src); } catch { }
                try { data.SetData("text/uri-list", new Uri(src).AbsoluteUri); } catch { }
                Diag("drag out start " + src);
                Watchdog.Breadcrumb("drag-out start: " + src);

                _dragging = true;
                var started = DateTime.UtcNow;
                // 看门狗：拖太久就发 Esc 取消（正常情况下拖动几秒内就结束）
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(8000);
                    if (!_dragging) return;
                    Diag("drag out watchdog fired, cancelling");
                    try
                    {
                        keybd_event(0x1B, 0, 0, System.UIntPtr.Zero);
                        await System.Threading.Tasks.Task.Delay(120);
                        keybd_event(0x1B, 0, 2, System.UIntPtr.Zero);
                    }
                    catch { }
                });

                try { DragDrop.DoDragDrop(this, data, DragDropEffects.Copy); }
                finally
                {
                    _dragging = false;
                    Diag("drag out end (" + (int)(DateTime.UtcNow - started).TotalMilliseconds + "ms)");
                    Watchdog.Breadcrumb("drag-out end");
                }
            }
            catch (Exception ex) { Diag("drag out failed: " + ex.Message); }
        }

        // ---------------------------------------------------------------- 保存 / 复制 / 显示

        private void HandleImageMessage(string json)
        {
            var requestId = Field(json, "requestId") ?? "";
            var src = DecodeB64(Field(json, "pathB64"));
            if (json.Contains("\"dsh-reveal\"")) { RevealInExplorer(src); return; }
            if (json.Contains("\"dsh-copy-image\"")) { Reply(json, "dsh-copy-image-result", requestId, CopyImageToClipboard(src)); return; }
            SaveFileFromPage(requestId, DecodeB64(Field(json, "nameB64")), src, Field(json, "data"));
        }

        private void RevealInExplorer(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                if (File.Exists(path))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                else if (Directory.Exists(path))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) { Diag("reveal failed: " + ex.Message); }
        }

        private bool CopyImageToClipboard(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                var img = new System.Windows.Media.Imaging.BitmapImage();
                img.BeginInit();
                img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                img.UriSource = new Uri(path);
                img.EndInit();
                img.Freeze();
                System.Windows.Clipboard.SetImage(img);
                return true;
            }
            catch (Exception ex) { Diag("copy image failed: " + ex.Message); return false; }
        }

        private void SaveFileFromPage(string requestId, string name, string src, string dataB64)
        {
            try
            {
                var fileName = SafeFileName(name);
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = IsImageExt(Path.GetExtension(fileName)) ? "保存图片" : "另存为",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    FileName = fileName,
                    Filter = FileFilter(Path.GetExtension(fileName)),
                    AddExtension = true,
                    OverwritePrompt = true,
                };
                Watchdog.Breadcrumb("save dialog opening: " + fileName);
                if (dlg.ShowDialog(this) != true) { Watchdog.Breadcrumb("save dialog cancelled"); ReplyError(requestId, "cancelled"); return; }
                Watchdog.Breadcrumb("save dialog ok: " + dlg.FileName);
                var target = dlg.FileName;
                if (!string.IsNullOrEmpty(src) && File.Exists(src)) File.Copy(src, target, true);
                else if (!string.IsNullOrEmpty(dataB64))
                {
                    var bytes = Convert.FromBase64String(dataB64);
                    File.WriteAllBytes(target, bytes);
                }
                else { ReplyError(requestId, "no-data"); return; }
                Reply(json: null, type: "dsh-save-file-result", requestId: requestId, ok: true, path: target);
                Diag("saved -> " + target);
            }
            catch (Exception ex) { Diag("save failed: " + ex.Message); ReplyError(requestId, "error"); }
        }

        private void ReplyError(string requestId, string reason) =>
            Reply(null, "dsh-save-file-result", requestId, false, null, reason);

        private void Reply(string json, string type, string requestId, bool ok, string path = null, string reason = null)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("{\"type\":\"").Append(type).Append("\",\"requestId\":\"").Append(requestId).Append("\",\"ok\":").Append(ok ? "true" : "false");
                if (ok && path != null) sb.Append(",\"pathB64\":\"").Append(B64(path)).Append("\"");
                if (!ok && reason != null) sb.Append(",\"reason\":\"").Append(reason).Append("\"");
                sb.Append('}');
                Web.CoreWebView2?.PostWebMessageAsJson(sb.ToString());
            }
            catch (Exception ex) { Diag("reply failed: " + ex.Message); }
        }

        private static string SafeFileName(string name)
        {
            var n = string.IsNullOrWhiteSpace(name) ? "file" : Path.GetFileName(name.Trim());
            foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c.ToString(), "");
            return string.IsNullOrWhiteSpace(n) ? "file" : n;
        }

        private static bool IsImageExt(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            const string images = "png;jpg;jpeg;gif;webp;bmp;svg;ico;tif;tiff;avif";
            return (images + ";").IndexOf(ext.TrimStart('.').ToLowerInvariant() + ";") >= 0;
        }

        private static string FileFilter(string ext)
        {
            const string images = "*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.svg;*.ico;*.tif;*.tiff;*.avif";
            var e = (ext ?? "").TrimStart('.');
            var own = string.IsNullOrEmpty(e) ? "" : "当前格式 (*." + e + ")|*." + e + "|";
            var img = IsImageExt(ext) ? "图片 (" + images + ")|" + images + "|" : "";
            return own + img + "所有文件 (*.*)|*.*";
        }

        private static string Field(string json, string field)
        {
            try
            {
                var m = Regex.Match(json, "\"" + field + "\":\"((?:[^\"\\\\]|\\\\.)*)\"");
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        private static string DecodeB64(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return null;
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64)); } catch { return null; }
        }

        // ---------------------------------------------------------------- 文件夹拖入（原生接管）

        /// <summary>当前是否由宿主接管外部拖放（AllowExternalDrop=false）。</summary>
        private bool _extDropOff;
        private System.Windows.Threading.DispatcherTimer _extDropTimer;
        private CoreWebView2Controller _extDropController;
        private bool _extDropProbed;

        /// <summary>
        /// WPF DragOver 里捕获的拖入源路径（连同 UTC 时间戳）。
        /// 关键事实（实测）：即使 AllowExternalDrop=true，OLE 仍会把 DragOver 路由给本窗口，
        /// WebView2 只吞 Drop——所以不用翻开关就能在 DragOver 拿到完整源路径。
        /// 页面的 drop 被 capture 拦截后会发 dsh-folder-drop，我们用这里的路径直接复制。
        /// 注意：**不能一收到 DragLeave 就清空**——实测 DragOver 后 3ms 就收到 DragLeave
        /// （pos=(0,0)，OLE 的子窗口边界抖动），一清就必然拿不到；靠 15 秒新鲜度窗口自然过期。
        /// </summary>
        private string[] _lastDragPaths;
        private DateTime _lastDragUtc = DateTime.MinValue;

        /// <summary>
        /// 取 WebView2 的 CoreWebView2Controller。经典 WPF WebView2（HwndHost）不公开它，
        /// 但实现了 IWebView2Private.get_webview2Base → WebView2Base.CoreWebView2Controller，
        /// 这条路（实测可用）让我们能碰 AllowExternalDrop。
        /// </summary>
        private CoreWebView2Controller FindWebViewController()
        {
            if (_extDropController != null) return _extDropController;
            if (_extDropProbed) return null;
            _extDropProbed = true;
            try
            {
                foreach (var iface in Web.GetType().GetInterfaces())
                {
                    if (iface.Name != "IWebView2Private") continue;
                    var getBase = iface.GetMethod("get_webview2Base");
                    var basis = getBase?.Invoke(Web, null);
                    if (basis == null) continue;
                    for (var t = basis.GetType(); t != null && t != typeof(object); t = t.BaseType)
                    {
                        var p = t.GetProperty("CoreWebView2Controller",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                        if (p == null) continue;
                        _extDropController = p.GetValue(basis) as CoreWebView2Controller;
                        if (_extDropController != null) { Diag("webview controller resolved via " + t.Name); return _extDropController; }
                    }
                }
            }
            catch (Exception ex) { Diag("webview controller probe failed: " + ex.Message); }
            Diag("webview controller not reachable");
            return null;
        }

        /// <summary>
        /// WebView2 的 AllowExternalDrop 开关：true 时 Chromium 自己吃拖放（页面收到 drop，
        /// 但拿不到绝对路径）；false 时 OLE 会把拖放交给本窗口（WPF 的 DragOver/Drop 事件），
        /// 我们就能从 DataFormats.FileDrop 拿到真实路径，递归复制进当前会话的工作区文件夹，
        /// 再把目的地写回页面。
        /// 只在「这次拖动里有文件夹」时临时关掉，不影响图片/普通文件的附件上传。
        /// </summary>
        private void SetExternalDrop(bool off)
        {
            try
            {
                var controller = FindWebViewController();
                // DIAG(临时，不入库)：开关前后各一条，带 WebView2 控制器值 / WPF 控件 DP 值 / 计时器状态
                Diag("SetExternalDrop(off=" + off + "): before ctrl=" + (controller == null ? "NULL" : controller.AllowExternalDrop.ToString())
                     + " wpfDp=" + WpfDropDp() + " _extDropOff=" + _extDropOff
                     + " timer=" + (_extDropTimer != null && _extDropTimer.IsEnabled ? "on" : "off"));
                if (controller == null) return;
                if (controller.AllowExternalDrop == off) controller.AllowExternalDrop = !off;
                Diag("SetExternalDrop(off=" + off + "): after ctrl=" + controller.AllowExternalDrop + " wpfDp=" + WpfDropDp());
                _extDropOff = off;
                if (off)
                {
                    // 兜底：用户把文件夹拖出窗口外松手 / 拖放事件没到，8 秒后自动恢复
                    if (_extDropTimer == null)
                    {
                        _extDropTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                        _extDropTimer.Tick += (_, _) =>
                        {
                            _extDropTimer.Stop();
                            if (_extDropOff) { Diag("external drop safety restore"); SetExternalDrop(false); }
                        };
                    }
                    _extDropTimer.Stop();
                    _extDropTimer.Start();
                }
                else
                {
                    _extDropTimer?.Stop();
                    // 告诉页面「接管已结束」：页面复位自己的 takeover 标志，
                    // 下一次拖文件夹才能重新请求接管（drop 被 OLE 接走时页面是收不到 drop 事件的）。
                    ReplyJson(new { type = "dsh-folder-takeover-end" });
                }
            }
            catch (Exception ex) { Diag("external drop toggle failed: " + ex.Message); }
        }

        /// <summary>DIAG(临时，不入库)：WPF WebView2 控件自己的 AllowExternalDrop 依赖属性值。</summary>
        private string WpfDropDp()
        {
            try { return Web.AllowExternalDrop.ToString(); }
            catch (Exception ex) { return "err:" + ex.Message; }
        }

        /// <summary>DIAG(临时，不入库)：WPF 拖放事件里能拿到什么（FileDrop 在不在、格式、前几条路径）。</summary>
        private static string DropDiagInfo(DragEventArgs e)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("fileDrop=").Append(e.Data.GetDataPresent(DataFormats.FileDrop));
                sb.Append(" formats=").Append(string.Join("|", e.Data.GetFormats()));
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    var ps = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (ps != null) sb.Append(" paths=[").Append(string.Join(" | ", ps.Take(3)))
                        .Append(ps.Length > 3 ? " …]" : "]");
                }
                return sb.ToString();
            }
            catch (Exception ex) { return "diag-err:" + ex.Message; }
        }

        private DateTime _dragOverDiagTs = DateTime.MinValue;

        private void OnWebWindowDragOver(object sender, DragEventArgs e)
        {
            // 捕获源路径（与接管开关状态无关）：拖入悬停期间 DragOver 持续触发，
            // 时间戳不断刷新 → drop 发生时（毫秒级之后）路径必然新鲜。
            try
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    var ps = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (ps != null && ps.Length > 0)
                    {
                        _lastDragPaths = ps;
                        _lastDragUtc = DateTime.UtcNow;
                    }
                }
            }
            catch { }
            // DIAG(临时，不入库)：WPF 窗口收到 OLE DragOver 就打一条（与接管开关状态无关），
            // 500ms 限频防刷屏。这条出现 = OLE 确实把拖放路由到了管理器窗口。
            var nowDiag = DateTime.UtcNow;
            if ((nowDiag - _dragOverDiagTs).TotalMilliseconds >= 500)
            {
                _dragOverDiagTs = nowDiag;
                Diag("WPF DragOver: extDropOff=" + _extDropOff + " effects=" + e.AllowedEffects + " " + DropDiagInfo(e));
            }
            if (!_extDropOff) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            // 拖拽还悬在本窗口上时 DragOver 会持续触发 → 把 8 秒兜底计时器不断推后，
            // 长拖拽（>8 秒）不会中途被撤销接管；拖走/放弃后计时器仍会照常恢复开关。
            if (_extDropTimer != null && _extDropTimer.IsEnabled) { _extDropTimer.Stop(); _extDropTimer.Start(); }
        }

        private void OnWebWindowDragLeave(object sender, DragEventArgs e)
        {
            var pos = e.GetPosition(this);
            // DIAG(临时，不入库)
            Diag("WPF DragLeave: extDropOff=" + _extDropOff + " pos=(" + (int)pos.X + "," + (int)pos.Y
                 + ") win=" + (int)ActualWidth + "x" + (int)ActualHeight);
            // 注意：这里**不清空** _lastDragPaths——DragLeave 在 DragOver 后几毫秒就会
            // 误报一次（pos=0,0），清了路径就拿不到了；新鲜度由 15 秒窗口兜底。
            if (!_extDropOff) return;
            if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
            {
                Diag("folder drag left window");
                SetExternalDrop(false);
            }
        }

        private void OnWebWindowDrop(object sender, DragEventArgs e)
        {
            // DIAG(临时，不入库)：Drop 到没到 WPF 窗口，先打一条再谈接管
            Diag("WPF Drop: extDropOff=" + _extDropOff + " effects=" + e.Effects + " " + DropDiagInfo(e));
            if (!_extDropOff) return;
            e.Handled = true;
            SetExternalDrop(false);   // 先恢复，别让下一次普通拖放被我们吃掉
            try
            {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths == null || paths.Length == 0) return;
                // 只滤掉空白项；存在性检查留给 ImportDrops（不存在会进失败清单，不静默）
                var valid = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
                if (valid.Length == 0) return;
                Diag("native folder drop: " + valid.Length + " path(s)");
                _ = HandleNativeFolderDropAsync(valid);
            }
            catch (Exception ex) { Diag("native drop failed: " + ex.Message); }
        }

        // ---------------------------------------------------------------- 文件夹拖入（原生 OLE 接管 → 递归复制进工作区）

        /// <summary>
        /// 页面报告「拦下了一个含目录的 drop」（dsh-folder-drop）。源路径不靠页面搬运，
        /// 用的是 WPF DragOver 里捕获的 _lastDragPaths（AllowExternalDrop=true 时 OLE 也会
        /// 把 DragOver 路由给本窗口，所以路径拿得到）。
        /// 新鲜度窗口 15 秒：DragOver 悬停期间持续刷新时间戳，消息在 drop 后毫秒级到达，
        /// 15 秒绰绰有余。拿不到新鲜路径时**不静默**：让页面 toast 提示再拖一次，
        /// 同时把 AllowExternalDrop 翻成 false——下一次拖拽 OLE 会把 Drop 直接交给本窗口
        /// （OnWebWindowDrop → HandleNativeFolderDropAsync，第二道保险）。
        /// </summary>
        private void HandleFolderDropRequest()
        {
            var paths = _lastDragPaths;
            var age = (DateTime.UtcNow - _lastDragUtc).TotalSeconds;
            var dirCount = 0;
            if (paths != null)
                foreach (var p in paths)
                {
                    try { if (Directory.Exists(p)) dirCount++; } catch { }
                }
            Diag("folder drop request: paths=" + (paths == null ? 0 : paths.Length)
                 + " dirs=" + dirCount + " age=" + age.ToString("0.0") + "s");
            if (paths == null || paths.Length == 0 || age > 15)
            {
                Diag("folder drop request: no fresh drag paths -> page will toast retry, native drop armed");
                try
                {
                    ReplyJson(new { type = "dsh-folder-copy-result", route = "error",
                        error = "已识别文件夹，但没拿到源路径，请再拖一次" });
                }
                catch { }
                SetExternalDrop(true);   // 翻开关：下一次拖拽走原生 OLE Drop
                return;
            }
            _ = HandleNativeFolderDropAsync(paths);
        }

        /// <summary>中转区（定位不到工作区时的兜底目的地）：%LOCALAPPDATA%\dsh-manager\dropped\。</summary>
        private static string DroppedRoot()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "dsh-manager", "dropped");
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// OLE drop 落到了本窗口（页面发现拖的是文件夹、请求了接管）：这里拿得到源目录的**真实绝对路径**。
        /// 目的地 = webview 当前会话的工作区根（会话 cwd → 已登记工作区，resolveByPath 语义的精确匹配）；
        /// 定位不到会话/工作区就退回中转区，并在 toast 里说明。复制在后台线程执行，
        /// 结果（完整路径/文件数/失败清单）用消息回给页面——不经过 base64 搬运，
        /// 没有 50MB/300 文件截断，单文件失败（Word 占用等）全部收集可见。
        /// </summary>
        private async System.Threading.Tasks.Task HandleNativeFolderDropAsync(string[] paths)
        {
            try
            {
                if (Web.CoreWebView2 == null) { Diag("native drop: webview not ready"); return; }

                // 1) 当前会话 id：产品把它挂在会话区域的 data-conversation-session 属性上
                string sessionId = "";
                try
                {
                    var raw = await Web.CoreWebView2.ExecuteScriptAsync(
                        "(function(){var el=document.querySelector('[data-conversation-session]');" +
                        "return el?(el.getAttribute('data-conversation-session')||''):''})()");
                    sessionId = System.Text.Json.JsonSerializer.Deserialize<string>(raw) ?? "";
                }
                catch (Exception ex) { Diag("session-id probe failed: " + ex.Message); }

                // 2) 工作区根：会话 cwd → 已登记工作区（精确匹配，不创建）
                string targetRoot;
                string route;   // workspace / session-cwd / no-session / cwd-unresolved
                Services.SessionCwd cwdInfo = null;
                if (!string.IsNullOrWhiteSpace(sessionId))
                    cwdInfo = Services.FolderDropImport.ResolveSessionCwd(_inst.Home, sessionId);
                if (cwdInfo != null && !string.IsNullOrWhiteSpace(cwdInfo.Cwd) && Directory.Exists(cwdInfo.Cwd))
                {
                    targetRoot = cwdInfo.Cwd;
                    route = cwdInfo.RegisteredWorkspace ? "workspace" : "session-cwd";
                }
                else
                {
                    targetRoot = DroppedRoot();
                    route = string.IsNullOrWhiteSpace(sessionId) ? "no-session" : "cwd-unresolved";
                }
                Diag("native drop target: session=" + (string.IsNullOrWhiteSpace(sessionId) ? "?" : sessionId)
                     + " cwd=" + (cwdInfo == null || string.IsNullOrEmpty(cwdInfo.Cwd) ? "?" : cwdInfo.Cwd)
                     + (cwdInfo != null && cwdInfo.RegisteredWorkspace ? " (registered workspace)" : "")
                     + " route=" + route + " root=" + targetRoot);

                // 3) 让页面先显示「正在复制」（大文件夹可能要几秒）
                ReplyJson(new { type = "dsh-folder-copy-start", count = paths.Length, route,
                    targetRoot = targetRoot.Replace('/', '\\') });

                // 4) 后台线程递归复制（别冻 UI）
                var result = await System.Threading.Tasks.Task.Run(
                    () => Services.FolderDropImport.ImportDrops(paths, targetRoot));

                // 5) 结果回页面（async 续体已回到 UI 线程）
                Diag("native drop done: " + result.CopiedFiles + " file(s), " + result.CopiedBytes + " bytes -> " + targetRoot
                     + (result.AnyProblem ? " | failures=" + result.Failures.Count + " skipped=" + result.Skipped.Count
                        + (result.Error != null ? " error=" + result.Error : "") : ""));
                foreach (var f in result.Failures) Diag("  drop-failure: " + f);
                foreach (var s in result.Skipped) Diag("  drop-skipped: " + s);
                ReplyJson(new
                {
                    type = "dsh-folder-copy-result",
                    route,
                    targetRoot = targetRoot.Replace('/', '\\'),
                    destinations = result.Destinations.Select(d => d.Replace('/', '\\')).ToArray(),
                    copied = result.CopiedFiles,
                    bytes = result.CopiedBytes,
                    failureCount = result.Failures.Count,
                    failures = result.Failures.Take(10).ToArray(),
                    skippedCount = result.Skipped.Count,
                    skipped = result.Skipped.Take(5).ToArray(),
                    error = result.Error,
                });
            }
            catch (Exception ex)
            {
                Diag("native drop failed: " + ex.Message);
                try { ReplyJson(new { type = "dsh-folder-copy-result", route = "error", error = ex.Message }); } catch { }
            }
        }

        private void ReplyJson(object payload)
        {
            try { Web.CoreWebView2?.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(payload)); }
            catch (Exception ex) { Diag("reply json failed: " + ex.Message); }
        }

        internal static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));
    }
}
