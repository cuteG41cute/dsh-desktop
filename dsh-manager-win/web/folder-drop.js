// dsh-manager：文件夹拖入 → 复制到本地副本 → 插入副本绝对路径。
//
// 背景：浏览器/WebView2 的 DataTransfer 永远不暴露被拖文件的绝对路径，
// 产品前端（dsh-client-ui-conversation）只认 __DSH_HOST_PATHS__ 给的“名字”。
// 方案：页面把文件夹内容递归读出来（≤300 个文件 / ≤50MB）分批发给管理器，
// 管理器写到 %LOCALAPPDATA%\dsh-manager\dropped\<名字>-<时间>\，
// 再把副本的绝对路径回给页面，页面写进输入框：@"C:\…\dropped\名字-时间/"
//
// 去重：复制前先发“指纹”（名字 + 文件清单 + 大小）给管理器；管理器索引里已有
// 同一个指纹且目录还在，就直接复用旧副本，不再重复复制。
(function () {
  if (window.__dshHostPaths) return;
  window.__dshHostPaths = true;

  var MAX_FILES = 300;                 // 单次导入上限：文件数
  var MAX_BYTES = 50 * 1024 * 1024;    // 单次导入上限：总字节
  var BATCH_BYTES = 4 * 1024 * 1024;   // 每批发给宿主的 base64 体积上限

  var dirNames = Object.create(null);  // name -> true（本次拖动里出现过的目录）
  var waiters = Object.create(null);   // token -> {resolve}：等宿主回 probe 结果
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

  // ───────────────────── 工具函数 ─────────────────────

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

  // 产品在 dragenter/dragover 上维护一个 dragDepth 计数器；我们拦掉 drop 后它的
  // 遮罩会一直挂着。补发一次「拖出窗口」的 dragleave 让它 reset。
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

  // 指纹：FNV-1a over "rel:size\n"（排序后），再拼上文件名和总数。
  function fingerPrint(rootName, files) {
    var lines = files.map(function (f) { return f.rel + ':' + f.file.size; }).sort();
    var h = 0x811c9dc5;
    for (var i = 0; i < lines.length; i++) {
      var s = lines[i];
      for (var j = 0; j < s.length; j++) {
        h ^= s.charCodeAt(j);
        h = (h + ((h << 1) + (h << 4) + (h << 7) + (h << 8) + (h << 24))) >>> 0;
      }
    }
    return rootName + '|' + files.length + '|' + h.toString(16);
  }

  // 等宿主对 probe 的答复
  function probeHost(token, payload) {
    return new Promise(function (resolve, reject) {
      waiters[token] = { resolve: resolve };
      var timer = setTimeout(function () {
        delete waiters[token];
        resolve(null);
      }, 5000);
      try {
        var br = hostBridge();
        br.postMessage(JSON.stringify(payload));
      } catch (e) {
        clearTimeout(timer);
        delete waiters[token];
        resolve(null);
      }
      waiters[token].timer = function () {
        clearTimeout(timer);
        delete waiters[token];
      };
    });
  }

  // ───────────────────── 导入主流程 ─────────────────────

  async function importFolders(entries) {
    var br = hostBridge();
    if (!br) { toast('当前环境不支持文件夹复制（请在管理器窗口里拖入）'); return; }

    var files = await collectFiles(entries);
    if (!files.length) { toast('文件夹里没有可读取的文件'); return; }

    var token = 'fold' + Date.now() + '-' + (seq++);
    var rootName = entries[0] && entries[0].name ? entries[0].name : 'folder';
    var truncated = files.length >= MAX_FILES;

    var probe = await probeHost(token, {
      type: 'dsh-folder-probe',
      token: token,
      rootName: rootName,
      sig: fingerPrint(rootName, files),
      count: files.length,
      totalBytes: files.reduce(function (sum, f) { return sum + f.file.size; }, 0),
    });

    var dirPath = probe && probe.dirPath ? String(probe.dirPath) : '';
    if (probe && probe.hit && dirPath) {
      // 同一文件夹之前导入过：直接复用旧副本
      insertIntoComposer(mentionText(dirPath));
      toast('这个文件夹之前已经复制过，直接复用旧副本（未重复复制）');
      return;
    }
    if (!dirPath) { toast('宿主没有分配副本目录'); return; }

    toast('正在复制文件夹到本地副本…');
    var batch = [];
    var batchBytes = 0;
    for (var i = 0; i < files.length; i++) {
      var b64 = await readAsBase64(files[i].file);
      batch.push({ rel: files[i].rel, b64: b64 });
      batchBytes += b64.length;
      var isLast = i === files.length - 1;
      if (batchBytes >= BATCH_BYTES || isLast) {
        try {
          br.postMessage(JSON.stringify({
            type: 'dsh-folder-import',
            token: token,
            dirPath: dirPath,
            last: isLast,
            truncated: truncated,
            files: batch,
          }));
        } catch (e) {
          toast('发送到宿主失败：' + (e && e.message ? e.message : e));
          return;
        }
        batch = [];
        batchBytes = 0;
      }
    }
  }

  // 宿主回包
  try {
    window.chrome.webview.addEventListener('message', function (ev) {
      var d = ev && ev.data;
      if (!d || !d.type) return;
      if (d.type === 'dsh-folder-probe-result') {
        var w = waiters[d.token];
        if (w) {
          var resolve = w.resolve;
          if (w.timer) w.timer();
          resolve({ hit: !!d.hit, dirPath: String(d.dirPath || '') });
        }
        return;
      }
      if (d.type === 'dsh-folder-import-done') {
        var p = String(d.rootPath || '');
        if (!p) { toast('宿主没有返回副本路径'); return; }
        insertIntoComposer(mentionText(p));
        toast('已复制 ' + (d.count || 0) + ' 个文件到 ' + p + (d.truncated ? '（超出上限，已截断）' : ''));
        return;
      }
      if (d.type === 'dsh-folder-import-failed') {
        toast('文件夹复制失败：' + (d.error || '未知错误'));
      }
    });
  } catch (e) {}

  // 把文本写进 Lexical 输入框（focus + 合成点击 + execCommand）
  // mention 文本：引号必须闭合（`@"C:\…\名字/"`），否则引用渲染会把后面手打的文字
  // 当成路径的一部分（`@"[^"\n]+"` 匹配不到闭合引号时会退化成 `@\S+`，把整句吞进去）。
  // 末尾再留一个空格，用户接着打字也不会粘进引用里。
  function mentionText(p) {
    var lead = '';
    try {
      var input = document.querySelector('[data-composer-input]');
      var cur = input ? (input.textContent || '') : '';
      if (cur && !/\s$/.test(cur)) lead = ' ';
    } catch (e) {}
    return lead + '@"' + p + '/" ';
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
      try { ok = (document.querySelector('[data-composer-input]').textContent || '').indexOf(txt) >= 0; } catch (e) {}
      if (!ok) copyFallback(txt);
    }, 260);
  }

  function copyFallback(txt) {
    try { navigator.clipboard.writeText(txt); } catch (e) {}
    toast('已复制路径，在输入框里 Ctrl+V 粘贴');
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
    // 有文件夹：我们接管（复制 + 写绝对路径），别让产品再插一个只有名字的 @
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

    // 产品的拖放遮罩靠它自己的 drop/dragleave 复位 —— 我们拦了 drop，得帮忙复位
    resetProductDropOverlay();
    setTimeout(function () {
      importFolders(entries).catch(function (err) {
        toast('文件夹读取失败：' + (err && err.message ? err.message : err));
      });
    }, 50);
  }, true);
})();
