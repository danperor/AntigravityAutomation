// 文件用途：Electron 自动化服务实现 ElectronAutomationService。
// 职责：
//   1. 通过 CDP 并行连接一个或多个已运行的 Antigravity 系 Electron 应用
//      （Antigravity / Antigravity IDE 等），分别获取其主窗口页面。
//   2. 为每个监控目标运行独立的持续监控循环：轮询主窗口 DOM 中是否出现
//      "Yes, allow this time" 交互项，一旦检测到立即点击选中该交互行并发送
//      Enter 键确认，然后继续等待，形成长期守护循环。
//   3. 全程通过注入的 ILoggingService 记录人类可读日志（日志步骤名为目标应用名，
//      便于区分多目标交错日志），并通过 StatusChanged / StatisticsChanged 事件
//      向界面推送状态变化与聚合统计（确认总数、各目标连接摘要）。
//   4. 支持通过 CancellationToken 提前取消全部监控循环，取消后释放全部 Playwright 资源。
//   5. StopAsync 幂等关闭所有目标的 IBrowser 与 IPlaywright。
// 设计说明：
//   * 各目标应用由用户事先启动并开启 CDP 远程调试（--remote-debugging-port），
//     Chromium 会将端口号写入目标用户数据目录下的 DevToolsActivePort 文件第一行
//     （如 %APPDATA%\Antigravity\DevToolsActivePort、
//     %APPDATA%\Antigravity IDE\DevToolsActivePort）。本服务读取该文件获取端口，
//     不再自行启动 Electron 进程，避免与用户已运行的实例冲突。
//   * 多目标并行：RunAutomationAsync 为每个启用的 AppTargetProfile 创建一个
//     TargetSession 并启动独立监控任务（Task.WhenAll 聚合）。任一目标掉线、重启
//     或未启动均不影响其他目标的监控。
//   * 目标未就绪（未启动或未开调试端口）时，对应监控循环进入后台等待：
//     每 AppAvailabilityRetryDelay 重新探测一次端口文件，就绪后自动接入监控，
//     因此工具可以先启动监控、后再打开任一目标应用。
//   * Microsoft.Playwright 1.49.0 已移除 Electron API（官方建议用 CDP 直连），
//     故本服务采用 Chromium.ConnectOverCDPAsync 方案。
//   * DOM 检测采用【事件驱动】而非轮询：通过原始 CDP Runtime.evaluate 向页面一次性注入
//     MutationObserver 观察器，DOM 变化命中目标文本时 resolve 一个 Promise，
//     C# 侧以 Runtime.evaluate(awaitPromise: true) 挂起等待该 Promise——
//     命中即返回（毫秒级），等待期间零 CPU 开销。
//     不使用 Playwright 的 WaitForFunctionAsync/带参 EvaluateAsync 的原因：
//     Antigravity IDE（VS Code 内核）工作台页面启用了 Trusted Types CSP
//     （require-trusted-types-for 'script'），Playwright 高层 API 需要在页面内
//     eval 字符串构造函数，会被 Trusted Types 拦截（EvalError）；
//     而原始 CDP Runtime.evaluate 由调试器通道直接求值整段脚本（含其中的
//     MutationObserver 与函数字面量），不经过"字符串→代码"的页面内汇点，
//     不受该限制（实证：同一页面 TitleAsync 可正常返回，WaitForFunctionAsync 报 EvalError）。
//   * 心跳与清理：每次等待以 HeartbeatInterval（60 秒）为界输出"仍在监控中"心跳并
//     重装等待器；断线/停止前对页面执行"取消全部等待器"脚本，避免在用户的 IDE
//     页面里遗留 MutationObserver。
//   * DOM 搜索 JS 使用 TreeWalker 遍历所有文本节点，并递归进入 shadowRoot，
//     以应对 Antigravity 系应用可能使用 Web 组件 shadow DOM 的情况；
//     智能过滤聊天历史/代码块中的静态文本，仅匹配可见的可交互容器。
//   * 页面导航/刷新期间的 "Execution context destroyed" 类错误视为瞬时状态，
//     本轮按"未检测到"处理，不误判断线重连。
//   * 当某目标 CDP 连接真正断开（应用重启、崩溃等）时，仅该目标的监控循环回到
//     "等待接入"阶段重新发现端口并重建连接，其他目标不受影响。
//   * 本服务独立实现监控逻辑，不与 ElementExplorerService 共享代码。
// 容错策略：
//   * 目标 CDP 端口文件缺失或连接失败：记 INFO/WARN 日志并每 5 秒自动重试，
//     不终止监控（等待用户启动应用或开启调试端口）。
//   * 监控循环中 CDP 调用抛 PlaywrightException：判定连接断开，释放本目标资源后
//     回到"等待接入"阶段自动重连（导航类瞬时错误除外，见上）。
//   * 监控循环中其他异常：记 WARN 日志，不中断循环，继续下一轮等待。
//   * 取消令牌触发：所有目标监控循环正常退出并记 INFO 日志。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using AntigravityAutomation.Models;
using Microsoft.Playwright;

namespace AntigravityAutomation.Services;

