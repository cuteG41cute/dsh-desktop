// dsh-manager：文件夹拖入的两种落地方式。
//
// 背景：浏览器/WebView2 的 DataTransfer 永远不暴露被拖文件的绝对路径，
// 产品前端（dsh-client-ui-conversation）的做法是：
//   const bridge = globalThis.__DSH_HOST_PATHS__;   // 桌面壳注入的“文件→路径”桥
//   const path = bridge?.pathFor(file) ?? "";        // 目录必须有非空路径
//   → relativizeToCwd(path, cwd) → @相对路径/
// 以前我们只给得出文件夹**名字**（工作区内的文件夹刚好能用，工作区外的就成了
// @名字/，模型根本找不到）。
//
// 方案 A（现在的默认）：把拖入的文件夹**内容复制**到宿主的一个本地目录，
//   再把那份副本的**绝对路径**以 @"C:\…\副本/" 的形式写进输入框。
//   好处：不依赖 WebView2 的 OLE 行为，工作区外/内都一样能用；
//   代价：文件夹内容走一遍页面→宿主（有大小/数量上限：300 个文件、50MB）。
// 方案 B（纯浏览器 / 没有宿主时）：退回旧的 __DSH_HOST_PATHS__，只给名字。
(function () {
  if (window.__dshHostPaths) return;
  window.__dshHostPaths = true;

  var MAX_FILES = 300;                 // 单个文件夹导入上限：文件数
  var MAX_BYTES = 50 * 1024 * 1024;    // 单个文件夹导入上限：总字节
  var BATCH_BYTES = 4 * 1024 * 1024;   // 每批发给宿主的 base64 体积上限

  var dirNames = Object.create(null);  // name -> true（本次拖动里出现过的目录）
  var pending = Object.create(null);   // token -> {files, rootName}
  var seq = 0;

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

  // 旧桥：目录只给名字（没有宿主时的兜底）
  window.__DSH_HOST_PATHS__ = {
    pathFor: function (file) {
      try {
        if (file && dirNames[file.name]) return String(file.name);
      } catch (e) {}
      return '';
    },
  };

  // ───────────────────── 方案 A：文件夹导入 ─────────────────────

  function readEntries(reader) {
    return new Promise(function (resolve, reject) {
      reader.readEntries(function (entries) { resolve(entries || []); }, reject);
    });
  }

  function entryFile(entry) {
    return new Promise(function (resolve, reject) {
      entry.file(resolve, reject);
    });
  }

  function readAsBase64(file) {
    return new Promise(function (resolve, reject) {
      var fr = new FileReader();
      fr.onload = function () {
        var s = String(fr.result || '');
        var comma = s.indexOf(',');
        resolve(comma >= 0 ? s.slice(comma + 1) : '');
      };
      fr.onerror = function () { reject(fr.error || new Error('read failed')); };
      fr.readAsDataURL(file);
    });
  }

  function toast(txt, ms) {
    try {
      var el = document.createElement('div');
      el.textContent = txt;
      el.style.cssText = 'position:fixed;left:50%;bottom:64px;transform:translateX(-50%);z-index:99999;' +
        'max-width:70vw;background:rgba(30,30,30,.92);color:#fff;font-size:12px;line-height:1.5;padding:8px 14px;' +
        'border-radius:10px;pointer-events:none;opacity:0;transition:opacity .18s ease;word-break:break-all;';
      document.body.appendChild(el);
      requestAnimationFrame(function () { el.style.opacity = '1'; });
      setTimeout(function () {
        el.style.opacity = '0';
        setTimeout(function () { try { el.remove(); } catch (e) {} }, 240);
      }, ms || 2600);
    } catch (e) {}
  }

  // 递归把拖入的文件夹读成 {rel, file}
  async function collectFiles(entries) {
    var out = [];
    var total = 0;
    async function walk(entry, prefix) {
      if (out.length >= MAX_FILES || total > MAX_BYTES) return;
      if (entry.isFile) {
        try {
          var f = await entryFile(entry);
          out.push({ rel: prefix + entry.name, file: f });
          total += f.size;
        } catch (e) {}
        return;
      }
      if (entry.isDirectory) {
        var reader = entry.createReader();
        for (;;) {
          var batch = await readEntries(reader);
          if (!batch.length) break;
          for (var i = 0; i < batch.length; i++) await walk(batch[i], prefix + entry.name + '/');
        }
      }
    }
    for (var i = 0; i < entries.length; i++) await walk(entries[i], '');
    return out;
  }

  async function sendFolderImport(entries) {
    var br = hostBridge();
    if (!br) return false;
    var files = await collectFiles(entries);
    if (!files.length) { toast('文件夹里没有可读取的文件'); return true; }
    var truncated = files.length >= MAX_FILES;
    var token = 'fold' + Date.now() + '-' + (seq++);
    var rootName = entries[0] && entries[0].name ? entries[0].name : 'folder';
    pending[token] = { rootName: rootName };

    toast('正在把文件夹复制到本地…');
    var batch = [];
    var batchBytes = 0;
    var sent = 0;
    for (var i = 0; i < files.length; i++) {
      var b64 = await readAsBase64(files[i].file);
      batch.push({ rel: files[i].rel, b64: b64 });
      batchBytes += b64.length;
      sent++;
      var isLast = i === files.length - 1;
      if (batchBytes >= BATCH_BYTES || isLast) {
        var msg = {
          type: 'dsh-folder-import',
          token: token,
          rootName: rootName,
          last: isLast,
          truncated: truncated,
          files: batch,
        };
        try { br.postMessage(JSON.stringify(msg)); } catch (e) {
          delete pending[token];
          toast('发送到宿主失败：' + (e && e.message ? e.message : e));
          return true;
        }
        batch = [];
        batchBytes = 0;
      }
    }
    return true;
  }

  // 宿主完成写入后回调（宿主用 PostWebMessageAsJson 发过来）
  try {
    window.chrome.webview.addEventListener('message', function (ev) {
      var d = ev && ev.data;
      if (!d || !d.type) return;
      if (d.type === 'dsh-folder-import-done') {
        delete pending[d.token];
        var p = String(d.rootPath || '');
        if (!p) { toast('宿主没有返回副本路径'); return; }
        insertIntoComposer('@"' + p + '/');
        toast('已复制 ' + (d.count || 0) + ' 个文件到 ' + p + (d.truncated ? '（超出上限，已截断）' : ''));
      } else if (d.type === 'dsh-folder-import-failed') {
        delete pending[d.token];
        toast('文件夹复制失败：' + (d.error || '未知错误'));
      }
    });
  } catch (e) {}

  // 把文本写进 Lexical 输入框（focus + 合成点击 + execCommand）
  function insertIntoComposer(txt) {
    var input = document.querySelector('[data-composer-input]');
    if (!input) { try { navigator.clipboard.writeText(txt); } catch (e) {} toast('已复制路径，在输入框里 Ctrl+V 粘贴'); return; }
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
      try { ok = (document.querySelector('[data-composer-input]').textContent || '').indexOf(txt) >= 0; } catch (e) {}
      if (!ok) {
        try { navigator.clipboard.writeText(txt); } catch (e) {}
        toast('已复制路径，在输入框里 Ctrl+V 粘贴');
      }
    }, 260);
  }

  // ───────────────────── 拖动生命周期 ─────────────────────
  document.addEventListener('dragenter', function (e) { remember(e.dataTransfer); }, true);
  document.addEventListener('dragover', function (e) { remember(e.dataTransfer); }, true);
  document.addEventListener('dragleave', function (e) {
    if (e.relatedTarget === null || e.target === document.documentElement) {
      setTimeout(function () { dirNames = Object.create(null); }, 1500);
    }
  }, true);

  document.addEventListener('drop', function (e) {
    var dt = e.dataTransfer;
    if (!dt) return;
    if (!hasDirectory(dt)) { remember(dt); return; }   // 普通文件：完全交给产品
    // 有文件夹：由我们接管（复制到本地副本 + 写绝对路径），别让产品再插一个只有名字的 @
    e.preventDefault();
    e.stopPropagation();
    if (e.stopImmediatePropagation) e.stopImmediatePropagation();

    var entries = [];
    try {
      for (var i = 0; i < dt.items.length; i++) {
        var it = dt.items[i];
        if (!it || it.kind !== 'file' || typeof it.webkitGetAsEntry !== 'function') continue;
        var en = it.webkitGetAsEntry();
        if (en && en.isDirectory) entries.push(en);
      }
    } catch (err) {}
    if (!entries.length) return;

    if (!hostBridge()) {
      toast('当前环境不支持文件夹复制（请在管理器窗口里拖入）');
      return;
    }
    // 拖放处理期间不能动 editor，延后到下一个宏任务
    setTimeout(function () {
      sendFolderImport(entries).catch(function (err) {
        toast('文件夹读取失败：' + (err && err.message ? err.message : err));
      });
    }, 50);
  }, true);
})();
