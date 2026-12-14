// dsh-manager：文件夹拖入 → 宿主原生接管 OLE drop → 递归复制进当前会话的工作区文件夹。
//
// 工作原理（原生路径，不经过页面 base64 搬运）：
//   1. 拖动过程中一出现目录，页面就通知宿主接管（dsh-folder-drag on:1）；
//   2. 宿主临时把 WebView2 的 AllowExternalDrop 设为 false，OLE 把 drop 路由给管理器窗口；
//   3. 宿主从 DataFormats.FileDrop 拿到源目录的真实绝对路径，解析 webview 当前会话的
//      工作区根，把整个目录递归复制进 <工作区根>\<源文件夹原名>（同名冲突自动改名，不覆盖）；
//   4. 宿主把结果（dsh-folder-copy-start / dsh-folder-copy-result）发回页面，
//      页面把 @"<目的地>/" 写进输入框，并 toast 完整路径、文件数与失败清单。
//
// 兜底：
//   - 宿主接管不可用（纯浏览器 / 接管开关没生效）：保留旧桥 __DSH_HOST_PATHS__（目录只给名字），
//     由产品自己的拖放处理，并通知宿主记录 fallback；
//   - 定位不到会话/工作区：宿主复制到中转区 %LOCALAPPDATA%\dsh-manager\dropped\，toast 会说明。
//
// 没有文件数/字节数上限：复制发生在宿主本地磁盘，旧方案 50MB/300 文件的静默截断已移除；
// 单文件失败（Word 占用等）由宿主收集，toast 与 web.log 里都列得出。
(function () {
  if (window.__dshHostPaths) return;
  window.__dshHostPaths = true;

  var dirNames = Object.create(null);  // name -> true（本次拖动里出现过的目录）
  var takeoverSent = false;            // 本次拖动是否已请宿主接管

  function hostBridge() {
    try {
      if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) return window.chrome.webview;
    } catch (e) {}
    return null;
  }

  function hasDirectory(dataTransfer) {
    try {
      if (!dataTransfer || !dataTransfer.items) return false;
      for (var i = 0; i < dataTransfer.items.length; i++) {
        var it = dataTransfer.items[i];
        if (!it || it.kind !== 'file' || typeof it.webkitGetAsEntry !== 'function') continue;
        var entry = null;
        try { entry = it.webkitGetAsEntry(); } catch (e) { entry = null; }
        if (entry && entry.isDirectory) return true;
      }
    } catch (e) {}
    return false;
  }

  function remember(dataTransfer) {
    try {
      if (!dataTransfer || !dataTransfer.items) return;
      for (var i = 0; i < dataTransfer.items.length; i++) {
        var it = dataTransfer.items[i];
        if (!it || it.kind !== 'file' || typeof it.webkitGetAsEntry !== 'function') continue;
        var entry = null;
        try { entry = it.webkitGetAsEntry(); } catch (e) { entry = null; }
        if (!entry || !entry.isDirectory) continue;
        if (entry.name) dirNames[entry.name] = true;
      }
    } catch (e) {}
  }

  // 旧桥：目录只给名字（宿主没接管时的兜底；兼容纯浏览器场景）
  window.__DSH_HOST_PATHS__ = {
    pathFor: function (file) {
      try {
        if (file && dirNames[file.name]) return String(file.name);
      } catch (e) {}
      return '';
    },
  };

  function notifyTakeover(on) {
    var br = hostBridge();
    if (!br) return;
    try { br.postMessage(JSON.stringify({ type: 'dsh-folder-drag', on: on ? 1 : 0 })); } catch (e) {}
  }

  // ───────────────────────── 工具函数 ─────────────────────

  function toast(txt, ms) {
    try {
      var el = document.createElement('div');
      el.textContent = txt;
      el.style.cssText = 'position:fixed;left:50%;bottom:64px;transform:translateX(-50%);z-index:99999;' +
        'max-width:70vw;background:rgba(30,30,30,.92);color:#fff;font-size:12px;line-height:1.5;padding:8px 14px;' +
        'border-radius:10px;pointer-events:none;opacity:0;transition:opacity .18s ease;word-break:break-all;' +
        'white-space:pre-wrap;';
      document.body.appendChild(el);
      requestAnimationFrame(function () { el.style.opacity = '1'; });
      setTimeout(function () {
        el.style.opacity = '0';
        setTimeout(function () { try { el.remove(); } catch (e) {} }, 240);
      }, ms || 2600);
    } catch (e) {}
  }

  function fmtBytes(n) {
    n = Number(n) || 0;
    if (n >= 1024 * 1024) return (n / 1024 / 1024).toFixed(1) + ' MB';
    if (n >= 1024) return (n / 1024).toFixed(0) + ' KB';
    return n + ' B';
  }

  // 产品在 dragenter/dragover 上维护一个 dragDepth 计数器；OLE 接管后产品收不到我们的
  // drop，它的遮罩可能一直挂着。补发一次「拖出窗口」的 dragleave 让它 reset。
  function resetProductDropOverlay() {
    try {
      var dt = new DataTransfer();
      dt.items.add(new File([''], 'dsh-placeholder.txt', { type: 'text/plain' }));
      var ev = new DragEvent('dragleave', {
        bubbles: true, cancelable: true, dataTransfer: dt, clientX: -5, clientY: -5,
      });
      document.documentElement.dispatchEvent(ev);
    } catch (e) {}
  }

  // ───────────────────────── 宿主消息 ─────────────────────

  function routeLabel(route) {
    if (route === 'workspace') return '工作区';
    if (route === 'session-cwd') return '会话目录（未登记为工作区）';
    if (route === 'no-session') return '未打开会话，无法定位工作区，已复制到中转区';
    if (route === 'cwd-unresolved') return '无法解析会话工作目录，已复制到中转区';
    return '复制未完成';
  }

  function showCopyResult(d) {
    if (d.error) { toast('文件夹复制失败：' + d.error, 6000); return; }
    var dests = Array.isArray(d.destinations) ? d.destinations : [];
    if (!dests.length) {
      toast('没有文件被复制（' + routeLabel(d.route) +
        (d.targetRoot ? '；' + d.targetRoot : '') + '）', 6000);
      return;
    }
    // 把复制目的地写进输入框（复制了几个目录就插几个引用）
    insertIntoComposer(buildInsertText(dests));
    // toast：完整目标路径 + 实际文件数 + 失败清单
    var shown = dests.slice(0, 2).join('\n');
    if (dests.length > 2) shown += '\n… 共 ' + dests.length + ' 个目录';
    var txt = '已复制 ' + (d.copied || 0) + ' 个文件（' + fmtBytes(d.bytes) + '）→ ' +
      routeLabel(d.route) + '\n' + shown;
    if (d.failureCount > 0) {
      txt += '\n' + d.failureCount + ' 个文件复制失败：';
      var list = Array.isArray(d.failures) ? d.failures : [];
      for (var i = 0; i < list.length; i++) txt += '\n  - ' + list[i];
      if (d.failureCount > list.length) txt += '\n  … 完整清单见管理器 web.log';
    }
    if (d.skippedCount > 0) txt += '\n另有 ' + d.skippedCount + ' 项被跳过（详见 web.log）';
    toast(txt, d.failureCount > 0 || d.skippedCount > 0 ? 9000 : 4500);
  }

  try {
    window.chrome.webview.addEventListener('message', function (ev) {
      var d = ev && ev.data;
      if (!d || !d.type) return;
      if (d.type === 'dsh-folder-takeover-end') { takeoverSent = false; return; }
      if (d.type === 'dsh-folder-copy-start') {
        takeoverSent = false;
        resetProductDropOverlay();
        toast(d.route === 'workspace' || d.route === 'session-cwd'
          ? '正在复制文件夹到工作区…'
          : '正在复制文件夹（定位不到工作区，将放入中转区）…', 5000);
        return;
      }
      if (d.type === 'dsh-folder-copy-result') {
        takeoverSent = false;
        resetProductDropOverlay();
        showCopyResult(d);
        return;
      }
    });
  } catch (e) {}

  // 把文本写进 Lexical 输入框（focus + 合成点击 + execCommand）。
  // mention 文本：引号必须闭合（`@"C:\…\目录/"`），否则引用渲染会把后面手打的文字
  // 当成路径的一部分。末尾留一个空格，用户接着打字也不会粘进引用里。
  function mention(p) {
    return '@"' + String(p).replace(/"/g, '') + '/" ';
  }

  function buildInsertText(dests) {
    var lead = '';
    try {
      var input = document.querySelector('[data-composer-input]');
      var cur = input ? (input.textContent || '') : '';
      if (cur && !/\s$/.test(cur)) lead = ' ';
    } catch (e) {}
    var out = lead;
    for (var i = 0; i < dests.length; i++) out += mention(dests[i]);
    return out;
  }

  function insertIntoComposer(txt) {
    var input = document.querySelector('[data-composer-input]');
    if (!input) { copyFallback(txt); return; }
    try { input.focus(); } catch (e) {}
    try {
      var r = input.getBoundingClientRect();
      var opts = { bubbles: true, cancelable: true, clientX: r.right - 12, clientY: r.bottom - 12, button: 0, buttons: 1, composed: true };
      try { input.dispatchEvent(new PointerEvent('pointerdown', opts)); } catch (e) {}
      input.dispatchEvent(new MouseEvent('mousedown', opts));
      try { input.dispatchEvent(new PointerEvent('pointerup', opts)); } catch (e) {}
      input.dispatchEvent(new MouseEvent('mouseup', opts));
      input.dispatchEvent(new MouseEvent('click', opts));
      var sel = window.getSelection(), range = document.createRange();
      range.selectNodeContents(input);
      range.collapse(false);
      sel.removeAllRanges();
      sel.addRange(range);
    } catch (e) {}
    try { document.execCommand('insertText', false, txt); } catch (e) {}
    setTimeout(function () {
      var ok = false;
      try { ok = (document.querySelector('[data-composer-input]').textContent || '').indexOf(txt.trim()) >= 0; } catch (e) {}
      if (!ok) copyFallback(txt);
    }, 260);
  }

  function copyFallback(txt) {
    try { navigator.clipboard.writeText(txt); } catch (e) {}
    toast('已复制路径，在输入框里 Ctrl+V 粘贴');
  }

  // ───────────────────────── 拖动生命周期 ─────────────────────

  // 捕获阶段：先记下这次拖动里哪些是目录；一出现目录就请宿主接管 OLE drop，
  // 宿主拿到真实绝对路径后直接递归复制（页面不再读文件内容）。
  document.addEventListener('dragenter', function (e) {
    remember(e.dataTransfer);
    if (!takeoverSent && hostBridge() && hasDirectory(e.dataTransfer)) {
      takeoverSent = true;
      notifyTakeover(true);   // 宿主把 AllowExternalDrop 关掉，接手 OLE drop
    }
  }, true);

  document.addEventListener('dragover', function (e) { remember(e.dataTransfer); }, true);

  document.addEventListener('dragleave', function (e) {
    // 只在「拖出整个窗口」时收手，窗口内元素之间的 leave 不算
    if (e.relatedTarget === null || e.target === document.documentElement) {
      if (takeoverSent) { takeoverSent = false; notifyTakeover(false); }
      setTimeout(function () { dirNames = Object.create(null); }, 1500);
    }
  }, true);

  document.addEventListener('drop', function (e) {
    remember(e.dataTransfer);
    if (takeoverSent) {
      // 请过接管、drop 却仍落在页面（开关没来得及生效）：通知宿主恢复并记日志，
      // 然后放行给产品自己的拖放（目录只给名字的旧桥兜底）。
      takeoverSent = false;
      notifyTakeover(false);
      var br = hostBridge();
      try { br.postMessage(JSON.stringify({ type: 'dsh-folder-drop-fallback' })); } catch (e2) {}
      resetProductDropOverlay();
    }
    setTimeout(function () { dirNames = Object.create(null); }, 1500);
  }, true);
})();
