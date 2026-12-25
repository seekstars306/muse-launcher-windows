using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// Muse 账号纯文字快速通道 WebView2 桥接脚本生成器（默认强制独立旁聊 /thread/...）。
/// 镜像 Android MuseFuelHelper 1.4-fuel 契约，保证跨平台插件行为一致。
/// </summary>
public static class MuseFuelHelper
{
    public const string FuelScriptVersion = "1.4-fuel";
    public const string SideChatNewUrl = MuseTextChannelRouter.SideChatNewUrl;

    public static string BuildFuelBridgeScript() => $$"""
        (function(){
          'use strict';
          var VERSION = '{{FuelScriptVersion}}';
          if (window.__museFuelBridge && window.__museFuelBridge.version === VERSION) return;
          if (window.__museFuelBridge && typeof window.__museFuelBridge.stop === 'function') {
            try { window.__museFuelBridge.stop(); } catch (e) {}
          }

          var RE_STOP = /^(stop|stop generating|停止|停止生成|取消生成|abort)$/i;
          var RE_SEND = /(send|submit|发送|提交|arrow-up|paper-plane)/i;
          var RE_NEW_CHAT = /(new chat|new conversation|新对话|新建对话|新会话|开启新对话)/i;
          var RE_IGNORE_URL = /\.(js|css|png|jpg|jpeg|webp|svg|woff2?|ico|map)(\?|$)|telemetry|analytics|beacon|metrics|heartbeat|favicon/i;
          var RE_UI_NOISE = /^(copy|copied|复制|已复制|重试|retry|regenerate|重新生成|share|分享|like|dislike|good|bad|赞|踩|edit|编辑|thinking|思考中\.?\.?\.?|searching|搜索中\.?\.?\.?)$/i;

          var inFlightStreams = 0;
          var sawStreamDuringReq = false;
          var lastStreamAt = 0;
          var activeReq = null;

          function norm(s) {
            return (s || '').replace(/\r\n/g, '\n').replace(/[ \t]+/g, ' ').replace(/\n{3,}/g, '\n\n').trim();
          }
          function compact(s) { return (s || '').replace(/\s+/g, ' ').trim(); }

          function emit(payload) {
            try {
              if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
                window.chrome.webview.postMessage(JSON.stringify({ __museFuel: true, event: payload }));
              }
            } catch (e) {}
          }

          function isMuseApiUrl(url) {
            if (!url || typeof url !== 'string' || RE_IGNORE_URL.test(url)) return false;
            if (url.charAt(0) === '/') return true;
            try {
              var h = (new URL(url, window.location.href).hostname || '').toLowerCase();
              return h === 'muse.ai' || h.endsWith('.muse.ai') || h === 'meta.ai' || h.endsWith('.meta.ai');
            } catch (e) { return false; }
          }

          function wrapNetworkOnce() {
            if (window.__museFuelNetWrapped) return;
            window.__museFuelNetWrapped = true;
            if (typeof window.fetch === 'function') {
              var origFetch = window.fetch;
              window.fetch = function(input, init) {
                var url = typeof input === 'string' ? input : (input && input.url) || '';
                var method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
                var track = !!activeReq && method === 'POST' && isMuseApiUrl(url);
                var done = false;
                function endHeader() {
                  if (done) return; done = true;
                  inFlightStreams = Math.max(0, inFlightStreams - 1);
                  lastStreamAt = Date.now();
                }
                if (track) {
                  inFlightStreams += 1;
                  sawStreamDuringReq = true;
                  lastStreamAt = Date.now();
                }
                var p = origFetch.apply(this, arguments);
                if (!track) return p;
                return p.then(function(resp) {
                  endHeader();
                  try {
                    var body = resp && resp.body;
                    if (body && !body.__museFuelReader && typeof body.getReader === 'function') {
                      body.__museFuelReader = true;
                      var origGetReader = body.getReader;
                      body.getReader = function() {
                        var reader = origGetReader.apply(this, arguments);
                        if (!reader || reader.__museFuelProxied) return reader;
                        reader.__museFuelProxied = true;
                        var rActive = true;
                        inFlightStreams += 1;
                        sawStreamDuringReq = true;
                        lastStreamAt = Date.now();
                        function finishR() {
                          if (!rActive) return; rActive = false;
                          inFlightStreams = Math.max(0, inFlightStreams - 1);
                          lastStreamAt = Date.now();
                        }
                        var origRead = reader.read;
                        reader.read = function() {
                          lastStreamAt = Date.now();
                          return origRead.apply(this, arguments).then(function(res) {
                            lastStreamAt = Date.now();
                            if (!res || res.done) finishR();
                            return res;
                          }, function(err) { finishR(); throw err; });
                        };
                        if (typeof reader.cancel === 'function') {
                          var oc = reader.cancel;
                          reader.cancel = function() { finishR(); return oc.apply(this, arguments); };
                        }
                        if (typeof reader.releaseLock === 'function') {
                          var orl = reader.releaseLock;
                          reader.releaseLock = function() { finishR(); return orl.apply(this, arguments); };
                        }
                        return reader;
                      };
                    }
                  } catch (e) {}
                  return resp;
                }, function(err) { endHeader(); throw err; });
              };
            }
          }

          function isVisible(el) {
            if (!el || !el.isConnected || !el.getBoundingClientRect) return false;
            var st = window.getComputedStyle ? window.getComputedStyle(el) : null;
            if (st && (st.display === 'none' || st.visibility === 'hidden' || parseFloat(st.opacity) === 0)) return false;
            if (document.visibilityState === 'hidden') return true;
            var r = el.getBoundingClientRect();
            if (!r || r.width < 4 || r.height < 4) return false;
            return true;
          }

          function findComposer() {
            var list = document.querySelectorAll('textarea, [contenteditable="true"][role="textbox"], div[contenteditable="true"], [role="textbox"]');
            var best = null, bestScore = -1e9;
            for (var i = 0; i < list.length; i++) {
              var el = list[i];
              if (!isVisible(el)) continue;
              if (el.disabled || el.readOnly || el.getAttribute('aria-disabled') === 'true') continue;
              if (el.closest && el.closest('aside, nav, [role="search"], header')) continue;
              var r = el.getBoundingClientRect();
              var score = r.width + r.bottom * 0.6;
              if (el.tagName === 'TEXTAREA') score += 120;
              if (el.getAttribute('placeholder') || el.getAttribute('aria-label') || el.getAttribute('data-placeholder')) score += 60;
              if (score > bestScore) { bestScore = score; best = el; }
            }
            return best;
          }

          function readComposer(el) {
            if (!el) return '';
            if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') return (el.value || '').trim();
            return (el.innerText || el.textContent || '').trim();
          }

          function setComposerText(el, text) {
            el.focus();
            if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') {
              var proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
              var desc = Object.getOwnPropertyDescriptor(proto, 'value');
              if (desc && typeof desc.set === 'function') desc.set.call(el, text);
              else el.value = text;
              try {
                el.dispatchEvent(new InputEvent('input', { bubbles: true, cancelable: true, inputType: 'insertText', data: text }));
              } catch (e) {
                el.dispatchEvent(new Event('input', { bubbles: true }));
              }
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return;
            }
            try {
              var sel = window.getSelection();
              var range = document.createRange();
              range.selectNodeContents(el);
              sel.removeAllRanges();
              sel.addRange(range);
              var ok = false;
              try { ok = document.execCommand('insertText', false, text); } catch (e) {}
              if (!ok || compact(el.textContent) !== compact(text)) {
                el.textContent = text;
                el.dispatchEvent(new Event('input', { bubbles: true }));
              }
            } catch (e) {
              el.textContent = text;
              el.dispatchEvent(new Event('input', { bubbles: true }));
            }
          }

          function findSendButton(composer) {
            var scope = composer ? composer.closest('form') : null;
            if (!scope && composer) {
              var p = composer.parentElement;
              for (var d = 0; d < 5 && p; d++) {
                if (p.querySelector && p.querySelector('button, [role="button"]')) scope = p;
                var pr = p.getBoundingClientRect ? p.getBoundingClientRect() : null;
                if (pr && pr.height > 260) break;
                p = p.parentElement;
              }
            }
            if (!scope) scope = document;
            var btns = scope.querySelectorAll('button, [role="button"], input[type="submit"]');
            var submitFallback = null;
            var posFallback = null;
            var cr = composer ? composer.getBoundingClientRect() : null;
            var RE_SKIP_BTN = /(attach|upload|file|image|photo|mic|voice|record|附加|附件|文件|上传|图片|语音|麦克风|plus|add|菜单|menu|model|模式|通话|call)/i;
            for (var i = 0; i < btns.length; i++) {
              var b = btns[i];
              if (!isVisible(b) || b.disabled || b.getAttribute('aria-disabled') === 'true') continue;
              var aria = compact(b.getAttribute('aria-label') || b.getAttribute('title') || '');
              var txt = compact(b.textContent);
              var sig = [aria, b.getAttribute('data-testid'), txt, String(b.className || '')].join(' ');
              if (RE_STOP.test(txt) || RE_STOP.test(aria)) continue;
              if (RE_SKIP_BTN.test(sig)) continue;
              if (RE_SEND.test(aria) || RE_SEND.test(txt) || RE_SEND.test(b.getAttribute('data-testid') || '')) return b;
              if (b.type === 'submit' && !submitFallback) submitFallback = b;
              if (cr) {
                var br = b.getBoundingClientRect();
                if (br.left >= cr.left + cr.width * 0.45 && Math.abs(br.top - cr.top) < 160) posFallback = b;
              }
            }
            return submitFallback || posFallback;
          }

          function dispatchEnter(el) {
            var evInit = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };
            el.dispatchEvent(new KeyboardEvent('keydown', evInit));
            el.dispatchEvent(new KeyboardEvent('keypress', evInit));
            el.dispatchEvent(new KeyboardEvent('keyup', evInit));
          }

          function hasStopButton() {
            var btns = document.querySelectorAll('button, [role="button"]');
            for (var i = 0; i < btns.length; i++) {
              var b = btns[i];
              if (!isVisible(b) || b.disabled) continue;
              var t = compact(b.textContent);
              var l = compact(b.getAttribute('aria-label') || b.getAttribute('title') || '');
              if ((t && RE_STOP.test(t)) || (l && RE_STOP.test(l))) return true;
            }
            return false;
          }

          function isLikelyLoginWall() {
            var href = (window.location && window.location.href || '').toLowerCase();
            if (href.indexOf('/login') >= 0 || href.indexOf('/signin') >= 0 || href.indexOf('/auth') >= 0) return true;
            if (findComposer()) return false;
            var txt = compact((document.body && document.body.innerText) || '').slice(0, 600);
            return /(sign in|log in|continue with|登录|立即登录|注册)/i.test(txt);
          }

          function cleanMessageNodeText(node) {
            if (!node) return '';
            var clone;
            try { clone = node.cloneNode(true); } catch (e) { return norm(node.innerText || node.textContent || ''); }
            var removeSel = 'button, [role="button"], nav, form, textarea, svg, style, script, .sr-only, [class*="sr-only"], [aria-hidden="true"]';
            var junk = clone.querySelectorAll ? clone.querySelectorAll(removeSel) : [];
            for (var i = 0; i < junk.length; i++) {
              if (junk[i].parentNode) junk[i].parentNode.removeChild(junk[i]);
            }
            var raw = norm(clone.innerText || clone.textContent || '');
            raw = raw.replace(/^(助手消息|Assistant message)\s*[:：]\s*/i, '').trim();
            if (!raw || RE_UI_NOISE.test(raw)) return '';
            return raw;
          }

          function isComposerContainer(el, composer) {
            if (!el || !composer) return false;
            return el === composer || el.contains(composer) || composer.contains(el);
          }

          function collectMuseLogItems() {
            var root = document.querySelector('[role="log"]');
            if (!root) return [];
            var nodes = root.querySelectorAll('[data-message-item="true"]');
            var out = [], kept = [];
            for (var i = 0; i < nodes.length; i++) {
              var n = nodes[i];
              var nested = false;
              for (var k = 0; k < kept.length; k++) { if (kept[k].contains(n)) { nested = true; break; } }
              if (nested) continue;
              kept.push(n);
              var id = n.getAttribute('data-message-id') || ('idx_' + i);
              var role = (n.getAttribute('data-message-role') || '').toLowerCase();
              var t = cleanMessageNodeText(n);
              var hasActions = role === 'assistant' && !!n.querySelector('button[aria-label="留下心情"], button[aria-label="回复"], button[aria-label="更多选项"], button[aria-label*="React" i], button[aria-label*="More options" i]');
              out.push({ id: id, role: role, text: t, hasActions: hasActions });
            }
            return out;
          }

          function collectStructuredAssistantTexts(composer) {
            var root = document.querySelector('[role="log"]') || document.querySelector('main') || document.body;
            if (!root) return [];
            var sel = '[data-message-role="assistant"], [data-message-author-role="assistant"], [data-author="assistant"], [data-role="assistant"], article[data-testid*="assistant" i], [data-testid*="assistant-message" i]';
            var nodes = root.querySelectorAll(sel);
            var kept = [], texts = [];
            for (var i = 0; i < nodes.length; i++) {
              var n = nodes[i];
              if (!isVisible(n) || isComposerContainer(n, composer)) continue;
              var nested = false;
              for (var k = 0; k < kept.length; k++) { if (kept[k].contains(n)) { nested = true; break; } }
              if (nested) continue;
              kept.push(n);
              var t = cleanMessageNodeText(n);
              if (t) texts.push(t);
            }
            return texts;
          }

          function collectGenericBlocks(composer) {
            var root = document.querySelector('main') || document.body;
            if (!root) return [];
            var nodes = root.querySelectorAll('article, [class*="markdown"], [class*="prose"], [data-testid*="message" i], [class*="message"]');
            var kept = [], out = [];
            for (var i = 0; i < nodes.length; i++) {
              var n = nodes[i];
              if (!isVisible(n) || isComposerContainer(n, composer)) continue;
              if (n.closest && n.closest('nav, aside, header, form')) continue;
              var nested = false;
              for (var k = 0; k < kept.length; k++) { if (kept[k].contains(n)) { nested = true; break; } }
              if (nested) continue;
              var t = cleanMessageNodeText(n);
              if (t && t.length >= 2) {
                kept.push(n);
                out.push({ node: n, text: t });
              }
            }
            return out;
          }

          function extractReplyAfterUserPrompt(req, composer) {
            var root = document.querySelector('main') || document.body;
            if (!root || !req.fingerprint) return '';
            var all = root.querySelectorAll('article, section, div, p');
            var userNode = null;
            for (var i = all.length - 1; i >= 0; i--) {
              var el = all[i];
              if (!isVisible(el) || isComposerContainer(el, composer)) continue;
              if (el.closest && el.closest('nav, aside, header, form')) continue;
              var txt = compact(el.innerText || el.textContent || '');
              if (!txt || txt.length > req.sentCompact.length + 120) continue;
              if (txt.indexOf(req.fingerprint) >= 0) { userNode = el; break; }
            }
            if (!userNode) return '';
            var cur = userNode;
            for (var depth = 0; depth < 7 && cur && cur !== root; depth++) {
              var sib = cur.nextElementSibling;
              var parts = [];
              while (sib) {
                if (isVisible(sib) && !isComposerContainer(sib, composer) && !(sib.closest && sib.closest('form, nav, aside'))) {
                  var st = cleanMessageNodeText(sib);
                  if (st && st.indexOf(req.fingerprint) < 0) parts.push(st);
                }
                sib = sib.nextElementSibling;
              }
              var joined = norm(parts.join('\n'));
              if (joined.length >= 2) return joined;
              cur = cur.parentElement;
            }
            return '';
          }

          function extractCandidateReply(req) {
            var logItems = collectMuseLogItems();
            if (logItems.length > 0 || document.querySelector('[role="log"]')) {
              var anchorIdx = -1;
              for (var u = logItems.length - 1; u >= 0; u--) {
                var it = logItems[u];
                if (it.role === 'user' && (!req.baseUserIds || !req.baseUserIds[it.id]) && compact(it.text).indexOf(req.fingerprint) >= 0) {
                  anchorIdx = u;
                  break;
                }
              }
              if (anchorIdx < 0) return '';
              var newParts = [];
              var anyActions = false;
              for (var m = anchorIdx + 1; m < logItems.length; m++) {
                var item = logItems[m];
                if (item.role === 'user') break;
                if (item.role === 'assistant' && (!req.baseMuseIds || !req.baseMuseIds[item.id]) && item.text && item.text.indexOf(req.fingerprint) < 0) {
                  newParts.push(item.text);
                  if (item.hasActions) anyActions = true;
                }
              }
              req.museActionsReady = anyActions;
              return norm(newParts.join('\n'));
            }
            var composer = findComposer();
            var structured = collectStructuredAssistantTexts(composer);
            if (structured.length > req.baseStructuredCount) {
              var newest = structured[structured.length - 1];
              if (newest && newest.indexOf(req.fingerprint) < 0) return newest;
            } else if (structured.length > 0 && structured.length === req.baseStructuredCount) {
              var last = structured[structured.length - 1];
              if (last && last !== req.baseStructuredLast && last.indexOf(req.fingerprint) < 0) return last;
            }
            var afterUser = extractReplyAfterUserPrompt(req, composer);
            if (afterUser) return afterUser;
            var generic = collectGenericBlocks(composer);
            for (var i = generic.length - 1; i >= req.baseGenericCount; i--) {
              var t = generic[i].text;
              if (!t || (req.fingerprint && compact(t).indexOf(req.fingerprint) >= 0)) continue;
              if (t !== req.baseGenericLast) return t;
            }
            return '';
          }

          function cancelActive() {
            if (!activeReq) return;
            if (activeReq.timer) clearInterval(activeReq.timer);
            if (activeReq.retryTimer) clearTimeout(activeReq.retryTimer);
            if (activeReq.checkTimer) clearTimeout(activeReq.checkTimer);
            if (activeReq.observer) { try { activeReq.observer.disconnect(); } catch (e) {} }
            activeReq = null;
          }

          function diagnose() {
            var c = findComposer();
            var sbBtn = c ? findSendButton(c) : null;
            var st = collectStructuredAssistantTexts(c);
            var gb = collectGenericBlocks(c);
            return JSON.stringify({
              url: window.location ? window.location.href : '',
              title: document.title || '',
              hasComposer: !!c,
              composerTag: c ? (c.tagName + (c.isContentEditable ? '[CE]' : '')) : '',
              hasSendBtn: !!sbBtn,
              structuredCount: st.length,
              genericCount: gb.length,
              stopVisible: hasStopButton(),
              inFlightStreams: inFlightStreams,
              loginWall: isLikelyLoginWall()
            });
          }

          function isSideChatPath(p) {
            return /^\/thread\/[^/]+/i.test(String(p || ''));
          }
          function isNewSideChatDraft(p) {
            return /^\/thread\/new\/?$/i.test(String(p || ''));
          }

          function startNewSideChat() {
            cancelActive();
            var p = (window.location && window.location.pathname) || '/';
            if (isNewSideChatDraft(p)) {
              var existing = collectMuseLogItems();
              if (!existing || existing.length === 0) return 'stay';
            }
            window.location.href = '{{SideChatNewUrl}}';
            return 'navigated';
          }

          function startNewChat() {
            cancelActive();
            var links = document.querySelectorAll('a, button, [role="button"]');
            for (var i = 0; i < links.length; i++) {
              var el = links[i];
              if (!isVisible(el)) continue;
              var sig = [el.getAttribute('aria-label'), el.getAttribute('title'), compact(el.textContent), el.getAttribute('data-testid')].join(' ');
              if (RE_NEW_CHAT.test(sig)) {
                try { el.click(); return 'clicked'; } catch (e) {}
              }
            }
            if (window.location && window.location.pathname && window.location.pathname !== '/') {
              window.location.href = 'https://muse.ai/';
              return 'navigated';
            }
            return 'stay';
          }

          function sendPrompt(requestId, promptText, stopMarker, requireSideChat) {
            cancelActive();
            wrapNetworkOnce();
            var cleanPrompt = String(promptText || '').trim();
            if (!cleanPrompt) {
              emit({ type: 'error', requestId: requestId, code: 'EMPTY_PROMPT', message: 'Prompt is empty' });
              return;
            }
            var sentCompact = compact(cleanPrompt);
            var fpLen = Math.min(34, sentCompact.length);
            var fp = sentCompact.slice(Math.max(0, sentCompact.length - fpLen));
            var req = {
              id: requestId,
              prompt: cleanPrompt,
              stopMarker: String(stopMarker || ''),
              requireSideChat: !!requireSideChat,
              sentCompact: sentCompact,
              fingerprint: fp,
              startedAt: Date.now(),
              sentAt: 0,
              lastText: '',
              lastTextChangedAt: 0,
              lastEmitAt: 0,
              retriedEnter: false,
              museActionsReady: false,
              baseStructuredCount: 0,
              baseStructuredLast: '',
              baseMuseIds: Object.create(null),
              baseUserIds: Object.create(null),
              baseGenericCount: 0,
              baseGenericLast: '',
              timer: null,
              retryTimer: null,
              checkTimer: null,
              observer: null
            };
            activeReq = req;
            sawStreamDuringReq = false;
            var waitAttempts = 0;

            function finishNow(finalText, truncated) {
              if (activeReq !== req) return;
              var dur = Date.now() - req.startedAt;
              cancelActive();
              emit({ type: 'done', requestId: req.id, text: finalText, durationMs: dur, truncated: !!truncated });
            }

            function checkProgress() {
              if (activeReq !== req) return;
              var now = Date.now();
              if (inFlightStreams > 0 && (now - lastStreamAt) > 25000) inFlightStreams = 0;
              if (!req.retriedEnter && (now - req.sentAt) > 600 && !req.lastText) {
                var cNow = findComposer();
                if (cNow && compact(readComposer(cNow)).indexOf(req.fingerprint) >= 0) {
                  req.retriedEnter = true;
                  var bNow = findSendButton(cNow);
                  if (bNow) { try { bNow.click(); } catch (e) {} } else { dispatchEnter(cNow); }
                }
              }
              var candidate = extractCandidateReply(req);
              if (candidate && candidate !== req.lastText) {
                req.lastText = candidate;
                req.lastTextChangedAt = now;
                if (now - req.lastEmitAt >= 120) {
                  req.lastEmitAt = now;
                  emit({ type: 'delta', requestId: req.id, text: candidate });
                }
              }
              if (req.stopMarker && req.lastText && req.lastText.indexOf(req.stopMarker) >= 0) {
                finishNow(req.lastText, false);
                return;
              }
              var stopVis = hasStopButton();
              var elapsed = now - req.sentAt;
              var quietMs = req.lastTextChangedAt > 0 ? (now - req.lastTextChangedAt) : 0;
              var stableNeed = req.museActionsReady ? (req.stopMarker ? 950 : 450) : (sawStreamDuringReq ? 1000 : 1800);
              if (req.lastText && req.lastText.length >= 2 && !stopVis && inFlightStreams === 0 && quietMs >= stableNeed && elapsed >= 900) {
                finishNow(req.lastText, false);
                return;
              }
              if (elapsed > 65000) {
                var partial = req.lastText;
                if (partial && partial.length >= 2) {
                  finishNow(partial, true);
                } else {
                  cancelActive();
                  emit({ type: 'error', requestId: req.id, code: 'TIMEOUT', message: 'Muse response timed out', debug: diagnose() });
                }
              }
            }

            function beginWatching() {
              if (activeReq !== req) return;
              var root = document.querySelector('[role="log"]') || document.querySelector('main') || document.body;
              if (root && typeof MutationObserver === 'function') {
                try {
                  req.observer = new MutationObserver(function() {
                    if (activeReq !== req || req.checkTimer) return;
                    req.checkTimer = setTimeout(function() {
                      req.checkTimer = null;
                      checkProgress();
                    }, 35);
                  });
                  req.observer.observe(root, { childList: true, characterData: true, subtree: true });
                } catch (e) {}
              }
              req.timer = setInterval(checkProgress, 220);
            }

            function trySubmit() {
              if (activeReq !== req) return;
              if (req.requireSideChat) {
                var curPath = (window.location && window.location.pathname) || '/';
                if (!isSideChatPath(curPath)) {
                  if (isLikelyLoginWall()) {
                    cancelActive();
                    emit({ type: 'error', requestId: req.id, code: 'NOT_LOGGED_IN', message: 'Please sign in to Muse account first', debug: diagnose() });
                    return;
                  }
                  waitAttempts++;
                  if (waitAttempts < 10) {
                    req.retryTimer = setTimeout(trySubmit, 250);
                    return;
                  }
                  cancelActive();
                  emit({ type: 'error', requestId: req.id, code: 'NOT_IN_SIDE_CHAT', message: 'Refused to send in main chat; side chat (/thread/...) required', debug: diagnose() });
                  return;
                }
              }
              var composer = findComposer();
              if (!composer) {
                if (isLikelyLoginWall()) {
                  cancelActive();
                  emit({ type: 'error', requestId: req.id, code: 'NOT_LOGGED_IN', message: 'Please sign in to Muse account first', debug: diagnose() });
                  return;
                }
                waitAttempts++;
                if (waitAttempts < 24) {
                  req.retryTimer = setTimeout(trySubmit, 250);
                  return;
                }
                cancelActive();
                emit({ type: 'error', requestId: req.id, code: 'COMPOSER_NOT_FOUND', message: 'Muse input box not found', debug: diagnose() });
                return;
              }
              var baseLog = collectMuseLogItems();
              req.baseMuseIds = Object.create(null);
              req.baseUserIds = Object.create(null);
              for (var bi = 0; bi < baseLog.length; bi++) {
                if (baseLog[bi].role === 'user') req.baseUserIds[baseLog[bi].id] = true;
                else if (baseLog[bi].role === 'assistant') req.baseMuseIds[baseLog[bi].id] = true;
              }
              var baseSt = collectStructuredAssistantTexts(composer);
              var baseGb = collectGenericBlocks(composer);
              req.baseStructuredCount = baseSt.length;
              req.baseStructuredLast = baseSt.length ? baseSt[baseSt.length - 1] : '';
              req.baseGenericCount = baseGb.length;
              req.baseGenericLast = baseGb.length ? baseGb[baseGb.length - 1].text : '';
              setComposerText(composer, req.prompt);
              var btnTries = 0;
              function clickWhenReady() {
                if (activeReq !== req) return;
                var sendBtn = findSendButton(composer);
                if (sendBtn) {
                  req.sentAt = Date.now();
                  try { sendBtn.click(); } catch (e) { dispatchEnter(composer); }
                  emit({ type: 'sent', requestId: req.id });
                  beginWatching();
                  return;
                }
                btnTries++;
                if (btnTries < 8) {
                  req.retryTimer = setTimeout(clickWhenReady, 25);
                } else {
                  req.sentAt = Date.now();
                  dispatchEnter(composer);
                  emit({ type: 'sent', requestId: req.id });
                  beginWatching();
                }
              }
              req.retryTimer = setTimeout(clickWhenReady, 25);
            }
            trySubmit();
          }

          window.__museFuelBridge = {
            version: VERSION,
            sendPrompt: sendPrompt,
            startNewChat: startNewChat,
            startNewSideChat: startNewSideChat,
            isSideChat: function() { return isSideChatPath((window.location && window.location.pathname) || '/'); },
            cancel: cancelActive,
            stop: cancelActive,
            diagnose: diagnose
          };
        })();
        """;

