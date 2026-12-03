// 文件用途：统一用户输入空闲守卫 UserIdleGuard。
// 职责：
//   1. 全局键鼠空闲检测（Win32 GetLastInputInfo）：返回自上次物理键盘/鼠标输入以来的毫秒数；
//      API 失败时保守返回 0（视为"用户刚刚操作过"），绝不返回 uint.MaxValue 造成静默永久放行。
//   2. 合成输入污染补偿：工具自身 SendInput / mouse_event 产生的合成输入会被 GetLastInputInfo
//      计入"用户活动"，导致空闲计时被误重置。注入前调用 MarkSyntheticInput() 打标，
//      GetEffectiveIdleMilliseconds() 自动补偿被重置的空闲时长。
//   3. 输入法组合（IME 组词）检测：前台窗口 ImmGetOpenStatus 打开时视为正在输入，
//      即使物理空闲时长已达阈值也继续避让（防止在用户选词上屏的瞬间打断）。
//   4. 可取消的挂起等待：WaitForUserIdleAsync 在用户持续输入时无限期静默避让，
//      直到连续空闲达到阈值，且支持 CancellationToken 随时取消（不吞"停止监控"指令）。
// 设计说明：
//   * 与页面级输入检测（ElectronAutomationService 注入的 window.__agInputTracker）互为补充：
//     本守卫覆盖系统全局物理输入，页面级检测覆盖 DOM 焦点编辑态 / 输入法组合态 / CDP 合成输入，
//     两者取并集——任一维度判定"用户正在输入"即挂起避让。

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.Ime;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace AntigravityAutomation.Services;

/// <summary>
/// 统一用户输入空闲守卫。提供物理键鼠空闲时长、IME 组合检测、合成输入污染补偿，
/// 以及可取消的"等待用户空闲"挂起协议，供终端注入与 Electron 自动切换链路共用。
/// </summary>
public static class UserIdleGuard
{
    // GetLastInputInfo 失败告警的节流时间戳（避免刷屏，每 60 秒最多告警一次）。
    private static long _lastFailureWarnTicks;

    // 合成输入打标状态（由 _syntheticLock 保证两字段原子配对读写）：
    // _syntheticInputTicks = 最近一次工具自身注入输入的时刻（Environment.TickCount64，毫秒）；
    // _idleBeforeSynthetic = 注入前一刻的有效空闲时长（用于污染补偿回推）。
    private static long _syntheticInputTicks;
    private static uint _idleBeforeSynthetic;
    private static readonly object _syntheticLock = new();

    /// <summary>
    /// 获取用户自上次物理键盘/鼠标输入以来所经过的原始毫秒数。
    /// API 失败时保守返回 0（视为用户刚刚操作），并节流记录告警日志。
    /// </summary>
    public static uint GetRawLastInputElapsedMilliseconds(ILoggingService? logger = null)
    {
        return TryGetRawLastInputElapsedMilliseconds(out var elapsed, logger) ? elapsed : 0;
    }

    private static bool TryGetRawLastInputElapsedMilliseconds(out uint elapsed, ILoggingService? logger)
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (PInvoke.GetLastInputInfo(ref lii))
        {
            elapsed = (uint)Environment.TickCount - lii.dwTime;
            return true;
        }

