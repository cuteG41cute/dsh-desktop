// dsh-manager：文件夹拖入 → 页面在 drop 阶段拦截 → 宿主用 DragOver 捕获的源路径递归复制进工作区。
//
// 工作原理（2026-12-14 实测诊断确认）：
//   - WebView2 的 webkitGetAsEntry() 在 dragenter 阶段返回 null，drop 阶段才可用；
//     所以目录判定只能在 drop 做（旧版「dragenter 就请宿主接管 OLE drop」因此永远发不出）。
//   - 即使 AllowExternalDrop=true，OLE 仍会把 DragOver 路由给管理器窗口（WebView2 只吞 Drop）：
//     宿主在 WPF DragOver 里就能捕获完整源路径，不必翻开关、不影响 WebView2 收 drop。
//   流程：
//   1. 页面在 document capture 阶段拦 drop 事件（产品自己的处理器在 bubble 阶段，收不到）；
//   2. 仅当拖入里有目录（dirs>0）：preventDefault + stopPropagation
//      （避免产品把文件夹挂成指向桌面源路径的附件 chip），再 postMessage
//      dsh-folder-drop 给宿主；
//   3. 宿主用 DragOver 捕获的源路径（≤15 秒内新鲜）解析当前会话的工作区根，
//      递归复制进 <工作区根>\<源文件夹原名>（同名冲突自动改名，绝不覆盖）；
//   4. 宿主回 dsh-folder-copy-start / dsh-folder-copy-result，页面把 @"<目的地>/"
//      写进输入框，toast 完整路径、文件数与失败清单。
//
//   - 纯文件拖入（dirs=0）一律放行，产品自己的文件上传不受影响。
//   - 兜底：宿主拿不到新鲜源路径时不静默——页面 toast「已识别文件夹，但没拿到源路径，
//     请再拖一次」，同时宿主把 AllowExternalDrop 翻成 false，下一次拖拽走原生 OLE Drop
//     （OnWebWindowDrop，第二道保险）。
//   - 定位不到会话/工作区：宿主复制到中转区 %LOCALAPPDATA%\dsh-manager\dropped\，toast 会说明。
//
// 没有文件数/字节数上限：复制发生在宿主本地磁盘，旧方案 50MB/300 文件的静默截断已移除；
// 单文件失败（Word 占用等）由宿主收集，toast 与 web.log 里都列得出。
(function () {
  if (window.__dshHostPaths) return;
  window.__dshHostPaths = true;

  var dirNames = Object.create(null);  // name -> true（本次拖动里出现过的目录名，供旧桥兜底）
  var diagOnce = false;                // 本次拖动只打一条详细诊断，避免刷屏

  // ───────────── 诊断（本轮保留，验证通过后精简）：链路每一环往 web.log 打一条 ─────────────

  function diag(obj) {
    try {
      var br = hostBridge();
      if (!br) return;
      obj.type = 'dsh-folder-diag';
      br.postMessage(JSON.stringify(obj));
    } catch (e) {}
  }

  function describeTransfer(dt) {
    var out = { items: 0, kinds: [], dirs: 0, entryMissing: 0 };
    try {
      if (!dt || !dt.items) { out.note = 'no-dataTransfer-or-items'; return out; }
      out.items = dt.items.length;
      for (var i = 0; i < dt.items.length; i++) {
        var it = dt.items[i];
        if (!it) { out.kinds.push('null-item'); continue; }
        out.kinds.push(it.kind + (it.type ? ':' + it.type : ''));
        if (it.kind !== 'file') continue;
        if (typeof it.webkitGetAsEntry !== 'function') { out.entryMissing++; continue; }
        var entry = null;
        try { entry = it.webkitGetAsEntry(); } catch (e2) { out.entryErr = String(e2); }
        if (!entry) { out.entryMissing++; continue; }
        if (entry.isDirectory) out.dirs++;
      }
    } catch (e) { out.note = String(e); }
    return out;
  }

  function hostBridge() {
    try {
      if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) return window.chrome.webview;
    } catch (e) {}
    return null;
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

  // 旧桥：产品靠 __DSH_HOST_PATHS__ 判断「桌面端」。新流程里目录 drop 一定被我们在
  // capture 阶段拦下（产品根本收不到），pathFor 只给名字仅作历史兼容兜底。
  window.__DSH_HOST_PATHS__ = {
    pathFor: function (file) {
      try {
        if (file && dirNames[file.name]) return String(file.name);
      } catch (e) {}
      return '';
    },
  };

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

  // 产品在 dragenter/dragover 上维护一个 dragDepth 计数器；接管期间它的遮罩可能一直挂着。
  // 补发一次「拖出窗口」的 dragleave 让它 reset。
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
    // 把复制目的地写进输入框（复制了几个目录就插几个 @"…/" 引用）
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
      if (String(d.type).indexOf('dsh-folder') === 0) diag({ phase: 'host-msg', type: d.type });
      if (d.type === 'dsh-folder-takeover-end') return;   // 旧接管协议残留：页面不再请求接管，忽略即可
      if (d.type === 'dsh-folder-copy-start') {
        resetProductDropOverlay();
        toast(d.route === 'workspace' || d.route === 'session-cwd'
          ? '正在复制文件夹到工作区…'
          : '正在复制文件夹（定位不到工作区，将放入中转区）…', 5000);
        return;
      }
      if (d.type === 'dsh-folder-copy-result') {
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

  // dragenter：只打诊断，**不判定目录、不请宿主接管**——
  // webkitGetAsEntry() 在这个阶段永远返回 null（实测 entryMissing=1），
  // 旧版在这里判定导致接管请求永远发不出去。目录判定必须等到 drop。
  document.addEventListener('dragenter', function (e) {
    if (!diagOnce) {
      diagOnce = true;
      var d = describeTransfer(e.dataTransfer);
      d.phase = 'dragenter';
      d.bridge = !!hostBridge();
      diag(d);
    }
  }, true);

  document.addEventListener('dragleave', function (e) {
    // 只在「拖出整个窗口」时收手，窗口内元素之间的 leave 不算
    if (e.relatedTarget === null || e.target === document.documentElement) {
      diag({ phase: 'dragleave-outside' });
      setTimeout(function () { dirNames = Object.create(null); }, 1500);
      diagOnce = false;
    }
  }, true);

  // drop（capture 阶段；产品自己的处理器挂在 bubble 阶段，stopPropagation 后收不到）：
  //   - 含目录（dirs>0）：拦截 + 通知宿主用 DragOver 捕获的源路径复制到工作区；
  //   - 纯文件（dirs=0）：一律放行，产品自己的文件上传不受影响。
  document.addEventListener('drop', function (e) {
    var d = describeTransfer(e.dataTransfer);
    d.phase = 'drop';
    diag(d);
    if (d.dirs > 0) {
      remember(e.dataTransfer);
      try { e.preventDefault(); } catch (e1) {}
      try { e.stopPropagation(); } catch (e1) {}
      resetProductDropOverlay();
      var br = hostBridge();
      if (br) {
        try {
          br.postMessage(JSON.stringify({ type: 'dsh-folder-drop', dirs: d.dirs, items: d.items }));
        } catch (e2) { diag({ phase: 'drop-post-failed', err: String(e2) }); }
      } else {
        toast('宿主桥不可用，无法复制文件夹');
      }
    }
    setTimeout(function () { dirNames = Object.create(null); }, 1500);
    diagOnce = false;
  }, true);

  diag({ phase: 'init', bridge: !!hostBridge(), frames: window.length, href: String(location.href).slice(0, 120) });
})();