    public static string BuildFuelStopScript()
        => ";(function(){try{if(window.__museFuelBridge)window.__museFuelBridge.stop();}catch(e){}})();";

    public static string BuildSendPromptScript(
        string requestId,
        string prompt,
        string stopMarker,
        bool requireSideChat = true)
    {
        var reqJson = JsonSerializer.Serialize(requestId ?? "");
        var promptJson = JsonSerializer.Serialize(prompt ?? "");
        var stopJson = JsonSerializer.Serialize(stopMarker ?? "");
        var sideFlag = requireSideChat ? "true" : "false";
        return $";(function(){{try{{if(window.__museFuelBridge){{window.__museFuelBridge.sendPrompt({reqJson},{promptJson},{stopJson},{sideFlag});}}}}catch(e){{}}}})();";
    }

    public static string BuildStartNewSideChatScript()
        => ";(function(){try{if(window.__museFuelBridge)return window.__museFuelBridge.startNewSideChat();}catch(e){}return 'missing';})();";

    /// <summary>生成安全账号元信息 JSON（严禁包含 Cookie / 代理 / 凭据）。</summary>
    public static string BuildTextChannelAccountsJson(
        IEnumerable<Account> accounts,
        long currentId,
        long defaultFuelId = -1)
    {
        var list = accounts
            .Where(a => a != null && a.Id > 0)
            .Select(a => new
            {
                id = a.Id,
                name = string.IsNullOrEmpty(a.Name) ? $"Account {a.Id}" : a.Name,
                avatar = string.IsNullOrEmpty(a.Avatar) ? "m" : a.Avatar,
                logged = a.Logged,
                isCurrent = a.Id == currentId,
                isDefaultFuel = a.Id == defaultFuelId,
            })
            .ToArray();
        return JsonSerializer.Serialize(list);
    }
}
