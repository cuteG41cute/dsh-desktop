// dsh-manager：让「文件夹拖入」拿到**真实绝对路径**。
//
// 背景：浏览器/WebView2 的 DataTransfer 永远不暴露被拖文件的绝对路径，
// 产品前端（dsh-client-ui-conversation）的做法是：
//   const bridge = globalThis.__DSH_HOST_PATHS__;   // 桌面壳注入的“文件→路径”桥
//   const path = bridge?.pathFor(file) ?? "";        // 目录必须有非空路径
//   → relativizeToCwd(path, cwd) → @相对路径/
// 以前我们只给得出文件夹**名字**（工作区内的文件夹刚好能用，工作区外的就成了
// @名字/，模型根本找不到）。
//
// 现在分两条路：
//   A. 有宿主（WebView2 的 chrome.webview）——拖拽里一出现目录，就通知宿主「接管」：
//      宿主把 AllowExternalDrop 关掉，OLE 把 drop 交给 WPF 窗口，宿主拿到**真实路径**，
//      再调 window.__dshNativeDropPaths([...]) 把 @"C:\…\目录/" 插进输入框。
//   B. 没宿主 / 宿主没接管成功——保持旧行为（__DSH_HOST_PATHS__ 只给名字）。
(function () {
  if (window.__dshHostPaths) return;
  window.__dshHostPaths = true;

  var dirNames = Object.create(null);   // name -> true（本次拖动里出现过的目录）
  var takeoverSent = false;             // 本次拖动是否已请宿主接管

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
        var name = entry.name || '';
        if (!name) continue;
        dirNames[name] = true;
      }
    } catch (e) {}
  }

  function notifyTakeover(on) {
    var br = hostBridge();
    if (!br) return;
    try { br.postMessage(JSON.stringify({ type: 'dsh-folder-drag', on: on ? 1 : 0 })); } catch (e) {}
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

  // ───────────────────────── 宿主原生接管后的入口 ─────────────────────────
  // 宿主调用：window.__dshNativeDropPaths([{path:'C:\\x\\目录',dir:true}, …])
  // 把绝对路径格式化成产品认识的 @"…" 引用，插进会话输入框。
  window.__dshNativeDropPaths = function (items) {
    try {
      var list = Array.isArray(items) ? items : [];
      var tokens = [];
      for (var i = 0; i < list.length; i++) {
        var p = String((list[i] && list[i].path) || '');
        if (!p) continue;
        var dir = !!(list[i] && list[i].dir);
        // 统一成产品 formatFileMention 的写法：
        //   目录：@"C:\…\目录/   （引号故意不闭合，和官方拖拽行为一致）
        //   文件：@"C:\…\文件"
        if (dir) tokens.push('@"' + p.replace(/"/g, '') + '/');
        else tokens.push('@"' + p.replace(/"/g, '') + '"');
      }
      if (tokens.length === 0) return;
      insertIntoComposer(tokens.join(' '));
    } catch (e) {}
  };

  // 往 Lexical 输入框里写文本。坑：Lexical 按**自己的选区**处理输入，光 focus() 不够，
  // 得先在末尾合成一次真实点击建立内部选区，再走 execCommand('insertText')；
  // 拖放处理期间编辑命令会被忽略，所以调用方要延后到下一个宏任务。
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
      else note('已把文件夹真实路径写进输入框');
    }, 260);
  }

  function copyFallback(txt) {
    try { navigator.clipboard.writeText(txt); } catch (e) {}
    note('已复制路径，在输入框里 Ctrl+V 粘贴');
  }

  function note(txt) {
    try {
      var el = document.createElement('div');
      el.textContent = txt;
      el.style.cssText = 'position:fixed;left:50%;bottom:64px;transform:translateX(-50%);z-index:99999;' +
        'background:rgba(30,30,30,.92);color:#fff;font-size:12px;line-height:1.4;padding:6px 12px;border-radius:999px;' +
        'pointer-events:none;opacity:0;transition:opacity .18s ease;';
      document.body.appendChild(el);
      requestAnimationFrame(function () { el.style.opacity = '1'; });
      setTimeout(function () {
        el.style.opacity = '0';
        setTimeout(function () { try { el.remove(); } catch (e) {} }, 240);
      }, 1800);
    } catch (e) {}
  }

  // ───────────────────────── 拖动生命周期 ─────────────────────────
  // 捕获阶段：先记下这次拖动里哪些是目录（产品的 drop 处理在冒泡阶段读桥）。
  document.addEventListener('dragenter', function (e) {
    remember(e.dataTransfer);
    if (!takeoverSent && hostBridge() && hasDirectory(e.dataTransfer)) {
      takeoverSent = true;
      notifyTakeover(true);          // 宿主把 AllowExternalDrop 关掉，接手 OLE drop
    }
  }, true);

  document.addEventListener('dragover', function (e) { remember(e.dataTransfer); }, true);

  document.addEventListener('dragleave', function (e) {
    // 只在「拖出整个窗口」时收手，窗口内元素之间的 leave 不算
    if (e.relatedTarget === null || e.target === document.documentElement) {
      if (takeoverSent) { takeoverSent = false; notifyTakeover(false); }
    }
  }, true);

  document.addEventListener('drop', function (e) {
    remember(e.dataTransfer);
    if (takeoverSent) { takeoverSent = false; notifyTakeover(false); }   // 宿主没接住时的兜底
    setTimeout(function () { dirNames = Object.create(null); }, 1500);
  }, true);
})();
