namespace MuseLauncher.Core;

/// <summary>
/// Muse 页面任务状态探针脚本生成器（默认关闭，开启主任务面板后按需注入）：
/// - 闲置零轮询：平时仅在有元素节点插入时轻量防抖检测意外审批弹窗；仅在发起任务后按需开启 1.5s 轮询与 DOM 变更时间戳观察，完成后立即停表释放
/// - 零拷贝流观测：不调用 resp.clone()，仅代理页面实际消费的 body.getReader()，并拦截 EventSource.close() 与超时复位防计数泄漏
/// - 幂等启停控制（window.__museTaskProbe），关闭时移除监听并清理所有定时器与观察器
/// </summary>
public static class TaskProbeHelper
{
    public const string ScriptVersion = "1.2-launcher";

    public static string BuildSyncScript(bool enabled)
        => enabled ? BuildStartScript() : BuildStopScript();

    public static string BuildStopScript()
        => "(function(){try{if(window.__museTaskProbe&&typeof window.__museTaskProbe.stop==='function'){window.__museTaskProbe.stop();}}catch(e){}})();";

    public static string BuildStartScript() => CoreScript + "\nwindow.__museTaskProbe.start();";

    internal const string CoreScript = """
(function () {
  'use strict';

  var VERSION = '1.2-launcher';
  if (window.__museTaskProbe && window.__museTaskProbe.version === VERSION) {
    return;
  }
  if (window.__museTaskProbe && typeof window.__museTaskProbe.stop === 'function') {
    try { window.__museTaskProbe.stop(); } catch (e) {}
  }

  var POLL_MS = 1500;
  var MIN_ACTIVE_MS = 2500;
  var QUIET_COMPLETE_MS = 4500;
  var QUIET_FALLBACK_MS = 12000;
  var STREAM_STALE_MS = 30000;
  var IDLE_APPROVAL_DEBOUNCE_MS = 600;
  var RE_STOP_BTN = /^(stop|stop generating|停止|停止生成|取消生成|abort)$/i;
  var RE_SEND_BTN = /(send|submit|发送|提交|重试|重新生成|regenerate|retry|arrow-up|paper-plane)/i;
  var RE_REVIEW_WORD = /^(允许|允许一次|仅允许一次|始终允许|总是允许|永远允许|始终允许此站点|总是允许此站点|审核|批准|allow|allow once|always allow|always allow this site|approve|review)$/i;
  var RE_IGNORE_URL = /\.(js|css|png|jpg|jpeg|webp|svg|woff2?|ico|map)(\?|$)|telemetry|analytics|beacon|metrics|heartbeat|favicon/i;

  var running = false;
  var pollTimer = null;
  var domObserver = null;
  var idleApprovalObserver = null;
  var idleCheckTimer = null;
  var taskActive = false;
  var taskStartedAt = 0;
  var currentTaskUrl = '';
  var currentTitle = '';
  var reviewReportedForTask = false;
  var inFlightStreams = 0;
  var lastStreamActivityAt = 0;
  var lastDomChangedAt = 0;
  var lastObservedUrl = '';

  function norm(s) {
    return (s || '').replace(/\s+/g, ' ').trim();
  }

  function emit(payload) {
    if (!running || !payload || !payload.type) return;
    var msg = {
      __museTask: true,
      type: payload.type,
      url: payload.url || (window.location ? window.location.href : ''),
      title: payload.title || '',
      summary: payload.summary || ''
    };
    var raw = JSON.stringify(msg);
    try {
      if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
        window.chrome.webview.postMessage(raw);
        return;
      }
    } catch (e) {}
    try {
      if (window.MuseTask && typeof window.MuseTask.onTaskEvent === 'function') {
        window.MuseTask.onTaskEvent(raw);
      }
    } catch (e) {}
  }

  function isMuseApiUrl(url) {
    if (!url || typeof url !== 'string') return false;
    if (RE_IGNORE_URL.test(url)) return false;
    if (url.charAt(0) === '/') return true;
    try {
      var u = new URL(url, window.location.href);
      var h = (u.hostname || '').toLowerCase();
      return h === 'muse.ai' || h.endsWith('.muse.ai') || h === 'meta.ai' || h.endsWith('.meta.ai');
    } catch (e) {
      return false;
    }
  }

  function proxyStreamReader(body) {
    if (!body || body.__museReaderWrapped || typeof body.getReader !== 'function') return;
    try {
      body.__museReaderWrapped = true;
      var origGetReader = body.getReader;
      body.getReader = function () {
        var reader = origGetReader.apply(this, arguments);
        if (!reader || reader.__museStreamProxied || typeof reader.read !== 'function') return reader;
        try {
          reader.__museStreamProxied = true;
          var active = true;
          inFlightStreams += 1;
          lastStreamActivityAt = Date.now();
          var finishReader = function () {
            if (!active) return;
            active = false;
            inFlightStreams = Math.max(0, inFlightStreams - 1);
            lastStreamActivityAt = Date.now();
          };
          var origRead = reader.read;
          reader.read = function () {
            lastStreamActivityAt = Date.now();
            return origRead.apply(this, arguments).then(function (res) {
              lastStreamActivityAt = Date.now();
              if (!res || res.done) finishReader();
              return res;
            }, function (err) {
              finishReader();
              throw err;
            });
          };
          if (typeof reader.cancel === 'function') {
            var origCancel = reader.cancel;
            reader.cancel = function () {
              finishReader();
              return origCancel.apply(this, arguments);
            };
          }
          if (typeof reader.releaseLock === 'function') {
            var origRelease = reader.releaseLock;
            reader.releaseLock = function () {
              finishReader();
              return origRelease.apply(this, arguments);
            };
          }
        } catch (e) {}
        return reader;
      };
    } catch (e) {}
  }

  function wrapNetworkOnce() {
    if (window.__museTaskNetWrapped) return;
    window.__museTaskNetWrapped = true;

    if (typeof window.fetch === 'function') {
      var origFetch = window.fetch;
      window.fetch = function (input, init) {
        var url = typeof input === 'string' ? input : (input && input.url) || '';
        var method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
        var track = running && method === 'POST' && isMuseApiUrl(url);
        var headerDone = false;
        var finishHeader = function () {
          if (headerDone) return;
          headerDone = true;
          inFlightStreams = Math.max(0, inFlightStreams - 1);
          lastStreamActivityAt = Date.now();
        };
        if (track) {
          inFlightStreams += 1;
          lastStreamActivityAt = Date.now();
        }
        var p = origFetch.apply(this, arguments);
        if (!track) return p;
        return p.then(function (resp) {
          finishHeader();
          if (running && resp && resp.body) {
            proxyStreamReader(resp.body);
          }
          return resp;
        }, function (err) {
          finishHeader();
          throw err;
        });
      };
    }

    if (typeof window.EventSource === 'function') {
      var OrigES = window.EventSource;
      window.EventSource = function (url, cfg) {
        var es = new OrigES(url, cfg);
        if (running && isMuseApiUrl(String(url || ''))) {
          inFlightStreams += 1;
          lastStreamActivityAt = Date.now();
          var done = false;
          var finish = function () {
            if (done) return;
            done = true;
            inFlightStreams = Math.max(0, inFlightStreams - 1);
            lastStreamActivityAt = Date.now();
          };
          es.addEventListener('message', function () { lastStreamActivityAt = Date.now(); });
          es.addEventListener('error', finish);
          if (typeof es.close === 'function') {
            var origClose = es.close;
            es.close = function () {
              finish();
              return origClose.apply(this, arguments);
            };
          }
        }
        return es;
      };
      window.EventSource.prototype = OrigES.prototype;
    }
  }

  function composerValue(el) {
    if (!el) return '';
    if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') return norm(el.value);
    return norm(el.textContent);
  }

  function findComposerNear(el) {
    var node = el;
    for (var d = 0; d < 6 && node && node.nodeType === 1; d++) {
      if (node.querySelector) {
        var box = node.querySelector('textarea, [contenteditable="true"], [role="textbox"]');
        if (box) return composerValue(box);
      }
      node = node.parentElement;
    }
    var fallback = document.querySelector('textarea, [contenteditable="true"][role="textbox"], [contenteditable="true"]');
    return composerValue(fallback);
  }

  function isVisibleControl(el) {
    if (!el || !el.isConnected || !el.getClientRects) return false;
    var r = el.getBoundingClientRect();
    if (!r || r.width <= 0 || r.height <= 0) return false;
    if (el.disabled || el.getAttribute('aria-disabled') === 'true') return false;
    return true;
  }

  function hasVisibleStopButton() {
    var btns = document.querySelectorAll('button, [role="button"]');
    for (var i = 0; i < btns.length; i++) {
      var b = btns[i];
      if (!isVisibleControl(b)) continue;
      var t = norm(b.textContent);
      var lbl = norm(b.getAttribute('aria-label') || b.getAttribute('title') || '');
      if ((t && RE_STOP_BTN.test(t)) || (lbl && RE_STOP_BTN.test(lbl))) return true;
    }
    return false;
  }

  function hasVisibleApprovalPrompt() {
    var arrows = document.querySelectorAll('button[aria-label*="更多允许选项"], button[aria-label*="more allow" i]');
    for (var a = 0; a < arrows.length; a++) {
      if (isVisibleControl(arrows[a])) return true;
    }
    var cards = document.querySelectorAll('[role="group"][aria-label*="批准请求"], [role="group"][aria-label*="审批请求"], [role="group"][aria-label*="approval request" i], section[aria-label="需要审核"], section[aria-label*="Needs review" i]');
    for (var c = 0; c < cards.length; c++) {
      var cardBtns = cards[c].querySelectorAll('button, [role="button"]');
      for (var j = 0; j < cardBtns.length; j++) {
        if (isVisibleControl(cardBtns[j])) return true;
      }
    }
    var scopes = document.querySelectorAll('[role="dialog"], [role="alertdialog"], [class*="modal"], [class*="dialog"], [class*="panel"], [class*="approval"], [class*="permission"], [class*="banner"]');
    for (var s = 0; s < scopes.length; s++) {
      var btns = scopes[s].querySelectorAll('button, [role="button"]');
      for (var i = 0; i < btns.length; i++) {
        var b = btns[i];
        if (!isVisibleControl(b)) continue;
        var t = norm(b.textContent).replace(/[▾⌄▼∨⌵▽]/g, '').trim();
        if (t && RE_REVIEW_WORD.test(t)) return true;
      }
    }
    return false;
  }

  function extractLastSnippet() {
    var main = document.querySelector('main') || document.body;
    if (!main || !main.querySelectorAll) return '';
    var blocks = main.querySelectorAll('article, [data-message-author-role="assistant"], [class*="assistant"], [class*="message"], p');
    for (var i = blocks.length - 1; i >= 0; i--) {
      var t = norm(blocks[i].textContent);
      if (t && t.length >= 6 && t !== currentTitle) {
        return t.length > 80 ? t.slice(0, 80) : t;
      }
    }
    return '';
  }

  function stopActiveTracking() {
    if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
    if (domObserver) { try { domObserver.disconnect(); } catch (e) {} domObserver = null; }
  }

  function startActiveTracking() {
    if (!running) return;
    if (!pollTimer) {
      pollTimer = setInterval(poll, POLL_MS);
    }
    if (!domObserver && typeof MutationObserver === 'function') {
      try {
        var root = document.body || document.querySelector('main') || document.documentElement;
        if (root) {
          domObserver = new MutationObserver(function () {
            lastDomChangedAt = Date.now();
          });
          domObserver.observe(root, { childList: true, characterData: true, subtree: true });
        }
      } catch (e) {}
    }
  }

  function beginTask(promptTitle) {
    var now = Date.now();
    var href = window.location ? window.location.href : '';
    taskActive = true;
    taskStartedAt = now;
    currentTaskUrl = href;
    currentTitle = norm(promptTitle).slice(0, 48) || '新对话任务';
    reviewReportedForTask = false;
    lastObservedUrl = href;
    lastDomChangedAt = now;
    lastStreamActivityAt = now;
    startActiveTracking();
    emit({ type: 'started', url: href, title: currentTitle, summary: '正在生成回复…' });
  }

  function onKeyDown(e) {
    if (!running || !e) return;
    if (e.key !== 'Enter' || e.shiftKey || e.isComposing) return;
    var target = e.target;
    if (!target || target.nodeType !== 1) return;
    var isComposer = target.tagName === 'TEXTAREA' || target.isContentEditable || target.getAttribute('role') === 'textbox';
    if (!isComposer) return;
    var txt = composerValue(target);
    if (!txt) return;
    beginTask(txt);
  }

  function onClick(e) {
    if (!running || !e || !e.target) return;
    var btn = e.target.closest ? e.target.closest('button, [role="button"], input[type="submit"]') : null;
    if (!btn || !isVisibleControl(btn)) return;
    var sig = [
      btn.type, btn.getAttribute('aria-label'), btn.getAttribute('title'),
      btn.getAttribute('data-testid'), norm(btn.textContent), String(btn.className || '')
    ].join(' ');
    if (btn.type === 'submit' || RE_SEND_BTN.test(sig)) {
      var txt = findComposerNear(btn);
      if (txt || /(重试|重新生成|regenerate|retry)/i.test(sig)) {
        beginTask(txt || currentTitle || '重新生成任务');
      }
    }
  }

  function onIdleDomMutations(records) {
    if (!running || taskActive || idleCheckTimer || !records) return;
    var hasEl = false;
    for (var i = 0; i < records.length && !hasEl; i++) {
      var added = records[i].addedNodes;
      if (!added) continue;
      for (var j = 0; j < added.length; j++) {
        if (added[j] && added[j].nodeType === 1) {
          hasEl = true;
          break;
        }
      }
    }
    if (!hasEl) return;
    idleCheckTimer = setTimeout(function () {
      idleCheckTimer = null;
      if (!running || taskActive) return;
      if (hasVisibleApprovalPrompt()) {
        var now = Date.now();
        var href = window.location ? window.location.href : '';
        taskActive = true;
        taskStartedAt = now;
        currentTaskUrl = href;
        currentTitle = currentTitle || '等待审批';
        reviewReportedForTask = true;
        lastObservedUrl = href;
        lastDomChangedAt = now;
        lastStreamActivityAt = now;
        startActiveTracking();
        emit({ type: 'review', url: href, title: currentTitle, summary: '等待审核确认' });
      }
    }, IDLE_APPROVAL_DEBOUNCE_MS);
  }

  function poll() {
    if (!running || !taskActive) return;
    var now = Date.now();
    var href = window.location ? window.location.href : '';

    if (inFlightStreams > 0 && (now - lastStreamActivityAt) >= STREAM_STALE_MS) {
      inFlightStreams = 0;
    }

    if (href && href !== lastObservedUrl) {
      lastObservedUrl = href;
      currentTaskUrl = href;
      emit({ type: 'progress', url: href, title: currentTitle, summary: '正在生成回复…' });
    }

    var approvalVisible = hasVisibleApprovalPrompt();
    if (approvalVisible) {
      if (!reviewReportedForTask) {
        reviewReportedForTask = true;
        emit({ type: 'review', url: href || currentTaskUrl, title: currentTitle, summary: '等待审核确认' });
      }
      return;
    }

    var stopVisible = hasVisibleStopButton();
    if (stopVisible || inFlightStreams > 0) {
      if (reviewReportedForTask) {
        reviewReportedForTask = false;
        emit({ type: 'progress', url: href || currentTaskUrl, title: currentTitle, summary: '正在生成回复…' });
      }
      return;
    }

    var elapsed = now - taskStartedAt;
    var domQuiet = now - lastDomChangedAt;
    var netQuiet = now - lastStreamActivityAt;
    if (elapsed >= MIN_ACTIVE_MS && ((domQuiet >= QUIET_COMPLETE_MS && netQuiet >= 2500) || domQuiet >= QUIET_FALLBACK_MS)) {
      var doneUrl = href || currentTaskUrl;
      var doneTitle = currentTitle;
      taskActive = false;
      currentTitle = '';
      reviewReportedForTask = false;
      stopActiveTracking();
      emit({ type: 'completed', url: doneUrl, title: doneTitle, summary: extractLastSnippet() || '回复已完成' });
    }
  }

  function start() {
    if (running) return;
    running = true;
    wrapNetworkOnce();
    document.addEventListener('keydown', onKeyDown, true);
    document.addEventListener('click', onClick, true);
    lastObservedUrl = window.location ? window.location.href : '';
    lastDomChangedAt = Date.now();
    if (!idleApprovalObserver && typeof MutationObserver === 'function') {
      try {
        var root = document.documentElement || document.body;
        if (root) {
          idleApprovalObserver = new MutationObserver(onIdleDomMutations);
          idleApprovalObserver.observe(root, { childList: true, subtree: true });
        }
      } catch (e) {}
    }
  }

  function stop() {
    if (!running) return;
    running = false;
    taskActive = false;
    currentTitle = '';
    reviewReportedForTask = false;
    inFlightStreams = 0;
    document.removeEventListener('keydown', onKeyDown, true);
    document.removeEventListener('click', onClick, true);
    stopActiveTracking();
    if (idleApprovalObserver) { try { idleApprovalObserver.disconnect(); } catch (e) {} idleApprovalObserver = null; }
    if (idleCheckTimer) { clearTimeout(idleCheckTimer); idleCheckTimer = null; }
  }

  window.__museTaskProbe = {
    version: VERSION,
    start: start,
    stop: stop,
    isRunning: function () { return running; },
    stats: function () { return { running: running, taskActive: taskActive, inFlightStreams: inFlightStreams, version: VERSION }; }
  };
})();
""";
}