        // 失败：elapsed=0 并返回 false。调用方必须保守处理（不放行、不补偿），
        // 绝不把"检测失败"误解释为"用户已无限空闲"而放行。
        elapsed = 0;
        var nowTicks = Environment.TickCount64;
        if (nowTicks - Interlocked.Read(ref _lastFailureWarnTicks) > 60_000)
        {
            Interlocked.Exchange(ref _lastFailureWarnTicks, nowTicks);
            logger?.LogWarning("[空闲守卫] GetLastInputInfo 调用失败，保守按\"用户刚操作\"处理（空闲=0ms）", "空闲守卫");
        }
        return false;
    }

    /// <summary>
    /// 标记工具自身即将注入合成输入（SendInput / mouse_event）。
    /// 必须在注入"之前"调用，以便空闲计算时补偿被合成输入重置的计时（消除自我污染）。
    /// 连续注入时自动链式继承补偿基准，不会丢失注入前的真实空闲时长。
    /// </summary>
    public static void MarkSyntheticInput()
    {
        var baseline = GetEffectiveIdleMilliseconds();
        lock (_syntheticLock)
        {
            _idleBeforeSynthetic = baseline;
            _syntheticInputTicks = Environment.TickCount64;
        }
    }

    /// <summary>
    /// 获取补偿合成输入污染后的有效空闲毫秒数。
    /// 通过对比"最后一次输入事件时刻"与"最近一次合成注入时刻"判定计时是否被自我注入重置：
    /// 若两者在容差内吻合（即最后一次输入就是我们自己的注入），则回推为"注入前空闲 + 注入后经过时间"；
    /// 若期间存在真实用户输入（时刻晚于注入），则尊重真实的空闲计时。
    /// API 失败时保守返回 0 且绝不执行补偿放大。
    /// </summary>
    public static uint GetEffectiveIdleMilliseconds(ILoggingService? logger = null)
    {
        if (!TryGetRawLastInputElapsedMilliseconds(out var raw, logger))
        {
            return 0; // 检测失败保守处理，且跳过补偿，防止补偿分支把 0 放大成"长期空闲"
        }

        uint idleBefore;
        long synthTicks;
        lock (_syntheticLock)
        {
            idleBefore = _idleBeforeSynthetic;
            synthTicks = _syntheticInputTicks;
        }

        if (synthTicks == 0)
        {
            return raw;
        }

        var sinceSyntheticMs = (uint)Math.Clamp(Environment.TickCount64 - synthTicks, 0, uint.MaxValue);

        // |raw - sinceSynthetic| <= 容差 ⇒ "最后一次输入事件"即我们自己的合成注入（mark 在 SendInput 之前，存在毫秒级偏差）。
        const uint SyntheticToleranceMs = 500;
        var diff = raw > sinceSyntheticMs ? raw - sinceSyntheticMs : sinceSyntheticMs - raw;
        if (diff <= SyntheticToleranceMs)
        {
            var compensated = (ulong)idleBefore + sinceSyntheticMs;
            return compensated >= uint.MaxValue ? uint.MaxValue - 1 : (uint)compensated;
        }

        // 期间存在真实用户输入（输入事件时刻与注入时刻相差超过容差），尊重真实的空闲计时。
        return raw;
    }

    /// <summary>
    /// 检测前台窗口的输入法（IME）是否处于打开/组词状态（用户正在选词输入）。
    /// </summary>
    public static bool IsImeCompositionActive()
    {
        try
        {
            var fg = PInvoke.GetForegroundWindow();
            if (fg.IsNull || !PInvoke.IsWindow(fg))
            {
                return false;
            }

            var hImc = PInvoke.ImmGetContext(fg);
            if (hImc.IsNull)
            {
                return false;
            }

            try
            {
                return PInvoke.ImmGetOpenStatus(hImc);
            }
            finally
            {
                PInvoke.ImmReleaseContext(fg, hImc);
            }
        }
        catch
        {
            // 非标准窗口的 IMM 检查异常一律按"未在组词"处理（不影响物理空闲判断）。
            return false;
        }
    }

    /// <summary>
    /// 判定用户是否处于"正在输入"状态：物理键鼠空闲不足阈值，或输入法正在组词。
    /// </summary>
    /// <param name="idleThresholdMs">空闲阈值（毫秒），空闲时长达到该值视为输入停歇。</param>
    /// <param name="logger">日志服务（可空）。</param>
    /// <param name="effectiveIdleMs">输出：当前有效空闲毫秒数（已做合成污染补偿）。</param>
    /// <param name="imeComposing">输出：输入法是否正在组词。</param>
    public static bool IsUserTyping(uint idleThresholdMs, ILoggingService? logger, out uint effectiveIdleMs, out bool imeComposing)
    {
        effectiveIdleMs = GetEffectiveIdleMilliseconds(logger);
        imeComposing = IsImeCompositionActive();
        return effectiveIdleMs < idleThresholdMs || imeComposing;
    }

    /// <summary>
    /// 等待用户键鼠空闲达到指定阈值（可取消的无限期避让协议）。
    /// 用户持续输入时静默挂起并周期性记心跳日志；达到空闲条件立即返回 true。
    /// </summary>
    /// <param name="idleThresholdMs">空闲阈值（毫秒）。</param>
    /// <param name="logger">日志服务（可空）。</param>
    /// <param name="actionDescription">被推迟动作的描述（用于日志，如"切换至后台任务 X"）。</param>
    /// <param name="cancellationToken">取消令牌（"停止监控"时立即中止等待）。</param>
    /// <param name="pageBusyReason">页面级输入活动探测（可空）：返回非 null 的忙因描述表示页面内仍在输入（DOM 编辑/组词/CDP 合成输入），与全局空闲取并集；返回 null 表示页面空闲。</param>
    /// <param name="isActionStillNeeded">可选周期性检查：返回 false 表示待执行动作已不再需要（例如审批卡片已被用户手动点掉），立即结束避让不再空等。</param>
    /// <param name="onStatusChanged">可选状态回调：进入避让时向界面状态栏推送人类可读提示（如"避让中（等待空闲 5s）"）。</param>
    /// <returns>true 表示已达到空闲条件或动作已无需继续等待；false 表示等待被取消。</returns>
    public static async Task<bool> WaitForUserIdleAsync(
        uint idleThresholdMs,
        ILoggingService? logger,
        string actionDescription,
        CancellationToken cancellationToken,
        Func<Task<string?>>? pageBusyReason = null,
        Func<Task<bool>>? isActionStillNeeded = null,
        Action<string>? onStatusChanged = null)
    {
        const string step = "空闲守卫";

        // 矛盾自救上限：页面层持续报忙但全局物理空闲早已达标，矛盾持续超过此时长则按全局空闲放行。
        // 依据：页面内任何真实可信输入都必然伴随 OS 级输入事件（会重置 GetLastInputInfo），
        // 两层长期矛盾只可能是页面探测器状态残留（如 compositionend 丢失）或失效。
        const long PageContradictionFailOpenMs = 60_000;

        var round = 0;
        var announced = false;
        long pageContradictionSinceMs = -1;

        while (!cancellationToken.IsCancellationRequested)
        {
            var busy = IsUserTyping(idleThresholdMs, logger, out var idleMs, out var imeComposing);
            string? pageBusyReasonText = null;

            // 页面级检测（DOM 编辑态 / 输入法组合态 / 页面内合成输入）与全局空闲取并集
            if (!busy && pageBusyReason is not null)
            {
                try
                {
                    pageBusyReasonText = await pageBusyReason();
                    if (pageBusyReasonText is not null)
                    {
                        busy = true;
                    }
                }
                catch
                {
                    // 页面级探测失败（导航/断线）时不阻塞：交由全局物理空闲判断兜底。
                }
            }

            // 矛盾自救：页面层报忙与全局空闲长期矛盾时 fail-open，防止审批被残留状态永久饿死
            if (busy && pageBusyReasonText is not null)
            {
                if (pageContradictionSinceMs < 0)
                {
                    pageContradictionSinceMs = Environment.TickCount64;
                }
                else if (Environment.TickCount64 - pageContradictionSinceMs > PageContradictionFailOpenMs)
                {
                    logger?.LogWarning(
                        $"[空闲守卫] 页面层持续报忙（{pageBusyReasonText}）但全局物理空闲 {idleMs}ms 已远超阈值 {idleThresholdMs}ms，" +
                        $"矛盾持续超 {PageContradictionFailOpenMs / 1000} 秒，判定页面探测状态残留，按全局空闲放行 '{actionDescription}'",
                        step);
                    return true;
                }
            }
            else
            {
                pageContradictionSinceMs = -1;
            }

            if (!busy)
            {
                if (announced)
                {
                    logger?.LogInfo(
                        $"✓ [空闲守卫通过] 用户连续空闲 {idleMs}ms (≥ {idleThresholdMs}ms) 且非输入法组词，'{actionDescription}' 时机成熟",
                        step);
                }
                return true;
            }

            // 避让期间每约 1 秒复核一次目标动作是否仍然存在（例如用户已手动点掉审批卡片），
            // 若已消失则立即退出避让，避免继续无意义空等刷屏。
            if (announced && isActionStillNeeded is not null && round > 0 && round % 5 == 0)
            {
                try
                {
                    if (!await isActionStillNeeded())
                    {
                        logger?.LogInfo(
                            $"[空闲守卫] 检测到 '{actionDescription}' 对应目标已消失（可能已人工处理），立即结束避让",
                            step);
                        return true;
                    }
                }
                catch
                {
                    // 复核失败不影响正常避让流程。
                }
            }

            if (!announced)
            {
                announced = true;
                var secText = (idleThresholdMs / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
                onStatusChanged?.Invoke($"避让中（等待空闲 {secText}s）");
                logger?.LogInfo(
                    pageBusyReasonText is not null
                        ? $"[空闲守卫挂起] 检测到{pageBusyReasonText}（全局空闲 {idleMs}ms 已达标），'{actionDescription}' 静默避让中，绝不打断用户输入..."
                        : $"[空闲守卫挂起] 检测到用户正在输入（空闲 {idleMs}ms < {idleThresholdMs}ms" +
                          $"{(imeComposing ? "，输入法组词中" : "")}），'{actionDescription}' 静默避让中，绝不打断用户输入...",
                    step);
            }
            else if (round % 25 == 0)
            {
                // 约每 5 秒记一次心跳，避免刷屏
                logger?.LogInfo(
                    pageBusyReasonText is not null
                        ? $"[空闲守卫] 仍在避让中（全局空闲 {idleMs}ms 已达标，但{pageBusyReasonText}），等待用户输入停歇..."
                        : $"[空闲守卫] 仍在避让中（空闲 {idleMs}ms < {idleThresholdMs}ms{(imeComposing ? "，输入法组词中" : "")}），等待用户输入停歇...",
                    step);
            }

            round++;
            try
            {
                await Task.Delay(200, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }
}