/// <summary>
/// Electron 自动化服务实现。通过 CDP 并行连接多个已运行的 Antigravity 系应用（含多窗口多页面），
/// 持续监控目标批准短语（默认 "Yes, allow this time; yes,allow this time"）交互项并自动确认。
/// </summary>
public sealed class ElectronAutomationService : IElectronAutomationService
{
    // 事件驱动等待的心跳边界：单次 Runtime.evaluate(awaitPromise) 挂起等待的最长时长。
    // 超时后取消页面内等待器、记一次"仍在监控中"心跳并重新安装，避免长时间无输出造成"假死"观感。
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);

    // 页面导航/刷新等瞬时错误（执行上下文销毁）或等待器安装被拒后的重试间隔。
    private static readonly TimeSpan NavigationRetryDelay = TimeSpan.FromMilliseconds(500);

    // 等待异常后的重试间隔：非 Playwright 异常时短暂退避再继续等待，避免异常时紧密循环。
    private static readonly TimeSpan ReconnectRetryDelay = TimeSpan.FromSeconds(2);

    // 检测到交互项并按 Enter 后的冷却等待，避免对同一弹窗重复触发。
    private static readonly TimeSpan ConfirmCooldown = TimeSpan.FromMilliseconds(1500);

    // 审批成功后针对该后台会话的 UI 状态消除防抖时间（给 React 足够时间消除蓝点并切换为运行中状态）。
    private static readonly TimeSpan PostApprovalDebounce = TimeSpan.FromMilliseconds(1800);

    // 未检测到审批项（假警报，如仅为生成结束提示）时的惩罚冷却，防止死循环频繁切入。
    private static readonly TimeSpan FalseAlarmCooldown = TimeSpan.FromSeconds(8);

    // 目标应用未就绪（未启动/未开启调试端口）时的轮询重试间隔。
    private static readonly TimeSpan AppAvailabilityRetryDelay = TimeSpan.FromSeconds(5);

    // 等待目标应用就绪时的心跳日志间隔轮数：每 12 轮（约 60 秒）记一次"仍在等待"日志。
    private const int AvailabilityHeartbeatIntervalRounds = 12;

    // 审批接管卡片容器选择器（覆盖旧版 data-testid 与新版 .agy-takeover-card / .agy-takeover-frame）。
    private const string JsTakeoverCardSelector =
        "[data-testid=\"interaction-takeover-card\"], .agy-takeover-card, .agy-takeover-frame";

    // 外层可交互控件选择器（优先作为实际 click 目标，覆盖 button / label / radio / option）。
    private const string JsInteractiveOuterSelector =
        "button, [role=\"button\"], [role=\"option\"], [role=\"menuitem\"], " +
        "[role=\"menuitemradio\"], [role=\"radio\"], label, " +
        ".monaco-button, .monaco-list-row, .action-item, .quick-input-list-entry, .interactive-item";

    // 完整可匹配交互项选择器（含 ask-question 文本承载节点）。
    private const string JsOptionOrButtonSelector =
        JsInteractiveOuterSelector + ", [data-testid=\"ask-question-option-text\"], [data-testid*=\"question-option\"]";

    // 补充可点击行容器选择器。
    private const string JsClickableContainerSelector =
        JsInteractiveOuterSelector + ", .list-row";

    // 多短语目标匹配 JS 辅助片段（依赖外层 targets 参数）：
    // 统一转小写并归一化逗号前后与内部空白，使 "Yes, allow this time" 与 "yes,allow this time" 可互容匹配。
    private const string JsTargetMatchHelper =
        "function normComma(s) {" +
            "return String(s || '').toLowerCase().replace(/\\s*,\\s*/g, ',').replace(/\\s+/g, ' ').trim();" +
        "}" +
        "var rawTargets = Array.isArray(targets) ? targets : [targets || ''];" +
        "var normTargets = [];" +
        "for (var ti = 0; ti < rawTargets.length; ti++) {" +
            "var nt = normComma(rawTargets[ti]);" +
            "if (nt && normTargets.indexOf(nt) === -1) normTargets.push(nt);" +
        "}" +
        "function matchTargetText(rawText) {" +
            "if (!rawText || normTargets.length === 0) return false;" +
            "var norm = normComma(rawText);" +
            "if (!norm) return false;" +
            "for (var ti = 0; ti < normTargets.length; ti++) {" +
                "if (norm.indexOf(normTargets[ti]) !== -1) return true;" +
            "}" +
            "return false;" +
        "}";

    // DOM 可见性与跨 shadowRoot / 可见同源 iframe 根节点收集 JS 辅助片段。
    private const string JsRootCollectorHelper =
        "function isVisibleInDoc(el) {" +
            "if (!el) return false;" +
            "var doc = el.ownerDocument || document;" +
            "var win = (doc && doc.defaultView) || window;" +
            "var st = win.getComputedStyle(el);" +
            "if (!st || st.display === 'none' || st.visibility === 'hidden' || st.opacity === '0') return false;" +
            "var r = el.getBoundingClientRect();" +
            "return r.width > 0 && r.height > 0;" +
        "}" +
        "function collectSubRoots(startRoot) {" +
            "var queue = [];" +
            "var seen = typeof Set !== 'undefined' ? new Set() : null;" +
            "function enqueue(r) {" +
                "if (!r) return;" +
                "if (seen) { if (seen.has(r)) return; seen.add(r); }" +
                "else { if (queue.indexOf(r) !== -1) return; }" +
                "queue.push(r);" +
            "}" +
            "enqueue(startRoot);" +
            "for (var qi = 0; qi < queue.length; qi++) {" +
                "var cur = queue[qi];" +
                "if (!cur || !cur.querySelectorAll) continue;" +
                "var nodes = cur.querySelectorAll('*');" +
                "for (var ni = 0; ni < nodes.length; ni++) {" +
                    "var node = nodes[ni];" +
                    "if (node.shadowRoot) enqueue(node.shadowRoot);" +
                    "if (node.tagName === 'IFRAME') {" +
                        "try {" +
                            "if (isVisibleInDoc(node) && node.contentDocument) {" +
                                "enqueue(node.contentDocument.body || node.contentDocument.documentElement);" +
                            "}" +
                        "} catch (e) {}" +
                    "}" +
                "}" +
            "}" +
            "return queue;" +
        "}";

    // 审批卡确认/提交按钮定位 JS 辅助片段（依赖 matchTargetText / isVisibleInDoc / collectSubRoots）。
    // 严格限定在接管卡片或对话框内检索 Submit/Continue 等主提交按钮，跳过 Skip/No/Cancel 与选项行本身。
    private const string JsFindSubmitButtonHelper =
        "function findSubmitButton(hintEl, excludeEl) {" +
            "function isCancelWord(t) {" +
                "return /^(skip|cancel|no|deny|reject|dismiss|close|abort|跳过|取消|拒绝|关闭)$/i.test(t);" +
            "}" +
            "function isConfirmWord(t) {" +
                "return /^(submit|continue|confirm|accept|allow|proceed|ok|确认|提交|继续|允许)(\\b|\\s|$)/i.test(t);" +
            "}" +
            "function cleanBtnText(btn) {" +
                "var raw = (btn.innerText || btn.textContent || btn.getAttribute('aria-label') || '');" +
                "return raw.replace(/[\\u21b5\\u21a9\\u23ce\\u2318\\u2325]+/g, ' ').replace(/\\s+/g, ' ').trim();" +
            "}" +
            "function isUsableBtn(btn) {" +
                "if (!btn || btn.disabled || btn.getAttribute('aria-disabled') === 'true') return false;" +
                "if (excludeEl && (btn === excludeEl || (excludeEl.contains && excludeEl.contains(btn)))) return false;" +
                "if (!isVisibleInDoc(btn)) return false;" +
                "var t = cleanBtnText(btn);" +
                "if (t && (isCancelWord(t) || matchTargetText(t))) return false;" +
                "return true;" +
            "}" +
            "function searchScope(scope) {" +
                "if (!scope || !scope.querySelectorAll) return null;" +
                "var exact = scope.querySelectorAll('[data-testid=\"interaction-continue-button\"], [data-testid*=\"submit\"], [data-testid*=\"continue\"], button[type=\"submit\"]');" +
                "for (var ei = 0; ei < exact.length; ei++) {" +
                    "if (isUsableBtn(exact[ei])) return exact[ei];" +
                "}" +
                "var candidates = scope.querySelectorAll('button, [role=\"button\"]');" +
                "for (var ci = 0; ci < candidates.length; ci++) {" +
                    "var btn = candidates[ci];" +
                    "if (!isUsableBtn(btn)) continue;" +
                    "var t = cleanBtnText(btn);" +
                    "if (t && t.length <= 36 && isConfirmWord(t)) return btn;" +
                "}" +
                "return null;" +
            "}" +
            "if (hintEl) {" +
                "var hintCard = hintEl.closest('" + JsTakeoverCardSelector + ", [role=\"dialog\"], form, .bg-card');" +
                "if (hintCard) { var b = searchScope(hintCard); if (b) return b; }" +
            "}" +
            "var mainRoot = document.body || document.documentElement;" +
            "if (!mainRoot) return null;" +
            "var roots = collectSubRoots(mainRoot);" +
            "for (var ri = 0; ri < roots.length; ri++) {" +
                "var r = roots[ri];" +
                "if (!r || !r.querySelectorAll) continue;" +
                "var cards = r.querySelectorAll('" + JsTakeoverCardSelector + ", [role=\"dialog\"], .bg-card');" +
                "for (var ki = 0; ki < cards.length; ki++) {" +
                    "var b = searchScope(cards[ki]);" +
                    "if (b) return b;" +
                "}" +
            "}" +
            "return null;" +
        "}";

    // 交互文本 DOM 检索 JS 辅助片段：先遍历主文档，再递归搜索 shadowRoot 与可见同源 iframe，
    // 严格屏蔽代码块与非交互聊天文本。
    private const string JsTextMatchDomHelper =
        JsTargetMatchHelper +
        JsRootCollectorHelper +
        "function inspectTextMatchElement(el, rawText) {" +
            "if (!el || !rawText || !matchTargetText(rawText)) return null;" +
            "if (el.closest('[data-ag-safety-blocked]')) return null;" +
            "if (el.closest('pre, code')) return null;" +
            "var isInsideChat = el.closest('.whitespace-pre-wrap, .rendered-markdown, .prose, .chat-markdown');" +
            "var interactive = el.closest('" + JsOptionOrButtonSelector + "');" +
            "var takeoverCard = el.closest('" + JsTakeoverCardSelector + "');" +
            "if (!interactive && takeoverCard) {" +
                "interactive = el.closest('[tabindex=\"0\"], [data-testid], [onclick]');" +
            "}" +
            "if (isInsideChat && !interactive) return null;" +
            "if (rawText.length > 120 && !interactive) return null;" +
            "if (!isVisibleInDoc(el)) return null;" +
            "var doc = el.ownerDocument || document;" +
            "var win = (doc && doc.defaultView) || window;" +
            "var style = win.getComputedStyle(el);" +
            "var parentStyle = el.parentElement ? win.getComputedStyle(el.parentElement) : null;" +
            "var clickable = el.closest('" + JsClickableContainerSelector + "') || interactive;" +
            "if (!clickable && takeoverCard) {" +
                "clickable = el.closest('[tabindex=\"0\"], [onclick], label, [role=\"radio\"], [role=\"option\"]');" +
            "}" +
            "var hasPointer = (style && style.cursor === 'pointer') || (parentStyle && parentStyle.cursor === 'pointer');" +
            "var hasOnClick = !!(el.getAttribute('onclick') || (el.parentElement && el.parentElement.getAttribute('onclick')));" +
            "if (!clickable && !hasPointer && !hasOnClick) return null;" +
            "var rect = el.getBoundingClientRect();" +
            "return { el: el, rawText: rawText, rect: rect, clickable: clickable || el };" +
        "}" +
        "function findMatchInRoot(root) {" +
            "if (!root) return null;" +
            "var doc = root.ownerDocument || (root.nodeType === 9 ? root : document);" +
            "var w = doc.createTreeWalker(root, NodeFilter.SHOW_TEXT, null);" +
            "while (w.nextNode()) {" +
                "var txt = (w.currentNode.textContent || '').trim();" +
                "if (!txt) continue;" +
                "var hit = inspectTextMatchElement(w.currentNode.parentElement, txt);" +
                "if (hit) return hit;" +
            "}" +
            "if (root.querySelectorAll) {" +
                "var opts = root.querySelectorAll('" + JsOptionOrButtonSelector + "');" +
                "for (var oi = 0; oi < opts.length; oi++) {" +
                    "var optEl = opts[oi];" +
                    "var optTxt = (optEl.innerText || optEl.textContent || '').trim();" +
                    "if (!optTxt || optTxt.length > 120) continue;" +
                    "var optHit = inspectTextMatchElement(optEl, optTxt);" +
                    "if (optHit) return optHit;" +
                "}" +
            "}" +
            "return null;" +
        "}" +
        "function findMatchAcrossDocument() {" +
            "var mainRoot = document.body || document.documentElement;" +
            "if (!mainRoot) return false;" +
            "var direct = findMatchInRoot(mainRoot);" +
            "if (direct) return direct;" +
            "var subRoots = collectSubRoots(mainRoot);" +
            "for (var ri = 1; ri < subRoots.length; ri++) {" +
                "var subHit = findMatchInRoot(subRoots[ri]);" +
                "if (subHit) return subHit;" +
            "}" +
            "return null;" +
        "}";

    // 检测目标文本的 JS 函数体（参数 targets 为待匹配短语数组或字符串，返回 bool）。
    // 通过 CDP Runtime.evaluate 以 (function(targets){...})(jsonArg) 形式整体求值。
    // 过滤掉带有 data-ag-safety-blocked 的高危已拦截节点，避免死循环。
    private const string DetectTargetTextBodyJs =
        JsTextMatchDomHelper +
        "return !!findMatchAcrossDocument();";

    // 查找并处理目标交互行的 JS 函数体（参数 targets 为待匹配短语数组，blockedRules 为敏感命令数组）。
    // 若匹配项命中了敏感命令规则，打上 data-ag-safety-blocked 标记，不执行点击，返回 isBlocked=true；
    // 若未命中敏感规则，执行点击并尝试同步触发 Submit/Continue 按钮，返回 JSON 状态。
    private const string FindAndProcessApprovalBodyJs =
        JsTextMatchDomHelper +
        JsFindSubmitButtonHelper +
        "var blockedList = blockedRules || [];" +
        "var r = {" +
            "found: false," +
            "clicked: false," +
            "submitted: false," +
            "isBlocked: false," +
            "blockReason: ''," +
            "matchedText: ''," +
            "tag: ''," +
            "className: ''," +
            "id: ''," +
            "domPath: ''," +
            "isVisible: false," +
            "rectWidth: 0," +
            "rectHeight: 0," +
            "clickableTag: ''," +
            "clickableClass: ''," +
            "outerHtmlSnippet: ''," +
            "contextText: ''" +
        "};" +
        "function getPath(el) {" +
            "var path = [];" +
            "var curr = el;" +
            "while (curr && curr !== document.body && curr !== document.documentElement) {" +
                "var tag = curr.tagName ? curr.tagName.toLowerCase() : '';" +
                "var cls = (curr.className && typeof curr.className === 'string')" +
                    "? '.' + curr.className.trim().split(/\\s+/).slice(0, 2).join('.')" +
                    ": '';" +
                "path.unshift(tag + cls);" +
                "curr = curr.parentElement;" +
            "}" +
            "return path.join(' > ');" +
        "}" +
        "function extractContext(el, btnText) {" +
            "var card = el.closest('" + JsTakeoverCardSelector + ", [role=\"dialog\"], .bg-card');" +
            "if (card) {" +
                "var cardRaw = (card.innerText || card.textContent || '').replace(/\\r/g, '').trim();" +
                "if (cardRaw.length > 0) return cardRaw.substring(0, 800);" +
            "}" +
            "var btnLower = normComma(btnText);" +
            "var skips = ['yes,allow this time','yes, allow this time','allow for this session','always allow','allow always','allow','deny','cancel','submit','skip','yes','no'];" +
            "function isButtonLine(t) {" +
                "var l = normComma(t);" +
                "for (var i = 0; i < skips.length; i++) { l = l.split(skips[i]).join(' '); }" +
                "if (btnLower) l = l.split(btnLower).join(' ');" +
                "return l.replace(/\\s+/g, '') === '';" +
            "}" +
            "var curr = el;" +
            "var minLen = (btnText || '').length + 15;" +
            "for (var depth = 0; depth < 8 && curr; depth++) {" +
                "var raw = curr.innerText || curr.textContent || '';" +
                "var oneLine = raw.replace(/\\s+/g, ' ').trim();" +
                "if (oneLine.length > minLen) {" +
                    "var lines = raw.split('\\n');" +
                    "var hasContent = false;" +
                    "for (var j = 0; j < lines.length; j++) {" +
                        "var t = lines[j].replace(/\\s+/g, ' ').trim();" +
                        "if (t && !isButtonLine(t)) { hasContent = true; break; }" +
                    "}" +
                    "if (hasContent) return raw.replace(/\\r/g, '').substring(0, 800);" +
                "}" +
                "curr = curr.parentElement;" +
            "}" +
            "return '';" +
        "}" +
        "function matchRule(ctx, rule) {" +
            "if (!rule || !ctx) return false;" +
            "var trimmed = rule.trim().toLowerCase();" +
            "if (!trimmed) return false;" +
            "if (trimmed === 'format' || trimmed.indexOf('format') === 0) {" +
                "var isCodeOrToolFormat = /(?:dotnet|npm|pnpm|yarn|npx|cargo|rustfmt|ruff|black|clang|clang-format|terraform|git|go|gofmt|biome|uv|pip|pipenv|poetry|deno|bun|prettier|cmake-format|swiftformat|shfmt)\\s+(?:run\\s+)?(?:fmt|format)\\b/i.test(ctx) ||" +
                    "/format-(?:table|list|wide|custom|hex|patch)\\b/i.test(ctx) ||" +
                    "/(?:--format|-format|--output-format|-f\\s+format)\\b/i.test(ctx) ||" +
                    "/(?:pattern|string|regex|find|grep|match|filter)\\s*['\"=:\\s]+format/i.test(ctx);" +
                "var isDiskFormat = /\\bformat\\s+([a-z]:|\\/fs:|\\/q\\b|\\/x\\b|\\/p:)/i.test(ctx) ||" +
                    "/^\\s*format\\s+([a-z]:|\\/)/i.test(ctx) ||" +
                    "/\\bformat\\s+(?:volume|disk)\\b/i.test(ctx);" +
                "if (isCodeOrToolFormat && !isDiskFormat) return false;" +
                "if (!isDiskFormat) return false;" +
                "return true;" +
            "}" +
            "if (/^[a-z0-9_-]+$/i.test(trimmed)) {" +
                "var re = new RegExp('\\\\b' + trimmed.replace(/[-]/g, '\\\\$&') + '\\\\b', 'i');" +
                "return re.test(ctx);" +
            "}" +
            "var parts = trimmed.split(/\\s+/).filter(Boolean);" +
            "if (parts.length > 1) {" +
                "var pat = parts.map(function(p){ return p.replace(/[.*+?^${}()|[\\]\\\\]/g, '\\\\$&'); }).join('\\\\s+');" +
                "var reMulti = new RegExp('\\\\b' + pat + '(\\\\b|\\\\s|$)', 'i');" +
                "return reMulti.test(ctx);" +
            "}" +
            "return ctx.indexOf(trimmed) !== -1;" +
        "}" +
        "var res = findMatchAcrossDocument();" +
        "if (res) {" +
            "r.found = true;" +
            "r.matchedText = res.rawText.substring(0, 100);" +
            "r.tag = res.el.tagName || '';" +
            "r.className = (typeof res.el.className === 'string' ? res.el.className : '') || '';" +
            "r.id = res.el.id || '';" +
            "r.domPath = getPath(res.el);" +
            "r.isVisible = true;" +
            "r.rectWidth = Math.round(res.rect.width);" +
            "r.rectHeight = Math.round(res.rect.height);" +
            "var c = res.clickable;" +
            "r.clickableTag = c.tagName || '';" +
            "r.clickableClass = (typeof c.className === 'string' ? c.className : '') || '';" +
            "r.outerHtmlSnippet = c.outerHTML ? c.outerHTML.substring(0, 240) : '';" +
            "try {" +
                "r.contextText = extractContext(res.el, res.rawText);" +
            "} catch (e) {" +
                "r.contextText = '';" +
            "}" +
            "var ctxLower = (r.contextText || '').toLowerCase();" +
            "for (var bi = 0; bi < blockedList.length; bi++) {" +
                "var rule = (blockedList[bi] || '').trim();" +
                "if (rule && matchRule(ctxLower, rule)) {" +
                    "r.isBlocked = true;" +
                    "r.blockReason = blockedList[bi];" +
                    "break;" +
                "}" +
            "}" +
            "if (r.isBlocked) {" +
                "var blockTarget = res.el.closest('" + JsTakeoverCardSelector + ", [role=\"dialog\"], .bg-card, .rendered-markdown, .prose, .chat-markdown') || res.el.closest('[data-testid]') || res.el;" +
                "try { blockTarget.setAttribute('data-ag-safety-blocked', 'true'); } catch (e) {}" +
                "r.clicked = false;" +
            "} else {" +
                "try {" +
                    "c.click();" +
                    "r.clicked = true;" +
                "} catch (e) {" +
                    "r.clicked = false;" +
                "}" +
                "try {" +
                    "var continueBtn = findSubmitButton(c, c);" +
                    "if (continueBtn) {" +
                        "continueBtn.click();" +
                        "r.submitted = true;" +
                    "}" +
                "} catch (e) {}" +
            "}" +
        "}" +
        "return JSON.stringify(r);";

    // 专门用于触发/确认提交按钮的 JS 函数体（参数 targets）。解决多选项卡片点击选项后必须点击 Submit 确认的问题。
    private const string SubmitApprovalBodyJs =
        JsTargetMatchHelper +
        JsRootCollectorHelper +
        JsFindSubmitButtonHelper +
        "var btn = findSubmitButton(null, null);" +
        "if (btn) {" +
            "try { btn.click(); return true; } catch (e) {}" +
        "}" +
        "return false;";

    // 聚焦审批卡片的 JS 表达式。仅在卡片真实存在时将其聚焦，返回 boolean。
    // 严格限制仅定位接管审批卡片，严禁使用宽泛选择器误聚焦侧边栏或导航按钮。
    private const string FocusApprovalCardJs =
        "(function(){" +
            JsRootCollectorHelper +
            "var mainRoot = document.body || document.documentElement;" +
            "if (!mainRoot) return false;" +
            "var roots = collectSubRoots(mainRoot);" +
            "for (var ri = 0; ri < roots.length; ri++) {" +
                "var r = roots[ri];" +
                "if (!r || !r.querySelectorAll) continue;" +
                "var cards = r.querySelectorAll('" + JsTakeoverCardSelector + "');" +
                "for (var ci = 0; ci < cards.length; ci++) {" +
                    "var c = cards[ci];" +
                    "if (!isVisibleInDoc(c)) continue;" +
                    "try {" +
                        "if (!c.hasAttribute('tabindex')) c.setAttribute('tabindex', '-1');" +
                        "if (c.focus) { c.focus({ preventScroll: true }); return true; }" +
                    "} catch (e) {" +
                        "try { if (c.focus) { c.focus(); return true; } } catch (e2) {}" +
                    "}" +
                "}" +
            "}" +
            "return false;" +
        "})();";

    // 关闭任何意外弹出的菜单（如 Radix/Base UI 下拉菜单）。
    private const string DismissOpenMenusJs =
        "(function(){" +
            "var menu = document.querySelector('[role=\"menu\"]');" +
            "if (menu) {" +
                "var triggerId = menu.getAttribute('aria-labelledby');" +
                "var trigger = triggerId ? document.getElementById(triggerId) : null;" +
                "if (trigger) { trigger.click(); return true; }" +
                "document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', keyCode: 27, bubbles: true }));" +
                "return true;" +
            "}" +
            "return false;" +
        "})();";

    // 清理页面遗留冷却属性的 JS 表达式。
    private const string CleanupLegacyDomJs =
        "(function(){" +
            "try { document.querySelectorAll('[data-ag-cooldown]').forEach(function(e){ e.removeAttribute('data-ag-cooldown'); }); } catch (e) {}" +
        "})();";

    // 事件驱动等待器的 JS 函数体（参数 targets, waiterId, enableScheduler, coolingDownCids）。
    // 在主视窗出现任一目标短语或侧边栏出现非冷却中的 attention-dot 时立即 resolve。
    // 关键升级：内置 400ms 定时看门狗，与 MutationObserver 双通道协同，彻底解决 DOM 静止且冷却结束或 iframe/shadow 变动时挂死的问题。
    private const string WaitForTargetTextBodyJs =
        "window.__agWaiters = window.__agWaiters || {};" +
        "if (window.__agWaiters[waiterId]) return false;" +
        "var cooling = coolingDownCids || [];" +
        JsTextMatchDomHelper +
        "function matches() {" +
            "if (findMatchAcrossDocument()) return 'approval';" +
            "if (enableScheduler) {" +
                "var rows = document.querySelectorAll('[data-testid=\"conversation-row-sidebar\"]');" +
                "for (var i = 0; i < rows.length; i++) {" +
                    "var r = rows[i];" +
                    "if (r.getAttribute('data-selected') === 'true') continue;" +
                    "var cid = r.getAttribute('data-cascade-id') || '';" +
                    "if (cid && cooling.indexOf(cid) !== -1) continue;" +
                    "if (r.querySelector('[data-testid=\"attention-dot\"], [data-testid=\"status-unread-dot\"], .animate-unread-ping')) return 'background';" +
                "}" +
            "}" +
            "return false;" +
        "}" +
        "var m0 = matches(); if (m0) return m0;" +
        "return new Promise(function(resolve) {" +
            "var observer;" +
            "var watchdogTimer;" +
            "var done = false;" +
            "function finish(value) {" +
                "if (done) return;" +
                "done = true;" +
                "try { if (watchdogTimer) clearInterval(watchdogTimer); } catch (e) {}" +
                "try { if (observer) observer.disconnect(); } catch (e) {}" +
                "try { delete window.__agWaiters[waiterId]; } catch (e) {}" +
                "resolve(value);" +
            "}" +
            "var root = document.body || document.documentElement;" +
            "if (!root) { finish(false); return; }" +
            "observer = new MutationObserver(function() {" +
                "try { var m = matches(); if (m) finish(m); } catch (e) {}" +
            "});" +
            "observer.observe(root, { childList: true, subtree: true, characterData: true, attributes: true });" +
            "watchdogTimer = setInterval(function() {" +
                "try { var m = matches(); if (m) finish(m); } catch (e) {}" +
            "}, 400);" +
            "window.__agWaiters[waiterId] = { cancel: function() { finish(false); } };" +
        "});";

    // 查找侧边栏全部待关注后台任务的 JS 函数体（参数 coolingDownCids，返回 JSON 字符串）。
    // 关键升级：支持一次性抓取全部符合条件的等待任务队列，实现批量收割与单次原子切回，减少切屏频闪。
    private const string FindBackgroundAttentionTaskBodyJs =
        "var cooling = coolingDownCids || [];" +
        "var rows = document.querySelectorAll('[data-testid=\"conversation-row-sidebar\"]');" +
        "var tasks = [];" +
        "for (var i = 0; i < rows.length; i++) {" +
            "var r = rows[i];" +
            "if (r.getAttribute('data-selected') === 'true') continue;" +
            "var cid = r.getAttribute('data-cascade-id') || '';" +
            "if (cid && cooling.indexOf(cid) !== -1) continue;" +
            "var dot = r.querySelector('[data-testid=\"attention-dot\"], [data-testid=\"status-unread-dot\"], .animate-unread-ping');" +
            "if (dot) {" +
                "var title = (r.querySelector('span') || {}).innerText || r.innerText.split('\\n')[0] || '';" +
                "tasks.push({ cascadeId: cid, title: title.trim() });" +
            "}" +
        "}" +
        "return JSON.stringify({ found: tasks.length > 0, tasks: tasks });";

    // 获取当前前台激活会话标识的 JS 表达式（返回 JSON 字符串）。
    private const string GetCurrentConversationJs =
        "(function() {" +
            "var curRow = document.querySelector('[data-testid=\"conversation-row-sidebar\"][data-selected=\"true\"]');" +
            "var cid = curRow ? curRow.getAttribute('data-cascade-id') : null;" +
            "var title = curRow ? ((curRow.querySelector('span') || {}).innerText || curRow.innerText.split('\\n')[0]) : document.title;" +
            "return JSON.stringify({ cascadeId: cid || '', title: (title || '').trim() });" +
        "})();";

    // 切换至指定 cascade-id 会话的 JS 函数体（参数 targetCid）。
    // 关键升级：支持居中滚动（scrollIntoView）与父级滚动容器校正，彻底解决 3 个及以上多任务在滚动条不可见区域时点击失效的问题。
    private const string SwitchConversationBodyJs =
        "var row = document.querySelector('[data-testid=\"conversation-row-sidebar\"][data-cascade-id=\"' + targetCid + '\"]');" +
        "if (!row) return false;" +
        "try {" +
            "row.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' });" +
        "} catch (e) {" +
            "try { row.scrollIntoView(true); } catch (e2) {}" +
        "}" +
        "try {" +
            "var container = row.closest('[data-testid=\"conversation-list-sidebar\"]') || row.closest('.overflow-y-auto');" +
            "if (container) {" +
                "var cRect = container.getBoundingClientRect();" +
                "var rRect = row.getBoundingClientRect();" +
                "if (rRect.top < cRect.top || rRect.bottom > cRect.bottom) {" +
                    "container.scrollTop += (rRect.top - cRect.top - (cRect.height - rRect.height) / 2);" +
                "}" +
            "}" +
        "} catch (e3) {}" +
        "try {" +
            "var ae = document.activeElement;" +
            "var editing = !!(ae && (ae.tagName === 'INPUT' || ae.tagName === 'TEXTAREA' || ae.isContentEditable));" +
            "if (!editing && row.focus) row.focus();" +
        "} catch (e4) {}" +
        "var target = row.querySelector('a') || row;" +
        "try {" +
            "target.dispatchEvent(new MouseEvent('mouseenter', { bubbles: true, cancelable: true }));" +
            "target.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, button: 0 }));" +
            "target.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true, button: 0 }));" +
        "} catch (e5) {}" +
        "try { target.click(); } catch (e6) {}" +
        "return true;";

    // 取消指定等待器的 JS 函数体（参数 waiterId）。用于心跳超时后中止页面内等待器。
    private const string CancelWaiterBodyJs =
        "var w = (window.__agWaiters || {})[waiterId];" +
        "if (w && w.cancel) { w.cancel(); return true; }" +
        "return false;";

    // 取消页面内全部等待器的 JS 表达式（无参数）。用于断线/停止前清理页面遗留观察器。
    private const string CancelAllWaitersExpressionJs =
        "(function(){" +
            "var ws = window.__agWaiters || {};" +
            "var n = 0;" +
            "Object.keys(ws).forEach(function(k) { try { ws[k].cancel(); n++; } catch (e) {} });" +
            "return n;" +
        "})();";

    // ===== 用户输入活动页面级追踪（双层空闲检测的页面层） =====
    // 幂等安装 window.__agInputTracker：记录页面内最近一次真实用户输入时间戳与输入法组词状态。
    // 仅统计 isTrusted === true 的用户输入（忽略工具自身派发的合成 MouseEvent，防自我污染）；
    // 初始时间戳为 0（视为无近期输入），物理键鼠活动由全局 GetLastInputInfo 层兜底。
    // 返回 JSON 字符串：{ ageMs: 页面内最近输入距今毫秒（-1 表示尚无记录）, composing: 输入法组词中, editable: 焦点在输入框, hasContent: 输入框有未发送内容 }。
    private const string QueryPageInputStateJs =
        "(function(){" +
            "if (!window.__agInputTracker || window.__agInputTracker.v !== 2) {" +
                "var t = { v: 2, lastInputTs: 0, composing: false, composeTs: 0 };" +
                "var mark = function(e) { if (e && e.isTrusted === false) return; t.lastInputTs = Date.now(); };" +
                "['keydown', 'keypress', 'mousedown', 'mouseup', 'touchstart', 'input', 'paste', 'wheel'].forEach(function(type) {" +
                    "try { document.addEventListener(type, mark, { passive: true, capture: true }); } catch (e) {}" +
                "});" +
                "try { document.addEventListener('compositionstart', function(e) { t.composing = true; t.composeTs = Date.now(); mark(e); }, true); } catch (e) {}" +
                "try { document.addEventListener('compositionupdate', function(e) { t.composing = true; t.composeTs = Date.now(); mark(e); }, true); } catch (e) {}" +
                "try { document.addEventListener('compositionend', function(e) { t.composing = false; mark(e); }, true); } catch (e) {}" +
                "window.__agInputTracker = t;" +
            "}" +
            "var tk = window.__agInputTracker;" +
            "var ae = document.activeElement;" +
            "var editable = !!(ae && (ae.tagName === 'INPUT' || ae.tagName === 'TEXTAREA' || ae.isContentEditable));" +
            "var hasContent = editable && ((typeof ae.value === 'string' && ae.value.length > 0) || (ae.isContentEditable && ae.textContent && ae.textContent.trim().length > 0));" +
            "return JSON.stringify({" +
                "ageMs: tk.lastInputTs > 0 ? (Date.now() - tk.lastInputTs) : -1," +
                "composing: !!tk.composing," +
                "composeAgeMs: tk.composeTs > 0 ? (Date.now() - tk.composeTs) : -1," +
                "editable: editable," +
                "hasContent: !!hasContent" +
            "});" +
        "})();";

    // 日志服务，用于全程记录人类可读的监控流程日志。
    private readonly ILoggingService _loggingService;

    // 审批审计服务，用于将每次确认行为（含请求正文）持久化到 logs/approvals.jsonl。
    private readonly IApprovalAuditService _approvalAuditService;

    // 当前运行的全部监控目标会话。仅在 _resourceLock 内增删改；
    // 各会话的 Playwright 资源字段由对应监控任务写入、由 StopAsync 统一释放。
    private readonly List<TargetSession> _sessions = new();

    // 同步锁，保护 _sessions 及会话状态字段的并发访问
    // （监控任务、StopAsync、RaiseStatisticsChanged 可能并发执行）。
    private readonly object _resourceLock = new();

    // 标记是否已停止，保证 StopAsync 幂等。
    // RunAutomationAsync 开始时复位为 false，确保停止后可以再次启动
    // （此前版本缺少复位，导致第二次运行后 StopAsync 提前返回、资源无法释放）。
    private bool _stopped;

    // 会话冷却时间字典（键为 cascadeId，值为 UTC 过期时间）。在内存中统一管理，避免污染页面 DOM 属性导致持久性卡死。
    private readonly ConcurrentDictionary<string, DateTimeOffset> _taskCooldowns = new(StringComparer.OrdinalIgnoreCase);



    /// <summary>
    /// 获取当前处于冷却中的全部会话 ID，并自动清理已过期的记录。
    /// </summary>
    private string[] GetCoolingDownCascadeIds()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = new List<string>();
        var active = new List<string>();
        foreach (var kvp in _taskCooldowns)
        {
            if (kvp.Value > now)
            {
                active.Add(kvp.Key);
            }
            else
            {
                expired.Add(kvp.Key);
            }
        }
        foreach (var key in expired)
        {
            _taskCooldowns.TryRemove(key, out _);
        }
        return active.ToArray();
    }

    /// <summary>
    /// 对指定会话设置冷却时长（秒）。
    /// </summary>
    private void SetTaskCooldown(string cascadeId, TimeSpan duration)
    {
        if (!string.IsNullOrWhiteSpace(cascadeId))
        {
            _taskCooldowns[cascadeId] = DateTimeOffset.UtcNow.Add(duration);
        }
    }

    /// <summary>
    /// 构造函数，注入日志服务与审批审计服务。
    /// </summary>
    /// <param name="loggingService">日志服务，用于记录监控流程日志。</param>
    /// <param name="approvalAuditService">审批审计服务，用于持久化每次确认行为的追溯记录。</param>
    public ElectronAutomationService(
        ILoggingService loggingService,
        IApprovalAuditService approvalAuditService)
    {
        _loggingService = loggingService
            ?? throw new ArgumentNullException(nameof(loggingService));
        _approvalAuditService = approvalAuditService
            ?? throw new ArgumentNullException(nameof(approvalAuditService));
    }

    /// <summary>
    /// 状态变化通知。参数为人类可读的状态描述（带目标名前缀），界面可订阅以实时更新状态栏。
    /// </summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>
    /// 运行统计变化通知。在确认次数增加、任一目标连接建立/断开、停止等关键节点触发，
    /// 携带当前 <see cref="AutomationStatistics"/> 快照（聚合全部目标的确认总数与状态摘要），
    /// 界面据此更新控制面板统计信息。
    /// </summary>
    public event EventHandler<AutomationStatistics>? StatisticsChanged;

    /// <summary>
    /// 审批追溯通知。每次自动确认完成后触发，携带含请求正文的
    /// <see cref="ApprovalRecord"/> 审计快照（记录已先行持久化到审计文件）。
    /// </summary>
    public event EventHandler<ApprovalRecord>? ApprovalRecorded;

    /// <summary>
    /// 按给定配置启动多目标并行监控：
    /// 为每个启用的监控目标创建会话与独立监控任务（发现 CDP 端口→连接→
    /// 轮询 DOM 检测目标文本→点击交互行并按 Enter 确认→继续等待），
    /// 全部任务并行运行直至取消令牌触发。
    /// </summary>
    /// <param name="config">自动化配置，指定监控目标列表与匹配文本。</param>
    /// <param name="cancellationToken">取消令牌，用于界面"停止"按钮中断监控循环。</param>
    public async Task RunAutomationAsync(AutomationConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);

        const string stepMonitor = "监控循环";

        var targetDisplay = string.IsNullOrWhiteSpace(config.YesAllowButtonText)
            ? AutomationConfig.DefaultYesAllowButtonText
            : config.YesAllowButtonText.Trim();
        var targetPhrases = AutomationConfig.ParseTargetTexts(targetDisplay);

        var targets = ResolveTargets(config);

        // 重置本次运行状态：清空旧会话、按目标列表创建新会话。
        // 同时复位 _stopped，确保上一轮停止后本轮 StopAsync 仍可正常释放资源。
        lock (_resourceLock)
        {
            _sessions.Clear();
            foreach (var target in targets)
            {
                _sessions.Add(new TargetSession { Profile = target });
            }
            _stopped = false;
        }
        RaiseStatisticsChanged();

        if (targets.Count == 0)
        {
            _loggingService.LogWarning(
                "没有启用任何监控目标，本次监控未启动。请在高级设置的监控目标中勾选至少一个应用。",
                stepMonitor);
            RaiseStatusChanged("未启动：没有启用的监控目标");
            return;
        }

        var targetNames = string.Join("、", targets.Select(t => t.Name));
        RaiseStatusChanged($"正在连接监控目标（共 {targets.Count} 个）");
        _loggingService.LogInfo(
            $"开始并行监控 {targets.Count} 个目标应用：{targetNames}。" +
            $"匹配短语：'{string.Join("' / '", targetPhrases)}'（忽略大小写及逗号空白），检测到将自动选中交互行并确认",
            stepMonitor);

        // 为每个目标会话启动独立监控任务，并行运行。
        TargetSession[] sessionsSnapshot;
        lock (_resourceLock)
        {
            sessionsSnapshot = _sessions.ToArray();
        }
        var monitorTasks = sessionsSnapshot
            .Select(session => RunTargetMonitorAsync(session, config, cancellationToken))
            .ToList();

        try
        {
            await Task.WhenAll(monitorTasks);
        }
        catch (OperationCanceledException)
        {
            _loggingService.LogInfo("监控已停止", stepMonitor);
            throw;
        }
        catch (Exception ex)
        {
            _loggingService.LogError("监控因未预期错误而中止", stepMonitor, ex);
            throw;
        }
        finally
        {
            // 无论监控正常停止、失败或取消，都释放全部目标的 Playwright 资源。
            await StopAsync();
        }
    }

    /// <summary>
    /// 停止当前正在执行的全部监控循环并释放所有目标的资源。幂等。
    /// </summary>
    /// <returns>表示异步停止操作的任务。</returns>
    public async Task StopAsync()
    {
        TargetSession[] sessionsSnapshot;

        lock (_resourceLock)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            sessionsSnapshot = _sessions.ToArray();
        }

        _loggingService.LogInfo("开始释放 Playwright 自动化资源", "释放资源");

        // 逐个释放各目标的 CDP 连接与 Playwright 实例。
        foreach (var session in sessionsSnapshot)
        {
            await DisconnectSessionAsync(session, raiseStatistics: false);
        }
        RaiseStatisticsChanged();

        _loggingService.LogInfo("Playwright 自动化资源已释放完毕", "释放资源");
    }

    /// <summary>
    /// 触发 StatusChanged 事件，向界面推送人类可读的状态描述。
    /// </summary>
    /// <param name="status">状态描述。</param>
    private void RaiseStatusChanged(string status)
    {
        StatusChanged?.Invoke(this, status);
    }

    /// <summary>
    /// 触发 StatisticsChanged 事件，向界面推送当前聚合统计快照与逐目标独立统计。
    /// 聚合规则：确认次数为全部目标之和；CdpPort 取首个已连接目标端口；
    /// IsConnected 表示是否至少一个目标已连接；TargetSummary 为逐目标状态摘要；TargetDetails 为独立明细。
    /// </summary>
    private void RaiseStatisticsChanged()
    {
        AutomationStatistics snapshot;
        lock (_resourceLock)
        {
            var totalConfirmations = 0;
            var firstConnectedPort = 0;
            var anyConnected = false;
            var summaryBuilder = new StringBuilder();
            var details = new List<TargetStatistics>();

            foreach (var session in _sessions)
            {
                totalConfirmations += session.ConfirmationCount;
                if (session.IsConnected)
                {
                    anyConnected = true;
                    if (firstConnectedPort == 0)
                    {
                        firstConnectedPort = session.CdpPort;
                    }
                }

                if (summaryBuilder.Length > 0)
                {
                    summaryBuilder.Append(" · ");
                }
                summaryBuilder.Append(session.IsConnected
                    ? $"{session.Profile.Name}:{session.CdpPort}✓"
                    : (session.IsProcessRunning
                        ? $"{session.Profile.Name}:未开调试端口"
                        : $"{session.Profile.Name}:未启动"));

                details.Add(new TargetStatistics(
                    session.Profile.Name,
                    session.IsConnected,
                    session.CdpPort,
                    session.ConfirmationCount,
                    session.IsProcessRunning,
                    session.StatusHint));
            }

            snapshot = new AutomationStatistics(
                totalConfirmations,
                firstConnectedPort,
                anyConnected,
                summaryBuilder.ToString(),
                details);
        }

        StatisticsChanged?.Invoke(this, snapshot);
    }

    /// <summary>
    /// 解析本次运行的监控目标列表。
    /// 配置未提供 Targets（旧版配置）时回退为内置默认双目标；
    /// 仅保留 Enabled 且用户数据目录名非空的目标；按用户数据目录名去重（同名仅保留首个）。
    /// </summary>
    /// <param name="config">自动化配置。</param>
    /// <returns>本次运行的监控目标列表（克隆副本，修改不影响配置实例）。</returns>
    private List<AppTargetProfile> ResolveTargets(AutomationConfig config)
    {
        var configured = config.Targets;
        var source = (configured is null || configured.Count == 0)
            ? AppTargetProfile.CreateDefaults()
            : configured;

        var seenDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<AppTargetProfile>();

        foreach (var target in source)
        {
            if (target is null || !target.Enabled)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(target.UserDataDirectoryName))
            {
                _loggingService.LogWarning(
                    $"监控目标 '{target?.Name}' 未配置用户数据目录名，已跳过。",
                    "监控循环");
                continue;
            }
            if (!seenDirectoryNames.Add(target.UserDataDirectoryName))
            {
                _loggingService.LogWarning(
                    $"监控目标 '{target.Name}' 的用户数据目录 '{target.UserDataDirectoryName}' " +
                    "与前面的目标重复，已跳过。",
                    "监控循环");
                continue;
            }

            result.Add(target.Clone());
        }

        return result;
    }

    /// <summary>
    /// 单个监控目标的守护循环：
    /// 等待目标应用调试端口就绪 → 建立 CDP 连接 → 轮询检测目标文本出现/后台任务待审批 →
    /// 优先处理当前视窗（高危命令拦截跳过，正常操作自动确认） → 若当前视窗无待审批且开启调度，
    /// 自动切换后台任务进行审批并恢复原会话 → 冷却后继续等待。
    /// </summary>
    /// <param name="session">目标会话（承载连接状态与该目标确认计数）。</param>
    /// <param name="config">自动化配置（含目标文本、敏感命令黑名单、后台调度开关等）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task RunTargetMonitorAsync(
        TargetSession session,
        AutomationConfig config,
        CancellationToken cancellationToken)
    {
        var targetDisplay = string.IsNullOrWhiteSpace(config.YesAllowButtonText)
            ? AutomationConfig.DefaultYesAllowButtonText
            : config.YesAllowButtonText.Trim();
        var targetPhrases = AutomationConfig.ParseTargetTexts(targetDisplay);
        var step = session.Profile.Name;

        while (!cancellationToken.IsCancellationRequested && !IsStopped)
        {
            // ===== 阶段 1：确保本目标已通过 CDP 连接（未就绪则后台等待并重试） =====
            if (!IsSessionConnected(session))
            {
                await EnsureConnectedAsync(session, cancellationToken);
                continue;
            }

            // ===== 阶段 2：在全部有效页面上并行事件驱动等待目标交互项或后台任务指示灯 =====
            // 命中类型："approval"（当前视窗出现审批文本）/ "background"（后台任务关注指示）/ null（服务停止）
            string? detection;
            PageSession? matchedPage;
            try
            {
                (detection, matchedPage) = await WaitForTargetTextAsync(
                    session, targetPhrases, targetDisplay, config.EnableBackgroundScheduler, step, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (PlaywrightException ex)
            {
                _loggingService.LogWarning(
                    $"等待 '{targetDisplay}' 时 Playwright 异常，判定 CDP 连接已断开，将自动重新接入。" +
                    $"异常信息：{ex.Message}",
                    step);
                await DisconnectSessionAsync(session);
                continue;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning(
                    $"等待 '{targetDisplay}' 时发生非预期异常，将退避后继续等待。异常信息：{ex.Message}",
                    step);
                try
                {
                    await Task.Delay(ReconnectRetryDelay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                continue;
            }

            if (detection is null)
            {
                break;
            }

            // ===== 阶段 3：优先检查目标页面及各已连接视窗是否有待审批项 =====
            try
            {
                // 用户输入避让守卫（全局防抢焦点）：批准动作前必须避让——无论用户在 Antigravity 聊天框
                // 还是在电脑其他任何窗口打字/组词/操作，一律等待连续空闲达配置阈值后再执行点击/Submit/Enter；
                // 避让期间若审批卡片已被用户手动点掉则立即退出等待。
                var hasCurrentWindowApproval = string.Equals(detection, "approval", StringComparison.Ordinal)
                    || await HasApprovalInAnyPageAsync(session, matchedPage, targetPhrases);

                ApprovalProcessResult result;
                if (hasCurrentWindowApproval)
                {
                    var idleClearedForApproval = await WaitForUserIdleBeforeActionAsync(
                        session,
                        matchedPage,
                        config,
                        "批准当前视窗审批",
                        cancellationToken,
                        isActionStillNeeded: () => HasApprovalInAnyPageAsync(session, matchedPage, targetPhrases));
                    if (!idleClearedForApproval)
                    {
                        break; // 监控已停止
                    }

                    result = await ProcessApprovalAcrossPagesAsync(
                        session, matchedPage, targetPhrases, config.BlockedCommands);
                }
                else
                {
                    result = new ApprovalProcessResult(
                        Found: false,
                        Clicked: false,
                        Submitted: false,
                        IsBlocked: false,
                        BlockReason: string.Empty,
                        DiagInfo: string.Empty,
                        RequestContext: string.Empty);
                }

                if (result.Found && result.Page is not null)
                {
                    var approvalPage = result.Page;
                    var recordTargetText = string.IsNullOrWhiteSpace(result.MatchedText)
                        ? targetDisplay
                        : result.MatchedText;

                    if (result.IsBlocked)
                    {
                        // 敏感高危拦截
                        _loggingService.LogWarning(
                            $"⚠️ [安全拦截] 页面 '{approvalPage.DisplayLabel}' 发现敏感高危操作（命中规则: '{result.BlockReason}'），已跳过自动批准，交由人工确认！\n" +
                            $"  请求正文: {(string.IsNullOrWhiteSpace(result.RequestContext) ? "（未知）" : result.RequestContext)}",
                            step);

                        var blockedRecord = new ApprovalRecord(
                            DateTimeOffset.Now,
                            session.Profile.Name,
                            recordTargetText,
                            result.RequestContext,
                            Clicked: false,
                            EnterSent: false,
                            IsBlocked: true,
                            BlockReason: result.BlockReason);
                        _approvalAuditService.Append(blockedRecord);
                        ApprovalRecorded?.Invoke(this, blockedRecord);

                        RaiseStatusChanged($"[{step}] ⚠️ 已拦截高危操作: {result.BlockReason}");
                    }
                    else
                    {
                        var totalConfirmations = IncrementConfirmationCount(session);
                        _loggingService.LogInfo(
                            $"✓ [全局第{totalConfirmations}次确认 / 本目标第{GetSessionConfirmationCount(session)}次] " +
                            $"在页面 '{approvalPage.DisplayLabel}' 检测到交互行 '{recordTargetText}'",
                            step);
                        RaiseStatisticsChanged();

                        if (!string.IsNullOrWhiteSpace(result.DiagInfo))
                        {
                            _loggingService.LogInfo(result.DiagInfo, step);
                        }

                        if (result.Clicked)
                        {
                            _loggingService.LogInfo("  已点击选中交互行", step);
                        }
                        else
                        {
                            _loggingService.LogInfo("  未能点击交互行容器，将尝试查找提交按钮与 Enter 键确认", step);
                        }

                        var (submitted, enterSent) = await ConfirmPostClickAsync(
                            approvalPage, targetPhrases, result.Submitted, config, step, cancellationToken);

                        var approvalRecord = new ApprovalRecord(
                            DateTimeOffset.Now,
                            session.Profile.Name,
                            recordTargetText,
                            result.RequestContext,
                            result.Clicked || submitted,
                            enterSent,
                            IsBlocked: false);
                        _approvalAuditService.Append(approvalRecord);
                        ApprovalRecorded?.Invoke(this, approvalRecord);

                        RaiseStatusChanged($"[{step}] 已确认 {GetSessionConfirmationCount(session)} 次");
                    }

                    // 当前视窗已处理，冷却后继续下一轮
                    try
                    {
                        await Task.Delay(ConfirmCooldown, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    continue;
                }

                // ===== 阶段 3.5：审批卡片曾出现但处理前已消失 → 非本工具操作，记为人工手动处理 =====
                if (string.Equals(detection, "approval", StringComparison.Ordinal))
                {
                    _loggingService.LogInfo(
                        $"👤 [人工处理] 检测到 '{targetDisplay}' 审批卡片在本工具执行前已消失（非本工具自动批准），" +
                        "判定为用户手动处理（批准/拒绝）或代理侧撤销，已记入审计。",
                        step);

                    var manualRecord = new ApprovalRecord(
                        DateTimeOffset.Now,
                        session.Profile.Name,
                        targetDisplay,
                        RequestContent: "（审批卡片已消失，正文未捕获）",
                        Clicked: false,
                        EnterSent: false,
                        IsBlocked: false,
                        BlockReason: null,
                        Source: "manual");
                    _approvalAuditService.Append(manualRecord);
                    ApprovalRecorded?.Invoke(this, manualRecord);

                    RaiseStatusChanged($"[{step}] 检测到人工手动处理审批");
                }

                // ===== 阶段 4：当前视窗无待审批项，若开启了侧边栏调度，遍历各页面检查后台待审批任务 =====
                if (config.EnableBackgroundScheduler)
                {
                    var handledAnyBackgroundPage = false;
                    foreach (var bgPage in GetOrderedPages(session, matchedPage))
                    {
                        var bgTasks = await GetPendingBackgroundAttentionTasksAsync(bgPage);
                        if (bgTasks.Count == 0)
                        {
                            continue;
                        }

                        handledAnyBackgroundPage = true;

                        // 注意：此处刻意不开启 SafeCursorManager 光标/前台焦点复原作用域。
                        // 后台收割全程为 CDP 页面级操作，从不移动物理光标、也不改变 OS 前台窗口。
                        var originalConv = await GetCurrentConversationAsync(bgPage);
                        var approvedCount = 0;
                        var anySwitched = false;

                        for (var taskIdx = 0; taskIdx < bgTasks.Count; taskIdx++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var bgTask = bgTasks[taskIdx];
                            if (string.IsNullOrWhiteSpace(bgTask.CascadeId)) continue;

                            // 若原工作会话就是这个任务，不需要通过后台调度切入（下一轮主视窗会自动处理）
                            if (string.Equals(bgTask.CascadeId, originalConv.CascadeId, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var idleCleared = await WaitForUserIdleBeforeActionAsync(
                                session, bgPage, config, $"切换至后台任务 '{bgTask.Title}'", cancellationToken);
                            if (!idleCleared)
                            {
                                break;
                            }

                            _loggingService.LogInfo(
                                $"[多任务调度] 在页面 '{bgPage.DisplayLabel}' 发现后台任务 '{bgTask.Title}' (批次 {taskIdx + 1}/{bgTasks.Count}) 处于等待/关注状态，自动切换进入...",
                                step);

                            var switched = await SwitchConversationAsync(bgPage, bgTask.CascadeId, cancellationToken);
                            if (!switched)
                            {
                                _loggingService.LogWarning(
                                    $"[多任务调度] 切换至后台任务 '{bgTask.Title}' 失败，本轮跳过以避免误施加冷却惩罚",
                                    step);
                                continue;
                            }
                            anySwitched = true;

                            var idleClearedForBgApproval = await WaitForUserIdleBeforeActionAsync(
                                session, bgPage, config, $"批准后台任务 '{bgTask.Title}' 的审批", cancellationToken);
                            if (!idleClearedForBgApproval)
                            {
                                break;
                            }

                            var bgResult = await ProcessApprovalWithAdaptiveWaitAsync(
                                bgPage, targetPhrases, config.BlockedCommands, TimeSpan.FromMilliseconds(2500), cancellationToken);

                            if (bgResult.Found)
                            {
                                var bgTargetLabel = string.IsNullOrWhiteSpace(bgResult.MatchedText)
                                    ? targetDisplay
                                    : bgResult.MatchedText;

                                if (bgResult.IsBlocked)
                                {
                                    _loggingService.LogWarning(
                                        $"⚠️ [安全拦截-后台任务: {bgTask.Title}] 操作包含敏感命令规则 '{bgResult.BlockReason}'，已跳过自动批准，交由人工确认！\n" +
                                        $"  请求正文: {(string.IsNullOrWhiteSpace(bgResult.RequestContext) ? "（未知）" : bgResult.RequestContext)}",
                                        step);

                                    var bgBlockedRecord = new ApprovalRecord(
                                        DateTimeOffset.Now,
                                        session.Profile.Name,
                                        bgTargetLabel,
                                        $"[{bgTask.Title}] {bgResult.RequestContext}",
                                        Clicked: false,
                                        EnterSent: false,
                                        IsBlocked: true,
                                        BlockReason: bgResult.BlockReason);
                                    _approvalAuditService.Append(bgBlockedRecord);
                                    ApprovalRecorded?.Invoke(this, bgBlockedRecord);

                                    SetTaskCooldown(bgTask.CascadeId, FalseAlarmCooldown);
                                }
                                else
                                {
                                    var total = IncrementConfirmationCount(session);
                                    _loggingService.LogInfo(
                                        $"✓ [多任务调度-全局第{total}次确认] 后台任务 '{bgTask.Title}' 审批通过并确认",
                                        step);
                                    RaiseStatisticsChanged();

                                    var (bgSubmitted, enterSent) = await ConfirmPostClickAsync(
                                        bgPage, targetPhrases, bgResult.Submitted, config, step, cancellationToken);

                                    var bgRecord = new ApprovalRecord(
                                        DateTimeOffset.Now,
                                        session.Profile.Name,
                                        bgTargetLabel,
                                        $"[{bgTask.Title}] {bgResult.RequestContext}",
                                        bgResult.Clicked || bgSubmitted,
                                        enterSent,
                                        IsBlocked: false);
                                    _approvalAuditService.Append(bgRecord);
                                    ApprovalRecorded?.Invoke(this, bgRecord);
                                    approvedCount++;

                                    SetTaskCooldown(bgTask.CascadeId, PostApprovalDebounce);
                                }
                            }
                            else
                            {
                                _loggingService.LogInfo(
                                    $"[多任务调度] 后台任务 '{bgTask.Title}' 未检测到待审批按钮（可能为常规生成结束提示）",
                                    step);
                                SetTaskCooldown(bgTask.CascadeId, FalseAlarmCooldown);
                            }
                        }

                        // 若曾切入过后台任务，统一执行一次切回原工作会话
                        if (anySwitched && !string.IsNullOrWhiteSpace(originalConv.CascadeId))
                        {
                            var idleClearedForReturn = await WaitForUserIdleBeforeActionAsync(
                                session, bgPage, config, "切回原工作会话", cancellationToken);
                            if (idleClearedForReturn)
                            {
                                await SwitchConversationAsync(bgPage, originalConv.CascadeId, cancellationToken);
                                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
                                _loggingService.LogInfo(
                                    $"[多任务调度] 批量审批处理完毕（共检查 {bgTasks.Count} 个，确认 {approvedCount} 次），已切回原工作会话 '{(string.IsNullOrWhiteSpace(originalConv.Title) ? originalConv.CascadeId : originalConv.Title)}'",
                                    step);
                            }
                        }
                    }

                    if (handledAnyBackgroundPage)
                    {
                        try
                        {
                            await Task.Delay(ConfirmCooldown, cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        continue;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning(
                    $"  处理审批或调度操作异常，将在下一轮重试。异常信息：{ex.Message}",
                    step);
            }

            try
            {
                await Task.Delay(ConfirmCooldown, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        // 循环正常退出（取消令牌触发或服务停止），输出本目标确认次数统计。
        _loggingService.LogInfo(
            $"监控已停止，本次运行该目标共确认 {GetSessionConfirmationCount(session)} 次",
            step);
    }

    /// <summary>
    /// 点击选项后的通用提交收尾流程：优先尝试触发 Submit/Continue 按钮（含同步等待 React 激活），
    /// 若无可用提交按钮且用户未在输入框编辑，则聚焦审批卡片并发送 Enter 键兜底，最后关闭遗留菜单。
    /// </summary>
    private async Task<(bool Submitted, bool EnterSent)> ConfirmPostClickAsync(
        PageSession pageSession,
        string[] targetPhrases,
        bool alreadySubmitted,
        AutomationConfig config,
        string step,
        CancellationToken cancellationToken)
    {
        var submitted = alreadySubmitted;
        if (submitted)
        {
            _loggingService.LogInfo("  已同步点击 Submit/Continue 确认按钮", step);
        }
        else
        {
            // 等待 100ms 允许 React 状态更新并启用提交按钮
            await Task.Delay(100, cancellationToken);
            submitted = await TryClickSubmitButtonAsync(pageSession, targetPhrases);
            if (submitted)
            {
                _loggingService.LogInfo("  已点击 Submit/Continue 确认按钮", step);
            }
        }

        var enterSent = false;
        if (!submitted)
        {
            // 防误发保护：用户正在输入框打字/组词时绝不发送 Enter
            if (await IsUserEditingInPageAsync(pageSession, GetIdleThresholdMs(config)))
            {
                _loggingService.LogInfo("  检测到用户正在输入框编辑，已跳过 Enter 兜底以防误发草稿（仅保留按钮点击路径）", step);
            }
            else
            {
                var cardFocused = await FocusApprovalCardIfPresentAsync(pageSession);
                if (cardFocused)
                {
                    enterSent = await TrySendEnterKeyAsync(pageSession);
                    if (enterSent)
                    {
                        _loggingService.LogInfo("  已通过 Enter 键兜底确认", step);
                    }
                }
                else
                {
                    _loggingService.LogInfo("  交互项点击已生效，审批卡片已关闭（无需 Enter 兜底）", step);
                }
            }
        }

        await DismissOpenMenusAsync(pageSession);
        return (submitted, enterSent);
    }

    private sealed record PageWaitEntry(PageSession PageSession, string WaiterId, Task<JsonElement?> Task);

    /// <summary>
    /// 多页面并行事件驱动等待目标交互项或后台任务指示灯出现：
    /// 同步上下文全部有效页面，为每个页面安装 MutationObserver 等待器，任意页面命中即立即取消其余页等待器并返回。
    /// </summary>
    private async Task<(string? Detection, PageSession? MatchedPage)> WaitForTargetTextAsync(
        TargetSession session,
        string[] targetPhrases,
        string targetDisplay,
        bool enableScheduler,
        string step,
        CancellationToken cancellationToken)
    {
        var monitorStartedAt = DateTime.UtcNow;

        while (!cancellationToken.IsCancellationRequested && !IsStopped)
        {
            var versionBeforeSync = GetTopologyVersion(session);
            await SyncSessionPagesAsync(session, cancellationToken);
            var pages = GetPageSessionsSnapshot(session);
            if (pages.Length == 0)
            {
                if (!IsBrowserAlive(session))
                {
                    throw new PlaywrightException("CDP 浏览器连接已断开（无可用页面）");
                }

                await Task.Delay(NavigationRetryDelay, cancellationToken);
                continue;
            }

            var coolingCids = GetCoolingDownCascadeIds();
            using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            SetTopologyCts(session, roundCts);
            if (GetTopologyVersion(session) != versionBeforeSync)
            {
                // 同步页面期间有新的页面/iframe 拓扑变化：跳过本轮无意义的等待器安装，短暂防抖后立即重新同步。
                ClearTopologyCts(session, roundCts);
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                continue;
            }

            var activeEntries = new List<PageWaitEntry>(pages.Length);
            try
            {
                foreach (var pageSession in pages)
                {
                    var waiterId = Guid.NewGuid().ToString("N");
                    var waitTask = EvaluateViaCdpAsync(
                        pageSession,
                        BuildWaiterExpression(targetPhrases, waiterId, enableScheduler, coolingCids),
                        awaitPromise: true);
                    activeEntries.Add(new PageWaitEntry(pageSession, waiterId, waitTask));
                }

                var heartbeatTask = Task.Delay(HeartbeatInterval, roundCts.Token);
                var topologyTask = Task.Delay(Timeout.InfiniteTimeSpan, roundCts.Token);

                while (activeEntries.Count > 0 && !cancellationToken.IsCancellationRequested && !IsStopped)
                {
                    var waitables = new List<Task>(activeEntries.Count + 2);
                    foreach (var entry in activeEntries)
                    {
                        waitables.Add(entry.Task);
                    }
                    waitables.Add(heartbeatTask);
                    waitables.Add(topologyTask);

                    var completed = await Task.WhenAny(waitables);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (completed == heartbeatTask)
                    {
                        await CancelPendingWaitersAsync(activeEntries);
                        _loggingService.LogInfo(
                            $"仍在监控中 - 已等待 {(int)(DateTime.UtcNow - monitorStartedAt).TotalSeconds} 秒" +
                            $"（共监控 {pages.Length} 个页面），尚未检测到包含 '{targetDisplay}' 的交互项",
                            step);
                        RaiseStatusChanged($"[{step}] 监控中（{pages.Length}页） - 等待 '{targetDisplay}' 出现");
                        break;
                    }

                    if (completed == topologyTask)
                    {
                        // 新页面打开或已有页面关闭：结束本轮并重新同步页面集合
                        await CancelPendingWaitersAsync(activeEntries);
                        break;
                    }

                    var hit = activeEntries.First(e => ReferenceEquals(e.Task, completed));
                    activeEntries.Remove(hit);

                    JsonElement? result;
                    try
                    {
                        result = await hit.Task;
                    }
                    catch (Exception ex) when (IsTransientNavigationError(ex))
                    {
                        // 单页/单帧瞬时导航：本轮停止等待该视图，其余视图继续挂起
                        continue;
                    }
                    catch (Exception ex) when (IsTargetClosedError(ex) || hit.PageSession.IsClosed)
                    {
                        await RemovePageSessionAsync(session, hit.PageSession);
                        await CancelPendingWaitersAsync(activeEntries);
                        if (!IsBrowserAlive(session))
                        {
                            if (ex is PlaywrightException)
                            {
                                throw;
                            }
                            throw new PlaywrightException("CDP 浏览器连接已断开", ex);
                        }

                        // 立即跳出本轮等待，让外层循环重新 SyncSessionPagesAsync 并为任何新重建的 iframe 立即安装等待器（避免等 60 秒心跳）。
                        break;
                    }
                    catch (CdpCommandException)
                    {
                        // 单个内嵌 iframe 的非致命协议错误：忽略该帧本轮等待，不中断整会话。
                        continue;
                    }
                    catch (PlaywrightException)
                    {
                        await CancelPendingWaitersAsync(activeEntries);
                        throw;
                    }

                    string? detection = null;
                    if (result is not null
                        && result.Value.TryGetProperty("result", out var resultElement)
                        && resultElement.TryGetProperty("value", out var valueElement)
                        && valueElement.ValueKind == JsonValueKind.String)
                    {
                        detection = valueElement.GetString();
                    }

                    if (!string.IsNullOrEmpty(detection))
                    {
                        await CancelPendingWaitersAsync(activeEntries);
                        return (detection, hit.PageSession);
                    }
                }

                // 若本轮所有页面都因瞬时状态提前结束（false 或导航异常），稍候再重装，避免紧密空转
                if (activeEntries.Count == 0 && !cancellationToken.IsCancellationRequested && !IsStopped && !roundCts.IsCancellationRequested)
                {
                    await Task.Delay(NavigationRetryDelay, cancellationToken);
                }
            }
            finally
            {
                ClearTopologyCts(session, roundCts);
                if (!roundCts.IsCancellationRequested)
                {
                    try
                    {
                        roundCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // ignore
                    }
                }
                ObserveFault(heartbeatTaskFallback: activeEntries);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return (null, null); // 服务已停止（未取消）：返回 null 让调用方退出循环。
    }

    private static void ObserveFault(List<PageWaitEntry> heartbeatTaskFallback)
    {
        foreach (var entry in heartbeatTaskFallback)
        {
            ObserveFault(entry.Task);
        }
    }

    /// <summary>
    /// 批量取消尚未完成的页面等待器并观察其潜在异常（best-effort）。
    /// </summary>
    private async Task CancelPendingWaitersAsync(List<PageWaitEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var snapshot = entries.ToArray();
        entries.Clear();

        var cancelTasks = new List<Task>(snapshot.Length);
        foreach (var entry in snapshot)
        {
            ObserveFault(entry.Task);
            cancelTasks.Add(CancelWaiterAsync(entry.PageSession, entry.WaiterId));
        }

        try
        {
            await Task.WhenAny(Task.WhenAll(cancelTasks), Task.Delay(TimeSpan.FromSeconds(1)));
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>
    /// 取消页面内指定等待器（best-effort，任何失败均吞没）。
    /// </summary>
    private async Task CancelWaiterAsync(PageSession pageSession, string waiterId)
    {
        try
        {
            await EvaluateViaCdpAsync(pageSession, BuildCancelWaiterExpression(waiterId), awaitPromise: false);
        }
        catch
        {
            // best-effort：连接已断开等场景下忽略。
        }
    }

    /// <summary>
    /// 取消目标全部页面内遗留等待器（best-effort，最多等待 2 秒）。
    /// </summary>
    private async Task CancelAllWaitersAsync(TargetSession session)
    {
        var pages = GetPageSessionsSnapshot(session);
        if (pages.Length == 0)
        {
            return;
        }

        try
        {
            var tasks = pages.Select(async pageSession =>
            {
                try
                {
                    var sendTask = pageSession.SendCdpAsync("Runtime.evaluate", new Dictionary<string, object>
                    {
                        ["expression"] = CancelAllWaitersExpressionJs,
                        ["returnByValue"] = true
                    });
                    ObserveFault(sendTask);
                    await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(2)));
                }
                catch
                {
                    // best-effort
                }
            });

            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(2)));
        }
        catch
        {
            // best-effort：忽略。
        }
    }

    /// <summary>
    /// 观察被放弃任务的异常，避免触发 UnobservedTaskException。
    /// </summary>
    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 组装事件驱动等待器的完整调用表达式：
    /// (function(targets, waiterId, enableScheduler, coolingDownCids){ ...body... })(...).
    /// </summary>
    private static string BuildWaiterExpression(
        string[] targetPhrases,
        string waiterId,
        bool enableScheduler,
        string[]? coolingDownCids)
    {
        return "(function(targets, waiterId, enableScheduler, coolingDownCids){" + WaitForTargetTextBodyJs + "})(" +
               JsonSerializer.Serialize(targetPhrases) + "," +
               JsonSerializer.Serialize(waiterId) + "," +
               (enableScheduler ? "true" : "false") + "," +
               JsonSerializer.Serialize(coolingDownCids ?? Array.Empty<string>()) + ");";
    }

    /// <summary>
    /// 组装查找侧边栏待关注后台任务调用表达式。
    /// </summary>
    private static string BuildFindBackgroundAttentionExpression(string[]? coolingDownCids)
    {
        return "(function(coolingDownCids){" + FindBackgroundAttentionTaskBodyJs + "})(" +
               JsonSerializer.Serialize(coolingDownCids ?? Array.Empty<string>()) + ");";
    }

    /// <summary>
    /// 组装带敏感拦截规则的查找处理表达式。
    /// </summary>
    private static string BuildCallExpressionWithBlocked(
        string functionBodyJs,
        string[] targetPhrases,
        IEnumerable<string>? blockedRules)
    {
        var rules = (blockedRules ?? Enumerable.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .ToArray();

        return "(function(targets, blockedRules){" + functionBodyJs + "})(" +
               JsonSerializer.Serialize(targetPhrases) + "," +
               JsonSerializer.Serialize(rules) + ");";
    }

    /// <summary>
    /// 组装提交按钮点击调用表达式（传入目标短语列表，避免误点选项自身）。
    /// </summary>
    private static string BuildSubmitApprovalExpression(string[] targetPhrases)
    {
        return "(function(targets){" + SubmitApprovalBodyJs + "})(" +
               JsonSerializer.Serialize(targetPhrases) + ");";
    }

    /// <summary>
    /// 组装切换会话表达式。
    /// </summary>
    private static string BuildSwitchConversationExpression(string cascadeId)
    {
        return "(function(targetCid){" + SwitchConversationBodyJs + "})(" +
               JsonSerializer.Serialize(cascadeId) + ");";
    }

    /// <summary>
    /// 组装取消指定等待器的完整调用表达式。
    /// </summary>
    private static string BuildCancelWaiterExpression(string waiterId)
    {
        return "(function(waiterId){" + CancelWaiterBodyJs + "})(" +
               JsonSerializer.Serialize(waiterId) + ");";
    }

    /// <summary>
    /// 判断异常是否为页面/iframe 导航或刷新导致的瞬时错误
    /// （执行上下文销毁、框架分离等）。此类错误在页面加载完成后自然恢复，
    /// 不应触发断线重连。
    /// </summary>
    /// <param name="ex">CDP 或 Playwright 异常。</param>
    /// <returns>true 表示为导航类瞬时错误。</returns>
    private static bool IsTransientNavigationError(Exception ex)
    {
        if (ex is not PlaywrightException and not CdpCommandException)
        {
            return false;
        }

        var message = ex.Message ?? string.Empty;
        return message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Cannot find object", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Inspected target navigated", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Frame was detached", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断异常是否为单个页面、iframe 或 CDP Target 关闭错误。
    /// 用于在多页面/多帧场景下仅移除已关闭视图，保持其余窗口继续监控。
    /// </summary>
    private static bool IsTargetClosedError(Exception ex)
    {
        if (ex is CdpTargetClosedException)
        {
            return true;
        }

        if (ex is not PlaywrightException and not CdpCommandException)
        {
            return false;
        }

        var message = ex.Message ?? string.Empty;
        return message.Contains("Target closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Target page, context or browser has been closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Session closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("No target with given id", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Target crashed", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 确保指定目标已通过 CDP 连接，并接入其全部有效的非 DevTools/非空白页面。
    /// 支持多通道发现（DevToolsActivePort → 命令行参数 → 运行中进程回环 TCP 监听扫描），
    /// 并精确区分"应用未启动"与"进程已运行但未开启 CDP 调试端口"。
    /// </summary>
    private async Task EnsureConnectedAsync(TargetSession session, CancellationToken cancellationToken)
    {
        var step = session.Profile.Name;
        var waitRounds = 0; // 等待轮数，用于首条提示与周期性心跳日志。
        bool? lastLoggedProcessRunning = null;

        while (!cancellationToken.IsCancellationRequested && !IsStopped)
        {
            // ----- 步骤 1：多通道发现 CDP 端口与进程运行状态 -----
            CdpDiscoveryResult discovery;
            try
            {
                discovery = await CdpDiscoveryHelper.DiscoverAsync(session.Profile, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                discovery = new CdpDiscoveryResult(
                    Port: null,
                    EndpointHost: "127.0.0.1",
                    IsProcessRunning: false,
                    RunningProcessCount: 0,
                    DiscoverySource: "Error",
                    InspectedPorts: Array.Empty<int>(),
                    DiagnosticMessage: $"探测异常：{ex.Message}");
            }

            var statusChanged = false;
            lock (_resourceLock)
            {
                if (session.IsProcessRunning != discovery.IsProcessRunning ||
                    !string.Equals(session.StatusHint, discovery.DiagnosticMessage, StringComparison.Ordinal))
                {
                    session.IsProcessRunning = discovery.IsProcessRunning;
                    session.StatusHint = discovery.DiagnosticMessage;
                    statusChanged = true;
                }
            }
            if (statusChanged)
            {
                RaiseStatisticsChanged();
            }

            if (discovery.Port is not int cdpPort)
            {
                waitRounds++;
                var stateFlipped = lastLoggedProcessRunning != discovery.IsProcessRunning;
                if (stateFlipped)
                {
                    lastLoggedProcessRunning = discovery.IsProcessRunning;
                    waitRounds = 1;
                    var suggestedPort = session.Profile.DebugPort is > 0 and <= 65535
                        ? session.Profile.DebugPort
                        : AppTargetProfile.GetDefaultDebugPort(session.Profile.Name);

                    if (discovery.IsProcessRunning)
                    {
                        _loggingService.LogWarning(
                            $"检测到 {step} 进程正在运行（共 {discovery.RunningProcessCount} 个进程），" +
                            $"但未发现有效 CDP 调试端口（{discovery.DiagnosticMessage}）。" +
                            $"请点击界面「调试重启」按钮，或为启动参数添加 --remote-debugging-port={suggestedPort}；" +
                            $"将每 {(int)AppAvailabilityRetryDelay.TotalSeconds} 秒自动重试",
                            step);
                        RaiseStatusChanged($"[{step}] 已运行但未开调试端口，请点击「调试重启」");
                    }
                    else
                    {
                        _loggingService.LogInfo(
                            $"未检测到运行中的 {step} 进程（{discovery.DiagnosticMessage}），" +
                            $"将每 {(int)AppAvailabilityRetryDelay.TotalSeconds} 秒自动等待应用启动",
                            step);
                        RaiseStatusChanged($"[{step}] 等待应用启动...");
                    }
                }
                else if (waitRounds % AvailabilityHeartbeatIntervalRounds == 0)
                {
                    var waitedSec = waitRounds * (int)AppAvailabilityRetryDelay.TotalSeconds;
                    if (discovery.IsProcessRunning)
                    {
                        _loggingService.LogInfo(
                            $"进程仍在运行但未开启 CDP 调试端口 - 已等待约 {waitedSec} 秒（{discovery.DiagnosticMessage}，可点击「调试重启」）",
                            step);
                    }
                    else
                    {
                        _loggingService.LogInfo(
                            $"仍在等待应用启动 - 已等待约 {waitedSec} 秒",
                            step);
                    }
                }

                await Task.Delay(AppAvailabilityRetryDelay, cancellationToken);
                continue;
            }

            // ----- 步骤 2：通过 CDP 连接目标应用并同步所有有效页面 -----
            IPlaywright? playwright = null;
            IBrowser? browser = null;
            var attachedToSession = false;
            try
            {
                var cdpEndpoint = $"http://{discovery.EndpointHost}:{cdpPort}";

                playwright = await Playwright.CreateAsync();
                browser = await playwright.Chromium.ConnectOverCDPAsync(cdpEndpoint);

                if (browser.Contexts.Count == 0)
                {
                    throw new InvalidOperationException(
                        "已通过 CDP 连接，但未发现任何浏览器上下文，无法获取主窗口页面。");
                }

                var context = browser.Contexts[0];
                if (context.Pages.Count == 0)
                {
                    throw new InvalidOperationException(
                        "已通过 CDP 连接，但当前上下文未发现任何页面（主窗口可能尚未打开）。");
                }

                EventHandler<IPage> pageOpenedHandler = (_, _) => SignalTopologyChanged(session);

                lock (_resourceLock)
                {
                    session.Playwright = playwright;
                    session.Browser = browser;
                    session.Context = context;
                    session.CdpPort = cdpPort;
                    session.CdpEndpointHost = discovery.EndpointHost;
                    session.IsProcessRunning = true;
                    session.StatusHint = $"已通过 {discovery.DiscoverySource} 连接（端口 {cdpPort}）";
                    session.PageOpenedHandler = pageOpenedHandler;
                    session.Pages.Clear();
                    playwright = null;
                    browser = null;
                    attachedToSession = true;
                }

                context.Page += pageOpenedHandler;

                // 先挂载浏览器级 Target 监听（感知跨源 OOPIF iframe / webview 动态创建、导航与销毁），
                // 再执行首次全量页面与内嵌帧同步，避免连接窗口期内遗漏新创建的 iframe。
                await AttachBrowserTargetWatcherAsync(session, cancellationToken);
                await SyncSessionPagesAsync(session, cancellationToken);

                var pagesSnapshot = GetPageSessionsSnapshot(session);
                if (pagesSnapshot.Length == 0)
                {
                    throw new InvalidOperationException(
                        $"已通过 CDP 端口 {cdpPort} 连接（共发现 {context.Pages.Count} 个页面），但未能附加任何有效工作台页面。");
                }

                lock (_resourceLock)
                {
                    session.IsConnected = true;
                }
                RaiseStatisticsChanged();

                var pageLabels = string.Join(" | ", pagesSnapshot.Select(FormatPageLabel));
                var embeddedCount = pagesSnapshot.Count(p => p.IsEmbeddedFrame);
                var topLevelCount = pagesSnapshot.Length - embeddedCount;
                var scopeDesc = embeddedCount > 0
                    ? $"监控 {pagesSnapshot.Length} 个视图（{topLevelCount} 个主页面 + {embeddedCount} 个内嵌 iframe）"
                    : $"监控 {pagesSnapshot.Length} 个页面";
                _loggingService.LogInfo(
                    $"已通过 CDP 连接（端口 {cdpPort}，发现方式：{discovery.DiscoverySource}），{scopeDesc}：[{pageLabels}]（上下文共 {context.Pages.Count} 个页面）",
                    step);
                RaiseStatusChanged($"[{step}] 已连接（端口 {cdpPort}，{pagesSnapshot.Length}页），监控中");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (attachedToSession)
                {
                    await DisconnectSessionAsync(session, raiseStatistics: false);
                }
                throw;
            }
            catch (Exception ex)
            {
                if (attachedToSession)
                {
                    await DisconnectSessionAsync(session, raiseStatistics: false);
                }

                _loggingService.LogWarning(
                    $"通过 CDP 端口 {cdpPort} 连接失败，{(int)AppAvailabilityRetryDelay.TotalSeconds} 秒后重试。" +
                    $"异常信息：{ex.Message}",
                    step);
                await Task.Delay(AppAvailabilityRetryDelay, cancellationToken);
            }
            finally
            {
                if (browser is not null)
                {
                    try { await browser.CloseAsync(); } catch { }
                }
                if (playwright is not null)
                {
                    try { playwright.Dispose(); } catch { }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 为目标会话挂载浏览器级 CDP Target 监听器（Target.setDiscoverTargets），
    /// 毫秒级感知跨源 OOPIF iframe / webview 的创建、URL 变更与销毁，触发拓扑重同步。
    /// 监听失败按降级容错处理（心跳与主页面事件仍会持续重同步）。
    /// </summary>
    private async Task AttachBrowserTargetWatcherAsync(TargetSession session, CancellationToken cancellationToken)
    {
        string endpointHost;
        int cdpPort;
        lock (_resourceLock)
        {
            endpointHost = session.CdpEndpointHost;
            cdpPort = session.CdpPort;
        }

        if (cdpPort <= 0 || string.IsNullOrWhiteSpace(endpointHost))
        {
            return;
        }

        RawCdpClient? watcher = null;
        try
        {
            var browserWsUrl = await CdpDiscoveryHelper.GetBrowserWebSocketUrlAsync(
                endpointHost, cdpPort, cancellationToken);
            if (string.IsNullOrWhiteSpace(browserWsUrl))
            {
                return;
            }

            watcher = await RawCdpClient.ConnectAsync(
                browserWsUrl, TimeSpan.FromSeconds(5), cancellationToken);

            Action<string, JsonElement?> eventHandler = (method, eventParams) =>
                HandleBrowserTargetEvent(session, method, eventParams);
            Action closeHandler = () => SignalTopologyChanged(session);

            watcher.EventReceived += eventHandler;
            watcher.Closed += closeHandler;

            using var enableCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            enableCts.CancelAfter(TimeSpan.FromSeconds(3));
            await watcher.SendAsync("Target.setDiscoverTargets", new Dictionary<string, object>
            {
                ["discover"] = true
            }, enableCts.Token);

            lock (_resourceLock)
            {
                session.BrowserTargetWatcher = watcher;
                session.BrowserWatcherEventHandler = eventHandler;
                session.BrowserWatcherCloseHandler = closeHandler;
                watcher = null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning(
                $"启用浏览器级 Target 监听失败（将降级为周期性同步内嵌 iframe）：{ex.Message}",
                session.Profile.Name);
        }
        finally
        {
            if (watcher is not null)
            {
                try { await watcher.DisposeAsync(); } catch { }
            }
        }
    }

    /// <summary>
    /// 处理浏览器级 Target.targetCreated / targetInfoChanged / targetDestroyed 事件，
    /// 仅在关注的内嵌 iframe / webview 拓扑真实变化时触发重同步，避免标题/SPA 切换引起无效抖动。
    /// </summary>
    private void HandleBrowserTargetEvent(TargetSession session, string method, JsonElement? eventParams)
    {
        if (eventParams is null || eventParams.Value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var root = eventParams.Value;
        if (string.Equals(method, "Target.targetDestroyed", StringComparison.Ordinal))
        {
            if (root.TryGetProperty("targetId", out var idElem) && idElem.ValueKind == JsonValueKind.String)
            {
                var targetId = idElem.GetString();
                if (!string.IsNullOrWhiteSpace(targetId) && IsTrackedEmbeddedTarget(session, targetId))
                {
                    SignalTopologyChanged(session);
                }
            }
            return;
        }

        if (!string.Equals(method, "Target.targetCreated", StringComparison.Ordinal) &&
            !string.Equals(method, "Target.targetInfoChanged", StringComparison.Ordinal))
        {
            return;
        }

        if (!root.TryGetProperty("targetInfo", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var type = info.TryGetProperty("type", out var tElem) && tElem.ValueKind == JsonValueKind.String
            ? tElem.GetString() ?? string.Empty
            : string.Empty;
        if (!IsEmbeddedFrameTargetType(type))
        {
            return;
        }

        var targetId2 = info.TryGetProperty("targetId", out var tidElem) && tidElem.ValueKind == JsonValueKind.String
            ? tidElem.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(targetId2))
        {
            return;
        }

        var url = info.TryGetProperty("url", out var uElem) && uElem.ValueKind == JsonValueKind.String
            ? uElem.GetString() ?? string.Empty
            : string.Empty;
        var title = info.TryGetProperty("title", out var titleElem) && titleElem.ValueKind == JsonValueKind.String
            ? titleElem.GetString() ?? string.Empty
            : string.Empty;

        var supported = IsSupportedEmbeddedFrameUrl(url);
        PageSession? existing = null;
        lock (_resourceLock)
        {
            foreach (var ps in session.Pages)
            {
                if (ps.IsEmbeddedFrame && string.Equals(ps.TargetId, targetId2, StringComparison.Ordinal))
                {
                    existing = ps;
                    break;
                }
            }

            if (existing is not null)
            {
                existing.Url = url;
                if (!IsUrlLikeTitle(title, url))
                {
                    existing.Title = title;
                }
            }
        }

        if (existing is null)
        {
            if (supported)
            {
                SignalTopologyChanged(session);
            }
        }
        else if (!supported)
        {
            SignalTopologyChanged(session);
        }
    }

    private bool IsTrackedEmbeddedTarget(TargetSession session, string targetId)
    {
        lock (_resourceLock)
        {
            foreach (var ps in session.Pages)
            {
                if (ps.IsEmbeddedFrame && string.Equals(ps.TargetId, targetId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// 同步目标会话下的有效视图列表（包含顶层页面与跨源 OOPIF iframe / webview）：
    /// 过滤 DevTools、扩展与空白辅助页；自动清理已关闭页面/帧，
    /// 并为新发现的顶层页面（Playwright CDP）及内嵌跨源帧（RawCdpClient 直连）创建独立 CDP 会话。
    /// 单视图附加失败不会阻断其余视图的监控。
    /// </summary>
    private async Task SyncSessionPagesAsync(TargetSession session, CancellationToken cancellationToken)
    {
        IBrowserContext? context;
        PageSession[] existingSnapshot;
        string endpointHost;
        int cdpPort;
        lock (_resourceLock)
        {
            context = session.Context;
            existingSnapshot = session.Pages.ToArray();
            endpointHost = session.CdpEndpointHost;
            cdpPort = session.CdpPort;
        }

        if (context is null)
        {
            return;
        }

        IPage[] allPages;
        try
        {
            allPages = context.Pages.ToArray();
        }
        catch
        {
            return;
        }

        var candidates = allPages
            .Where(p => !p.IsClosed && !IsIgnoredAuxiliaryUrl(p.Url))
            .ToArray();

        var candidateSet = new HashSet<IPage>(candidates);
        var toRemoveTopLevel = existingSnapshot
            .Where(ps => !ps.IsEmbeddedFrame && (ps.Page is null || ps.Page.IsClosed || !candidateSet.Contains(ps.Page)))
            .ToArray();

        foreach (var stale in toRemoveTopLevel)
        {
            await RemovePageSessionAsync(session, stale);
        }

        var trackedPages = new HashSet<IPage>(
            GetPageSessionsSnapshot(session)
                .Where(ps => ps.Page is not null)
                .Select(ps => ps.Page!));

        var newlyAddedLabels = new List<string>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (trackedPages.Contains(candidate) || candidate.IsClosed)
            {
                continue;
            }

            try
            {
                // 使用原始 CDP 会话执行 Runtime.evaluate，绕过工作台页面 Trusted Types CSP 限制。
                // 附加超时保护，防止个别冻结/加载中的隐藏页面无限阻塞监控循环。
                var cdpSessionTask = context.NewCDPSessionAsync(candidate);
                var completedCdp = await Task.WhenAny(
                    cdpSessionTask,
                    Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
                if (completedCdp != cdpSessionTask)
                {
                    ObserveFault(cdpSessionTask);
                    throw new TimeoutException("创建页面 CDP 会话超时（5 秒）");
                }
                var cdpSession = await cdpSessionTask;

                string title;
                try
                {
                    var titleTask = candidate.TitleAsync();
                    var completedTitle = await Task.WhenAny(
                        titleTask,
                        Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
                    if (completedTitle == titleTask)
                    {
                        title = await titleTask;
                    }
                    else
                    {
                        ObserveFault(titleTask);
                        title = string.Empty;
                    }
                }
                catch
                {
                    title = string.Empty;
                }

                EventHandler<IPage> closeHandler = (_, _) => SignalTopologyChanged(session);
                candidate.Close += closeHandler;

                var pageSession = new PageSession
                {
                    Page = candidate,
                    PlaywrightCdp = cdpSession,
                    TargetType = "page",
                    Title = title ?? string.Empty,
                    Url = candidate.Url ?? string.Empty,
                    CloseHandler = closeHandler
                };

                lock (_resourceLock)
                {
                    session.Pages.Add(pageSession);
                }

                await CleanupLegacyDomAttributesAsync(pageSession);
                newlyAddedLabels.Add(FormatPageLabel(pageSession));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning(
                    $"附加页面 ({candidate.Url}) 的 CDP 会话失败，已跳过该页，继续其余页面监控。异常：{ex.Message}",
                    session.Profile.Name);
            }
        }

        // ===== 阶段 B：同步跨源 OOPIF iframe / webview 目标（解决 Antigravity IDE / VS Code Webview 审批不可见问题） =====
        if (cdpPort > 0 && !string.IsNullOrWhiteSpace(endpointHost))
        {
            var allTargets = await CdpDiscoveryHelper.ListTargetsAsync(endpointHost, cdpPort, cancellationToken);
            var embeddedCandidates = allTargets
                .Where(t => IsEmbeddedFrameTargetType(t.Type)
                            && !string.IsNullOrWhiteSpace(t.Id)
                            && !string.IsNullOrWhiteSpace(t.WebSocketDebuggerUrl)
                            && IsSupportedEmbeddedFrameUrl(t.Url))
                .ToArray();

            var liveEmbeddedIds = new HashSet<string>(
                embeddedCandidates.Select(t => t.Id),
                StringComparer.Ordinal);

            var currentEmbedded = GetPageSessionsSnapshot(session)
                .Where(ps => ps.IsEmbeddedFrame)
                .ToArray();

            foreach (var existingEmb in currentEmbedded)
            {
                var missingFromList = allTargets.Count > 0 &&
                                      (string.IsNullOrWhiteSpace(existingEmb.TargetId) ||
                                       !liveEmbeddedIds.Contains(existingEmb.TargetId));
                if (existingEmb.IsClosed || missingFromList)
                {
                    await RemovePageSessionAsync(session, existingEmb);
                }
            }

            var trackedEmbeddedById = new Dictionary<string, PageSession>(StringComparer.Ordinal);
            foreach (var ps in GetPageSessionsSnapshot(session))
            {
                if (ps.IsEmbeddedFrame && !string.IsNullOrWhiteSpace(ps.TargetId))
                {
                    trackedEmbeddedById[ps.TargetId] = ps;
                }
            }

            foreach (var target in embeddedCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (trackedEmbeddedById.TryGetValue(target.Id, out var alreadyTracked))
                {
                    alreadyTracked.Url = target.Url;
                    if (!IsUrlLikeTitle(target.Title, target.Url))
                    {
                        alreadyTracked.Title = target.Title;
                    }
                    continue;
                }

                RawCdpClient? rawCdp = null;
                Action? rawCloseHandler = null;
                try
                {
                    rawCdp = await RawCdpClient.ConnectAsync(
                        target.WebSocketDebuggerUrl,
                        TimeSpan.FromSeconds(5),
                        cancellationToken);

                    rawCloseHandler = () => SignalTopologyChanged(session);
                    rawCdp.Closed += rawCloseHandler;

                    var pageSession = new PageSession
                    {
                        RawCdp = rawCdp,
                        TargetId = target.Id,
                        TargetType = target.Type.ToLowerInvariant(),
                        Title = IsUrlLikeTitle(target.Title, target.Url)
                            ? string.Empty
                            : target.Title,
                        Url = target.Url,
                        RawCloseHandler = rawCloseHandler
                    };

                    // iframe 目标在 /json/list 中的 title 常为原始 URL，尝试读取其真实 document.title 提升日志可读性。
                    if (string.IsNullOrWhiteSpace(pageSession.Title))
                    {
                        try
                        {
                            var docTitleTask = EvaluateStringViaCdpAsync(pageSession, "document.title || ''");
                            var completedDocTitle = await Task.WhenAny(
                                docTitleTask,
                                Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
                            if (completedDocTitle == docTitleTask)
                            {
                                var docTitle = await docTitleTask;
                                if (!string.IsNullOrWhiteSpace(docTitle))
                                {
                                    pageSession.Title = docTitle.Trim();
                                }
                            }
                            else
                            {
                                ObserveFault(docTitleTask);
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            // 读取标题失败不影响接入监控。
                        }
                    }

                    lock (_resourceLock)
                    {
                        session.Pages.Add(pageSession);
                        // 只有在 pageSession 正式登记进 session.Pages 后才移交所有权，避免中途取消/异常时泄漏 WebSocket。
                        rawCdp = null;
                    }

                    await CleanupLegacyDomAttributesAsync(pageSession);
                    newlyAddedLabels.Add(FormatPageLabel(pageSession));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (rawCdp is not null)
                    {
                        if (rawCloseHandler is not null)
                        {
                            try { rawCdp.Closed -= rawCloseHandler; } catch { }
                        }
                        try { await rawCdp.DisposeAsync(); } catch { }
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    if (rawCdp is not null)
                    {
                        if (rawCloseHandler is not null)
                        {
                            try { rawCdp.Closed -= rawCloseHandler; } catch { }
                        }
                        try { await rawCdp.DisposeAsync(); } catch { }
                    }
                    _loggingService.LogWarning(
                        $"附加内嵌 {target.Type} ({ShortenUrlForDisplay(target.Url)}) 的 CDP 会话失败，已跳过该帧，继续其余视图监控。异常：{ex.Message}",
                        session.Profile.Name);
                }
            }
        }

        if (newlyAddedLabels.Count > 0 && IsSessionConnected(session))
        {
            var totalPages = GetPageSessionsSnapshot(session).Length;
            _loggingService.LogInfo(
                $"新接入监控视图：[{string.Join(" | ", newlyAddedLabels)}]（当前共监控 {totalPages} 个有效视图）",
                session.Profile.Name);
        }
    }

    /// <summary>
    /// 从目标会话中移除单个页面或内嵌 iframe，解绑事件并 best-effort 分离/关闭其 CDP 会话。
    /// </summary>
    private async Task RemovePageSessionAsync(TargetSession session, PageSession pageSession)
    {
        bool removed;
        lock (_resourceLock)
        {
            removed = session.Pages.Remove(pageSession);
        }

        if (!removed)
        {
            return;
        }

        if (pageSession.Page is not null && pageSession.CloseHandler is not null)
        {
            try { pageSession.Page.Close -= pageSession.CloseHandler; } catch { }
            pageSession.CloseHandler = null;
        }

        if (pageSession.RawCdp is not null && pageSession.RawCloseHandler is not null)
        {
            try { pageSession.RawCdp.Closed -= pageSession.RawCloseHandler; } catch { }
            pageSession.RawCloseHandler = null;
        }

        if (pageSession.PlaywrightCdp is not null)
        {
            try
            {
                var detachTask = pageSession.PlaywrightCdp.DetachAsync();
                ObserveFault(detachTask);
                await Task.WhenAny(detachTask, Task.Delay(TimeSpan.FromSeconds(2)));
            }
            catch { }
        }

        if (pageSession.RawCdp is not null)
        {
            try
            {
                var disposeTask = pageSession.RawCdp.DisposeAsync().AsTask();
                ObserveFault(disposeTask);
                await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(2)));
            }
            catch { }
        }
    }

    private static bool IsEmbeddedFrameTargetType(string? type)
    {
        return string.Equals(type, "iframe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "webview", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断内嵌 iframe / webview URL 是否属于目标 IDE / Antigravity 本地或 Webview 视图，
    /// 避免误接入用户在内置浏览器预览中打开的外部公网页面。
    /// </summary>
    private static bool IsSupportedEmbeddedFrameUrl(string? url)
    {
        if (IsIgnoredAuxiliaryUrl(url))
        {
            return false;
        }

        var trimmed = url!.Trim();
        if (trimmed.StartsWith("vscode-webview://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("vscode-file://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("app://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
        {
            if (uri.IsLoopback)
            {
                return true;
            }

            var host = uri.Host;
            if (host.EndsWith(".vscode-webview.net", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".vscode-cdn.net", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUrlLikeTitle(string? title, string? url)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        if (string.Equals(trimmed, url, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Chromium /json/list 与 Target 事件对 iframe 的 title 常返回 HTML 转义后的原始 URL（含 &amp;）。
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("vscode-webview://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("vscode-file://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var decoded = System.Net.WebUtility.HtmlDecode(trimmed);
        return string.Equals(decoded, url, StringComparison.OrdinalIgnoreCase);
    }

    private static string ShortenUrlForDisplay(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var trimmed = url.Trim();
        var queryIdx = trimmed.IndexOf('?');
        var display = queryIdx > 0 && trimmed.Length > 80
            ? trimmed.Substring(0, queryIdx)
            : trimmed;
        return display.Length > 100 ? display.Substring(0, 97) + "..." : display;
    }

    private static bool IsDevToolsOrExtensionUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("chrome-devtools://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredAuxiliaryUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        return IsDevToolsOrExtensionUrl(url)
            || url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatPageLabel(PageSession pageSession)
    {
        var label = pageSession.DisplayLabel;
        return string.IsNullOrWhiteSpace(label) ? "(无标题)" : label;
    }

    private PageSession[] GetPageSessionsSnapshot(TargetSession session)
    {
        lock (_resourceLock)
        {
            return session.Pages.ToArray();
        }
    }

    private PageSession[] GetOrderedPages(TargetSession session, PageSession? preferredPage)
    {
        var all = GetPageSessionsSnapshot(session);
        if (preferredPage is null || all.Length <= 1)
        {
            return all;
        }

        var ordered = new List<PageSession>(all.Length) { preferredPage };
        foreach (var p in all)
        {
            if (!ReferenceEquals(p, preferredPage))
            {
                ordered.Add(p);
            }
        }
        return ordered.ToArray();
    }

    private PageSession? GetPrimaryPageSession(TargetSession session)
    {
        lock (_resourceLock)
        {
            return session.Pages.Count > 0 ? session.Pages[0] : null;
        }
    }

    private bool IsBrowserAlive(TargetSession session)
    {
        IBrowser? browser;
        IBrowserContext? context;
        lock (_resourceLock)
        {
            browser = session.Browser;
            context = session.Context;
        }
        return browser is not null && browser.IsConnected && context is not null;
    }

    private void SignalTopologyChanged(TargetSession session)
    {
        lock (_resourceLock)
        {
            session.TopologyVersion++;
            try { session.TopologyCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private long GetTopologyVersion(TargetSession session)
    {
        lock (_resourceLock)
        {
            return session.TopologyVersion;
        }
    }

    private void SetTopologyCts(TargetSession session, CancellationTokenSource cts)
    {
        lock (_resourceLock)
        {
            session.TopologyCts = cts;
        }
    }

    private void ClearTopologyCts(TargetSession session, CancellationTokenSource cts)
    {
        lock (_resourceLock)
        {
            if (ReferenceEquals(session.TopologyCts, cts))
            {
                session.TopologyCts = null;
            }
        }
    }

    /// <summary>
    /// 释放指定目标会话的 CDP 连接与 Playwright 资源，并将连接状态置为未连接。幂等。
    /// </summary>
    private async Task DisconnectSessionAsync(TargetSession session, bool raiseStatistics = true)
    {
        SignalTopologyChanged(session);
        await CancelAllWaitersAsync(session);

        IPlaywright? playwrightToDispose;
        IBrowser? browserToClose;
        IBrowserContext? contextToDetach;
        EventHandler<IPage>? pageOpenedHandler;
        RawCdpClient? browserWatcherToDispose;
        Action<string, JsonElement?>? browserWatcherEventHandler;
        Action? browserWatcherCloseHandler;
        PageSession[] pagesToDetach;

        lock (_resourceLock)
        {
            playwrightToDispose = session.Playwright;
            browserToClose = session.Browser;
            contextToDetach = session.Context;
            pageOpenedHandler = session.PageOpenedHandler;
            browserWatcherToDispose = session.BrowserTargetWatcher;
            browserWatcherEventHandler = session.BrowserWatcherEventHandler;
            browserWatcherCloseHandler = session.BrowserWatcherCloseHandler;
            pagesToDetach = session.Pages.ToArray();

            session.Playwright = null;
            session.Browser = null;
            session.Context = null;
            session.PageOpenedHandler = null;
            session.BrowserTargetWatcher = null;
            session.BrowserWatcherEventHandler = null;
            session.BrowserWatcherCloseHandler = null;
            session.TopologyCts = null;
            session.Pages.Clear();
            session.IsConnected = false;
            session.CdpPort = 0;
            session.CdpEndpointHost = "127.0.0.1";
            session.IsProcessRunning = false;
            session.StatusHint = string.Empty;
        }

        if (browserWatcherToDispose is not null)
        {
            if (browserWatcherEventHandler is not null)
            {
                try { browserWatcherToDispose.EventReceived -= browserWatcherEventHandler; } catch { }
            }
            if (browserWatcherCloseHandler is not null)
            {
                try { browserWatcherToDispose.Closed -= browserWatcherCloseHandler; } catch { }
            }
            try { await browserWatcherToDispose.DisposeAsync(); } catch { }
        }

        if (contextToDetach is not null && pageOpenedHandler is not null)
        {
            try { contextToDetach.Page -= pageOpenedHandler; } catch { }
        }

        foreach (var ps in pagesToDetach)
        {
            if (ps.Page is not null && ps.CloseHandler is not null)
            {
                try { ps.Page.Close -= ps.CloseHandler; } catch { }
                ps.CloseHandler = null;
            }
            if (ps.RawCdp is not null && ps.RawCloseHandler is not null)
            {
                try { ps.RawCdp.Closed -= ps.RawCloseHandler; } catch { }
                ps.RawCloseHandler = null;
            }
            if (ps.PlaywrightCdp is not null)
            {
                try { await ps.PlaywrightCdp.DetachAsync(); } catch { }
            }
            if (ps.RawCdp is not null)
            {
                try { await ps.RawCdp.DisposeAsync(); } catch { }
            }
        }

        if (raiseStatistics)
        {
            RaiseStatisticsChanged();
        }

        if (browserToClose is not null)
        {
            try
            {
                await browserToClose.CloseAsync();
            }
            catch
            {
                // 关闭失败忽略，继续释放其余资源。
            }
        }

        if (playwrightToDispose is not null)
        {
            try
            {
                playwrightToDispose.Dispose();
            }
            catch
            {
                // 忽略。
            }
        }
    }

    /// <summary>
    /// 将 JS 函数体与目标短语数组拼装为可在页面直接求值的调用表达式：
    /// (function(targets){ ...body... })(["短语1", "短语2"])。
    /// </summary>
    private static string BuildCallExpression(string functionBodyJs, string[] targetPhrases)
    {
        return "(function(targets){" + functionBodyJs + "})(" +
               JsonSerializer.Serialize(targetPhrases) + ");";
    }

    /// <summary>
    /// 通过指定页面的原始 CDP Runtime.evaluate 执行 JS 表达式并读取字符串结果。
    /// </summary>
    private static async Task<string?> EvaluateStringViaCdpAsync(PageSession pageSession, string expression)
    {
        var result = await EvaluateViaCdpAsync(pageSession, expression);
        if (result is null)
        {
            return null;
        }

        return result.Value.TryGetProperty("result", out var resultElement)
            && resultElement.TryGetProperty("value", out var valueElement)
            && valueElement.ValueKind == JsonValueKind.String
                ? valueElement.GetString()
                : null;
    }

    /// <summary>
    /// 通过指定页面或内嵌 iframe 的原始 CDP 通道执行 Runtime.evaluate（returnByValue）。
    /// </summary>
    private static async Task<JsonElement?> EvaluateViaCdpAsync(
        PageSession pageSession,
        string expression,
        bool awaitPromise = false)
    {
        if (pageSession.IsClosed)
        {
            throw new CdpTargetClosedException("目标页面已关闭");
        }

        var args = new Dictionary<string, object>
        {
            ["expression"] = expression,
            ["returnByValue"] = true
        };
        if (awaitPromise)
        {
            args["awaitPromise"] = true;
        }

        JsonElement? response;
        if (awaitPromise)
        {
            response = await pageSession.SendCdpAsync("Runtime.evaluate", args);
        }
        else
        {
            // 非等待器的即时求值加 8 秒硬超时，避免单个冻结/隐藏页面卡死整个监控循环。
            if (pageSession.RawCdp is not null)
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    response = await pageSession.RawCdp.SendAsync("Runtime.evaluate", args, timeoutCts.Token);
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
                {
                    return null;
                }
            }
            else
            {
                var sendTask = pageSession.SendCdpAsync("Runtime.evaluate", args);
                var completed = await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(8)));
                if (completed != sendTask)
                {
                    ObserveFault(sendTask);
                    return null;
                }
                response = await sendTask;
            }
        }

        if (response is null)
        {
            return null;
        }

        if (response.Value.TryGetProperty("exceptionDetails", out _))
        {
            return null;
        }

        return response.Value;
    }

    /// <summary>
    /// 向指定视图发送 Enter 键兜底确认（顶层页面走 Playwright Keyboard，内嵌 iframe 优先走 CDP Input.dispatchKeyEvent 并带 DOM 事件回退）。
    /// </summary>
    private static async Task<bool> TrySendEnterKeyAsync(PageSession pageSession)
    {
        if (pageSession.IsClosed)
        {
            return false;
        }

        if (pageSession.Page is not null)
        {
            await pageSession.Page.Keyboard.PressAsync("Enter");
            return true;
        }

        if (pageSession.RawCdp is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await pageSession.RawCdp.SendAsync("Input.dispatchKeyEvent", new Dictionary<string, object>
                {
                    ["type"] = "rawKeyDown",
                    ["key"] = "Enter",
                    ["code"] = "Enter",
                    ["windowsVirtualKeyCode"] = 13,
                    ["nativeVirtualKeyCode"] = 13,
                    ["text"] = "\r",
                    ["unmodifiedText"] = "\r"
                }, cts.Token);
                await pageSession.RawCdp.SendAsync("Input.dispatchKeyEvent", new Dictionary<string, object>
                {
                    ["type"] = "keyUp",
                    ["key"] = "Enter",
                    ["code"] = "Enter",
                    ["windowsVirtualKeyCode"] = 13,
                    ["nativeVirtualKeyCode"] = 13
                }, cts.Token);
                return true;
            }
            catch
            {
                const string dispatchEnterJs =
                    "(function(){" +
                        "var t = document.activeElement || document.body;" +
                        "if (!t) return false;" +
                        "var init = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };" +
                        "t.dispatchEvent(new KeyboardEvent('keydown', init));" +
                        "t.dispatchEvent(new KeyboardEvent('keypress', init));" +
                        "t.dispatchEvent(new KeyboardEvent('keyup', init));" +
                        "return true;" +
                    "})();";
                var res = await EvaluateViaCdpAsync(pageSession, dispatchEnterJs);
                return res is not null
                    && res.Value.TryGetProperty("result", out var r)
                    && r.TryGetProperty("value", out var v)
                    && v.ValueKind == JsonValueKind.True;
            }
        }

        return false;
    }

    /// <summary>
    /// 增加指定目标的确认计数并返回全部目标的累计确认总数。
    /// </summary>
    /// <param name="session">发生确认的目标会话。</param>
    /// <returns>全部目标的累计确认总数。</returns>
    private int IncrementConfirmationCount(TargetSession session)
    {
        lock (_resourceLock)
        {
            session.ConfirmationCount++;
            var total = 0;
            foreach (var item in _sessions)
            {
                total += item.ConfirmationCount;
            }
            return total;
        }
    }

    /// <summary>
    /// 读取指定目标会话的确认计数（线程安全）。
    /// </summary>
    /// <param name="session">目标会话。</param>
    /// <returns>该目标本次运行的确认次数。</returns>
    private int GetSessionConfirmationCount(TargetSession session)
    {
        lock (_resourceLock)
        {
            return session.ConfirmationCount;
        }
    }

    /// <summary>
    /// 读取会话连接状态（线程安全）。
    /// </summary>
    /// <param name="session">目标会话。</param>
    /// <returns>true 表示该目标已通过 CDP 连接。</returns>
    private bool IsSessionConnected(TargetSession session)
    {
        lock (_resourceLock)
        {
            return session.IsConnected;
        }
    }

    /// <summary>
    /// 读取服务停止标志（线程安全）。监控循环据此在服务停止后及时退出。
    /// </summary>
    private bool IsStopped
    {
        get
        {
            lock (_resourceLock)
            {
                return _stopped;
            }
        }
    }

    /// <summary>
    /// 在当前视图中搜索并处理审批项。先检查敏感命令规则，若命中高危规则则打上安全拦截标记不点击；
    /// 若未命中高危规则，则点击该交互项。
    /// </summary>
    private sealed record ApprovalProcessResult(
        bool Found,
        bool Clicked,
        bool Submitted,
        bool IsBlocked,
        string BlockReason,
        string DiagInfo,
        string RequestContext,
        PageSession? Page = null,
        string MatchedText = "");

    /// <summary>
    /// 按优先级顺序检查全部有效页面并处理首个命中的待审批交互项。
    /// </summary>
    private async Task<ApprovalProcessResult> ProcessApprovalAcrossPagesAsync(
        TargetSession session,
        PageSession? preferredPage,
        string[] targetPhrases,
        IEnumerable<string>? blockedCommands)
    {
        ApprovalProcessResult? lastEmptyResult = null;
        foreach (var pageSession in GetOrderedPages(session, preferredPage))
        {
            try
            {
                var result = await ProcessApprovalInPageAsync(pageSession, targetPhrases, blockedCommands);
                if (result.Found)
                {
                    return result;
                }

                lastEmptyResult = result;
            }
            catch (Exception ex) when (IsTransientNavigationError(ex) || IsTargetClosedError(ex) || pageSession.IsClosed)
            {
                if (IsTargetClosedError(ex) || pageSession.IsClosed)
                {
                    await RemovePageSessionAsync(session, pageSession);
                }
            }
        }

        return lastEmptyResult ?? new ApprovalProcessResult(
            Found: false,
            Clicked: false,
            Submitted: false,
            IsBlocked: false,
            BlockReason: string.Empty,
            DiagInfo: "无可用监控页面",
            RequestContext: string.Empty);
    }

    /// <summary>
    /// 在指定页面视图中搜索并处理审批项。先检查敏感命令规则，若命中高危规则则打上安全拦截标记不点击；
    /// 若未命中高危规则，则点击该交互项并同步尝试触发提交按钮。
    /// </summary>
    private async Task<ApprovalProcessResult> ProcessApprovalInPageAsync(
        PageSession pageSession,
        string[] targetPhrases,
        IEnumerable<string>? blockedCommands)
    {
        var expr = BuildCallExpressionWithBlocked(FindAndProcessApprovalBodyJs, targetPhrases, blockedCommands);
        var jsonResult = await EvaluateStringViaCdpAsync(pageSession, expr);

        if (string.IsNullOrWhiteSpace(jsonResult))
        {
            return new ApprovalProcessResult(
                Found: false,
                Clicked: false,
                Submitted: false,
                IsBlocked: false,
                BlockReason: string.Empty,
                DiagInfo: "页面脚本未返回结果（页面可能正在导航/刷新）",
                RequestContext: string.Empty,
                Page: pageSession);
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonResult);
            var root = doc.RootElement;
            var found = root.GetProperty("found").GetBoolean();
            var clicked = root.GetProperty("clicked").GetBoolean();
            var submitted = root.TryGetProperty("submitted", out var sElem) && sElem.GetBoolean();
            var isBlocked = root.TryGetProperty("isBlocked", out var bElem) && bElem.GetBoolean();
            var blockReason = root.TryGetProperty("blockReason", out var rElem) ? (rElem.GetString() ?? "") : "";
            var matchedText = root.GetProperty("matchedText").GetString() ?? "";
            var tag = root.GetProperty("tag").GetString() ?? "";
            var className = root.GetProperty("className").GetString() ?? "";
            var id = root.GetProperty("id").GetString() ?? "";
            var domPath = root.GetProperty("domPath").GetString() ?? "";
            var isVisible = root.GetProperty("isVisible").GetBoolean();
            var rectW = root.GetProperty("rectWidth").GetInt32();
            var rectH = root.GetProperty("rectHeight").GetInt32();
            var clickableTag = root.GetProperty("clickableTag").GetString() ?? "";
            var clickableClass = root.GetProperty("clickableClass").GetString() ?? "";
            var outerHtml = root.GetProperty("outerHtmlSnippet").GetString() ?? "";
            var rawContext = root.TryGetProperty("contextText", out var ctxElem)
                ? ctxElem.GetString() ?? ""
                : "";
            var requestContext = CleanRequestContext(rawContext, matchedText, targetPhrases);

            var diag = $"【DOM定位分析 ({FormatPageLabel(pageSession)})】\n" +
                       $"  • 命中文字：\"{matchedText}\"\n" +
                       $"  • 请求正文：{(string.IsNullOrWhiteSpace(requestContext) ? "（未能提取）" : requestContext)}\n" +
                       $"  • 敏感拦截：{(isBlocked ? $"⚠️ 是 (规则: '{blockReason}')" : "否 (安全通过)")}\n" +
                       $"  • 所在元素：<{tag}> (class='{className}', id='{id}')\n" +
                       $"  • 可见状态：{(isVisible ? $"可见 (尺寸: {rectW}x{rectH})" : "不可见/隐藏")}\n" +
                       $"  • DOM路径：{domPath}\n" +
                       $"  • 触发容器：<{clickableTag} class='{clickableClass}'> (点击状态: {(clicked ? "成功" : (isBlocked ? "已安全拦截跳过" : "失败"))})\n" +
                       $"  • 容器HTML片段：{outerHtml}";

            return new ApprovalProcessResult(
                found,
                clicked,
                submitted,
                isBlocked,
                blockReason,
                diag,
                requestContext,
                pageSession,
                matchedText);
        }
        catch
        {
            var found = jsonResult.Contains("\"found\":true");
            var clicked = jsonResult.Contains("\"clicked\":true");
            var submitted = jsonResult.Contains("\"submitted\":true");
            var isBlocked = jsonResult.Contains("\"isBlocked\":true");
            return new ApprovalProcessResult(
                found,
                clicked,
                submitted,
                isBlocked,
                string.Empty,
                $"原始分析结果: {jsonResult}",
                string.Empty,
                pageSession);
        }
    }

    /// <summary>
    /// 自适应显式等待指定页面视图渲染并处理审批项（高频 50ms 轮询探测，上限 maxTimeout）。
    /// </summary>
    private async Task<ApprovalProcessResult> ProcessApprovalWithAdaptiveWaitAsync(
        PageSession pageSession,
        string[] targetPhrases,
        IEnumerable<string>? blockedCommands,
        TimeSpan maxTimeout,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var pollInterval = TimeSpan.FromMilliseconds(50);

        while (stopwatch.Elapsed < maxTimeout && !cancellationToken.IsCancellationRequested)
        {
            var result = await ProcessApprovalInPageAsync(pageSession, targetPhrases, blockedCommands);
            if (result.Found)
            {
                return result;
            }

            try
            {
                await Task.Delay(pollInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        return await ProcessApprovalInPageAsync(pageSession, targetPhrases, blockedCommands);
    }

    /// <summary>
    /// 检查指定页面侧边栏处于等待状态（带 attention-dot）且非冷却中的所有后台会话列表。
    /// </summary>
    private async Task<List<(string CascadeId, string Title)>> GetPendingBackgroundAttentionTasksAsync(PageSession pageSession)
    {
        var coolingCids = GetCoolingDownCascadeIds();
        var expr = BuildFindBackgroundAttentionExpression(coolingCids);
        var json = await EvaluateStringViaCdpAsync(pageSession, expr);
        var result = new List<(string CascadeId, string Title)>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("tasks", out var tasksElem) && tasksElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tasksElem.EnumerateArray())
                {
                    var cid = item.TryGetProperty("cascadeId", out var cElem) ? (cElem.GetString() ?? "") : "";
                    var title = item.TryGetProperty("title", out var tElem) ? (tElem.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(cid))
                    {
                        result.Add((cid, title));
                    }
                }
            }
            else if (root.TryGetProperty("found", out var fElem) && fElem.GetBoolean())
            {
                var cid = root.TryGetProperty("cascadeId", out var cElem) ? (cElem.GetString() ?? "") : "";
                var title = root.TryGetProperty("title", out var tElem) ? (tElem.GetString() ?? "") : "";
                if (!string.IsNullOrWhiteSpace(cid))
                {
                    result.Add((cid, title));
                }
            }
        }
        catch
        {
            // 忽略解析异常
        }
        return result;
    }

    /// <summary>
    /// 获取指定页面当前前台激活会话标识。
    /// </summary>
    private static async Task<(string CascadeId, string Title)> GetCurrentConversationAsync(PageSession pageSession)
    {
        var json = await EvaluateStringViaCdpAsync(pageSession, GetCurrentConversationJs);
        if (string.IsNullOrWhiteSpace(json))
        {
            return (string.Empty, string.Empty);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var cid = root.TryGetProperty("cascadeId", out var cElem) ? (cElem.GetString() ?? "") : "";
            var title = root.TryGetProperty("title", out var tElem) ? (tElem.GetString() ?? "") : "";
            return (cid, title);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// 在指定页面中切换到指定会话。支持居中滚动、模拟鼠标事件派发及轮询校验激活状态。
    /// </summary>
    private static async Task<bool> SwitchConversationAsync(
        PageSession pageSession,
        string cascadeId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cascadeId)) return false;

        var expr = BuildSwitchConversationExpression(cascadeId);
        var res = await EvaluateViaCdpAsync(pageSession, expr);
        if (res is null) return false;

        var checkExpr = "(function(cid){" +
            "var r = document.querySelector('[data-testid=\"conversation-row-sidebar\"][data-cascade-id=\"' + cid + '\"]');" +
            "return r ? (r.getAttribute('data-selected') === 'true') : false;" +
            "})(" + JsonSerializer.Serialize(cascadeId) + ");";

        for (var i = 0; i < 8; i++)
        {
            var checkRes = await EvaluateViaCdpAsync(pageSession, checkExpr);
            if (checkRes is not null && checkRes.Value.TryGetProperty("result", out var rElem) &&
                rElem.TryGetProperty("value", out var vElem) && vElem.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            try
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        await EvaluateViaCdpAsync(pageSession, expr);
        try
        {
            await Task.Delay(150, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }

        return true;
    }

    /// <summary>
    /// 尝试在指定页面视图中查找并点击 Submit / Continue 确认按钮。
    /// </summary>
    private static async Task<bool> TryClickSubmitButtonAsync(PageSession pageSession, string[] targetPhrases)
    {
        var expr = BuildSubmitApprovalExpression(targetPhrases);
        var res = await EvaluateViaCdpAsync(pageSession, expr);
        if (res is null) return false;
        return res.Value.TryGetProperty("result", out var r)
            && r.TryGetProperty("value", out var v)
            && v.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// 尝试聚焦指定页面中的当前审批卡片。
    /// </summary>
    private static async Task<bool> FocusApprovalCardIfPresentAsync(PageSession pageSession)
    {
        try
        {
            var res = await EvaluateViaCdpAsync(pageSession, FocusApprovalCardJs);
            if (res is null) return false;
            return res.Value.TryGetProperty("result", out var r)
                && r.TryGetProperty("value", out var v)
                && v.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只读探测任意已连接页面当前是否存在待审批交互项（不触发任何点击），
    /// 用于避让等待期间及时感知审批卡片是否已被用户手动处理消失。
    /// </summary>
    private async Task<bool> HasApprovalInAnyPageAsync(
        TargetSession session,
        PageSession? preferredPage,
        string[] targetPhrases)
    {
        var expr = BuildCallExpression(DetectTargetTextBodyJs, targetPhrases);
        foreach (var pageSession in GetOrderedPages(session, preferredPage))
        {
            try
            {
                var res = await EvaluateViaCdpAsync(pageSession, expr);
                if (res is not null &&
                    res.Value.TryGetProperty("result", out var r) &&
                    r.TryGetProperty("value", out var v) &&
                    v.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
            }
            catch
            {
                // 单页瞬时异常跳过，检查其余页。
            }
        }
        return false;
    }

    /// <summary>
    /// 全局用户输入避让守卫：无论用户在 Antigravity 还是其他任何软件打字/组词/操作，
    /// 一律等待全局键鼠连续空闲达配置阈值且未在输入法组词中后再执行批准或切换会话，绝不抢占焦点。
    /// </summary>
    private async Task<bool> WaitForUserIdleBeforeActionAsync(
        TargetSession session,
        PageSession? pageSession,
        AutomationConfig config,
        string actionDescription,
        CancellationToken cancellationToken,
        Func<Task<bool>>? isActionStillNeeded = null)
    {
        if (!config.SuspendSwitchWhileTyping)
        {
            return true;
        }

        var thresholdMs = GetIdleThresholdMs(config);
        return await UserIdleGuard.WaitForUserIdleAsync(
            thresholdMs,
            _loggingService,
            $"[{session.Profile.Name}] {actionDescription}",
            cancellationToken,
            pageBusyReason: () => GetPageBusyReasonAsync(pageSession ?? GetPrimaryPageSession(session), thresholdMs),
            isActionStillNeeded: isActionStillNeeded,
            onStatusChanged: status => RaiseStatusChanged($"[{session.Profile.Name}] {status}"));
    }

    // 页面组词状态新鲜度上限：超过此时长无更新的残留状态视为过期，不阻塞守卫。
    private const long PageComposeFreshnessMs = 10_000;

    /// <summary>
    /// 页面级输入活动检测。
    /// </summary>
    private static async Task<string?> GetPageBusyReasonAsync(PageSession? pageSession, uint idleThresholdMs)
    {
        if (pageSession is null) return null;

        string? json;
        try
        {
            json = await EvaluateStringViaCdpAsync(pageSession, QueryPageInputStateJs);
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("composing", out var cElem) && cElem.ValueKind == JsonValueKind.True)
            {
                if (root.TryGetProperty("composeAgeMs", out var caElem) && caElem.ValueKind == JsonValueKind.Number)
                {
                    var composeAgeMs = caElem.GetInt64();
                    if (composeAgeMs >= 0 && composeAgeMs < PageComposeFreshnessMs)
                    {
                        return $"页面输入法组词中（{composeAgeMs}ms 前有组词更新）";
                    }
                }
            }
            if (root.TryGetProperty("ageMs", out var aElem) && aElem.ValueKind == JsonValueKind.Number)
            {
                var ageMs = aElem.GetInt64();
                if (ageMs >= 0 && ageMs < idleThresholdMs)
                {
                    return $"页面内 {ageMs}ms 前有输入活动";
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Enter 兜底防误发检查。
    /// </summary>
    private static async Task<bool> IsUserEditingInPageAsync(PageSession? pageSession, uint idleThresholdMs)
    {
        if (pageSession is null) return false;

        string? json;
        try
        {
            json = await EvaluateStringViaCdpAsync(pageSession, QueryPageInputStateJs);
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("composing", out var cElem) && cElem.ValueKind == JsonValueKind.True)
            {
                if (root.TryGetProperty("composeAgeMs", out var caElem) && caElem.ValueKind == JsonValueKind.Number)
                {
                    var composeAgeMs = caElem.GetInt64();
                    if (composeAgeMs >= 0 && composeAgeMs < PageComposeFreshnessMs)
                    {
                        return true;
                    }
                }
            }

            if (root.TryGetProperty("editable", out var eElem) && eElem.ValueKind == JsonValueKind.True)
            {
                if (root.TryGetProperty("hasContent", out var hElem) && hElem.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
                if (root.TryGetProperty("ageMs", out var aElem) && aElem.ValueKind == JsonValueKind.Number)
                {
                    var ageMs = aElem.GetInt64();
                    if (ageMs >= 0 && ageMs < idleThresholdMs)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 由配置换算用户输入空闲阈值（毫秒），限制在 [500ms, 300s] 区间内。
    /// </summary>
    private static uint GetIdleThresholdMs(AutomationConfig config)
    {
        return (uint)Math.Clamp(config.UserInputIdleSeconds * 1000.0, 500.0, 300_000.0);
    }

    /// <summary>
    /// 若检测到指定页面上有意外打开的弹出菜单（例如 Radix/Base UI 下拉菜单），将其安全关闭。
    /// </summary>
    private static async Task DismissOpenMenusAsync(PageSession pageSession)
    {
        try
        {
            await EvaluateViaCdpAsync(pageSession, DismissOpenMenusJs);
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>
    /// 清理指定页面遗留的 data-ag-cooldown 属性，避免旧版本遗留导致任务被忽略。
    /// </summary>
    private static async Task CleanupLegacyDomAttributesAsync(PageSession pageSession)
    {
        try
        {
            await EvaluateViaCdpAsync(pageSession, CleanupLegacyDomJs);
        }
        catch
        {
            // best-effort
        }
    }

    // 已知的审批按钮文案（小写，长词优先）。清洗请求正文时按行剔除这些纯按钮行，
    // 避免 "Yes, allow this time / yes,allow this time / Always allow / Submit / Skip / No" 等操作按钮混入审计内容。
    private static readonly string[] KnownButtonPhrases =
    {
        "yes, allow this time",
        "yes,allow this time",
        "allow for this session",
        "always allow",
        "allow always",
        "submit",
        "skip",
        "allow",
        "deny",
        "cancel",
        "yes",
        "no",
    };

    /// <summary>
    /// 清洗 JS 侧提取的审批卡片原始文本：按行剔除空行与纯按钮文案行
    /// （含命中文本与配置的全部目标短语），剩余行以 " | " 连接为单行预览并截断。
    /// </summary>
    private static string CleanRequestContext(string rawContext, string matchedText, string[] targetPhrases)
    {
        if (string.IsNullOrWhiteSpace(rawContext))
        {
            return string.Empty;
        }

        var kept = new List<string>();
        foreach (var rawLine in rawContext.Split('\n'))
        {
            var line = System.Text.RegularExpressions.Regex.Replace(rawLine, @"\s+", " ").Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var lowerLine = line.ToLowerInvariant();
            var residue = lowerLine;
            foreach (var phrase in KnownButtonPhrases)
            {
                residue = residue.Replace(phrase, " ");
            }
            if (!string.IsNullOrWhiteSpace(matchedText))
            {
                residue = residue.Replace(matchedText.ToLowerInvariant(), " ");
            }
            foreach (var targetPhrase in targetPhrases)
            {
                if (!string.IsNullOrWhiteSpace(targetPhrase))
                {
                    residue = residue.Replace(targetPhrase.ToLowerInvariant(), " ");
                }
            }
            var trimmedResidue = System.Text.RegularExpressions.Regex.Replace(
                residue,
                @"[\s\u21b5\u21a9\u23ce]+",
                string.Empty);
            if (trimmedResidue.Length == 0 ||
                (residue != lowerLine && System.Text.RegularExpressions.Regex.IsMatch(trimmedResidue, @"^\d+[\.\)]?$")))
            {
                continue;
            }

            kept.Add(line);
        }

        var joined = string.Join(" | ", kept).Trim();
        const int maxLength = 300;
        return joined.Length > maxLength ? joined.Substring(0, maxLength) : joined;
    }

    /// <summary>
    /// 单个浏览器视图（顶层页面或跨源 OOPIF iframe / webview）的监控上下文，
    /// 统一封装 Playwright CDP 会话与原生 RawCdpClient 会话。
    /// </summary>
    private sealed class PageSession
    {
        public IPage? Page { get; init; }
        public ICDPSession? PlaywrightCdp { get; init; }
        public RawCdpClient? RawCdp { get; init; }
        public string? TargetId { get; init; }
        public string TargetType { get; init; } = "page";
        public string Title { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public EventHandler<IPage>? CloseHandler { get; set; }
        public Action? RawCloseHandler { get; set; }

        public bool IsEmbeddedFrame => Page is null;

        public bool IsClosed => Page is not null
            ? Page.IsClosed
            : (RawCdp is null || RawCdp.IsClosed);

        public string DisplayLabel
        {
            get
            {
                var baseLabel = !string.IsNullOrWhiteSpace(Title)
                    ? Title
                    : ShortenUrlForDisplay(Url);
                if (string.IsNullOrWhiteSpace(baseLabel))
                {
                    baseLabel = "(无标题)";
                }
                return IsEmbeddedFrame ? $"[{TargetType}] {baseLabel}" : baseLabel;
            }
        }

        public Task<JsonElement?> SendCdpAsync(string method, Dictionary<string, object> args)
        {
            if (PlaywrightCdp is not null)
            {
                return PlaywrightCdp.SendAsync(method, args);
            }

            if (RawCdp is not null)
            {
                return RawCdp.SendAsync(method, args);
            }

            throw new CdpTargetClosedException("CDP 会话已关闭");
        }
    }

    /// <summary>
    /// 单个监控目标的会话状态。承载该目标的档案、Playwright 资源引用、
    /// 多页面与内嵌 iframe 上下文列表、连接状态、CDP 端口与确认计数。
    /// 所有字段的读写均在 ElectronAutomationService._resourceLock 内进行。
    /// </summary>
    private sealed class TargetSession
    {
        /// <summary>监控目标档案（名称、用户数据目录名等）。</summary>
        public required AppTargetProfile Profile { get; init; }

        /// <summary>Playwright 实例，断开/停止时释放。</summary>
        public IPlaywright? Playwright;

        /// <summary>通过 CDP 连接得到的浏览器实例，断开/停止时关闭。</summary>
        public IBrowser? Browser;

        /// <summary>CDP 浏览器默认上下文。</summary>
        public IBrowserContext? Context;

        /// <summary>浏览器级 CDP Target 监听器（感知跨源 iframe / webview 动态变化）。</summary>
        public RawCdpClient? BrowserTargetWatcher;

        /// <summary>浏览器级 Target 事件处理器引用，断线时解绑。</summary>
        public Action<string, JsonElement?>? BrowserWatcherEventHandler;

        /// <summary>浏览器级 Target 监听器断线事件处理器引用。</summary>
        public Action? BrowserWatcherCloseHandler;

        /// <summary>当前附加监控的全部有效视图会话列表（顶层页面 + 内嵌跨源 iframe / webview）。</summary>
        public readonly List<PageSession> Pages = new();

        /// <summary>上下文页面新增通知事件处理器。</summary>
        public EventHandler<IPage>? PageOpenedHandler;

        /// <summary>当前等待轮的页面拓扑变化取消令牌。</summary>
        public CancellationTokenSource? TopologyCts;

        /// <summary>拓扑变化单调递增版本号（防止同步窗口期内事件竞态丢失）。</summary>
        public long TopologyVersion;

        /// <summary>当前连接的 CDP 调试端口号；未连接时为 0。</summary>
        public int CdpPort;

        /// <summary>当前连接的 CDP 回环主机（"127.0.0.1" 或 "[::1]"）。</summary>
        public string CdpEndpointHost = "127.0.0.1";

        /// <summary>是否已通过 CDP 连接到目标应用。</summary>
        public bool IsConnected;

        /// <summary>目标可执行文件进程是否已在运行（用于区分"未启动"与"已运行未开调试端口"）。</summary>
        public bool IsProcessRunning;

        /// <summary>当前连接/等待诊断说明（用于界面悬停提示）。</summary>
        public string StatusHint = string.Empty;

        /// <summary>本次运行该目标已确认目标交互项的次数。</summary>
        public int ConfirmationCount;
    }
}
