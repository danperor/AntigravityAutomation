using System;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using AntigravityAutomation.Models;
using Quartz;
using Quartz.Impl;

namespace AntigravityAutomation.Services;

/// <summary>
/// Claude / Kimi CLI 终端定时任务调度服务实现。
/// 基于 Quartz.NET 企业级调度器 + 绝对时钟双保险机制：
/// 支持首条指令（倒计时模式或定点时刻模式）触发后，按每条后续指令各自独立的等待间隔（如 300 秒、5 小时等）
/// 链式续接调度任意多条指令，支持失火补偿 (MisfireFireNow)，杜绝长时间等待漏触发或计时漂移。
/// </summary>
public sealed class ClaudeSchedulerService : IClaudeSchedulerService, IDisposable
{
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<DateTimeOffset>> s_pendingStageTriggers = new();

    private readonly ITerminalInjectionService _injectionService;
    private readonly ILoggingService _loggingService;

    private CancellationTokenSource? _cts;
    private Task? _schedulerTask;
    private readonly object _lock = new();

    public bool IsRunning { get; private set; }
    public ClaudeScheduleConfig? ActiveConfig { get; private set; }
    public TimeSpan RemainingTime { get; private set; }
    public DateTime TargetTime { get; private set; }
    public int CurrentStageIndex { get; private set; } = 1;
    public int TotalStagesCount { get; private set; } = 1;

    internal static bool TryCompleteStageTrigger(string executionId, DateTimeOffset fireTimeUtc)
    {
        if (s_pendingStageTriggers.TryRemove(executionId, out var tcs))
        {
            return tcs.TrySetResult(fireTimeUtc);
        }
        return false;
    }

    public event EventHandler<TimeSpan>? CountdownTick;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<(bool Success, string Message)>? ExecutionCompleted;

    public ClaudeSchedulerService(
        ITerminalInjectionService injectionService,
        ILoggingService loggingService)
    {
        ArgumentNullException.ThrowIfNull(injectionService);
        _injectionService = injectionService;
        ArgumentNullException.ThrowIfNull(loggingService);
        _loggingService = loggingService;
    }

    public void StartSchedule(ClaudeScheduleConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        CancelSchedule(); // 先取消已有任务

        var stages = config.GetEffectiveStages();
        lock (_lock)
        {
            ActiveConfig = config;
            CurrentStageIndex = 1;
            TotalStagesCount = Math.Max(1, stages.Count);
            TargetTime = config.CalculateTargetTime();

            // 若定点时间已过，自动顺延到未来最近的同一时间（防止程序跨多日运行后日期停留在过去导致立即误触发）
            while (config.TimingMode == ScheduleTimingMode.SpecificTime && TargetTime <= DateTime.Now)
            {
                TargetTime = TargetTime.AddDays(1);
            }

            RemainingTime = TargetTime - DateTime.Now;
            if (RemainingTime < TimeSpan.Zero)
            {
                RemainingTime = TimeSpan.Zero;
            }

            IsRunning = true;
            var cts = new CancellationTokenSource();
            _cts = cts;

            var token = cts.Token;
            _schedulerTask = Task.Run(() => RunSchedulerLoopAsync(cts, token), token);
        }

        var toolName = config.TargetCliDisplayName;
        var step = $"{toolName}定时调度";
        var modeDesc = config.TimingMode == ScheduleTimingMode.Countdown ? "倒计时模式" : "定点模式";
        var stageCount = stages.Count;
        var cmdDesc = stageCount > 1
            ? $"，共配置 {stageCount} 个链式指令阶段 (基于 Quartz.NET 精准续接调度)"
            : string.Empty;
        var msg = $"已启动 {toolName} 终端定时任务 [{modeDesc}]，第 1 阶段预计于 {TargetTime:yyyy-MM-dd HH:mm:ss} 触发执行{cmdDesc} (目标PID: {config.TargetProcessId})";

        _loggingService.LogInfo(msg, step);
        StatusChanged?.Invoke(this, stageCount > 1
            ? $"[阶段 1/{stageCount}] 定时中: {TargetTime:HH:mm:ss} 触发"
            : $"定时中: 目标时间 {TargetTime:HH:mm:ss}");
    }

    public void CancelSchedule()
    {
        lock (_lock)
        {
            if (!IsRunning)
            {
                return;
            }

            // 仅触发 Cancel 并解绑当前引用，由 RunSchedulerLoopAsync 的 finally 块安全释放 ownerCts，杜绝并发 ObjectDisposedException
            _cts?.Cancel();
            _cts = null;

            IsRunning = false;
            RemainingTime = TimeSpan.Zero;
        }

        var toolName = ActiveConfig?.TargetCliDisplayName ?? "AI";
        _loggingService.LogInfo($"已手动取消 {toolName} 终端定时任务", $"{toolName}定时调度");
        StatusChanged?.Invoke(this, "已取消");
    }

    private async Task RunSchedulerLoopAsync(CancellationTokenSource ownerCts, CancellationToken token)
    {
        var toolName = ActiveConfig?.TargetCliDisplayName ?? "AI";
        var step = $"{toolName}定时调度";
        IScheduler? quartzScheduler = null;

        try
        {
            var cfg = ActiveConfig;
            if (cfg == null)
            {
                ExecutionCompleted?.Invoke(this, (false, "找不到任务配置"));
                return;
            }

            var stages = cfg.GetEffectiveStages();
            var totalCount = stages.Count;
            TotalStagesCount = totalCount;

            // 初始化独立内存级 Quartz.NET 调度器实例
            var props = new NameValueCollection
            {
                ["quartz.scheduler.instanceName"] = $"CliTerminalScheduler_{Guid.NewGuid():N}",
                ["quartz.threadPool.threadCount"] = "2"
            };
            var schedulerFactory = new StdSchedulerFactory(props);
            quartzScheduler = await schedulerFactory.GetScheduler(token);
            await quartzScheduler.Start(token);

            bool allSuccess = true;
            int injectedCount = 0;

            for (int i = 0; i < totalCount; i++)
            {
                token.ThrowIfCancellationRequested();

                var stage = stages[i];
                CurrentStageIndex = i + 1;

                if (i > 0)
                {
                    // 第 2..N 阶段：按照该条指令各自独立配置的间隔时长（如 300 秒、5 小时等）重新设定下一阶段目标时刻
                    var stageDelay = stage.GetEffectiveDelay();
                    TargetTime = DateTime.Now.Add(stageDelay);
                    RemainingTime = stageDelay;

                    var delayDesc = stage.FormatDelaySummary();
                    _loggingService.LogInfo(
                        $"✓ 第 {i}/{totalCount} 阶段指令已执行完毕！已通过 Quartz.NET 启动第 {i + 1}/{totalCount} 阶段倒计时：间隔 {delayDesc}，预计于 {TargetTime:yyyy-MM-dd HH:mm:ss} 触发注入 \"{stage.CommandText}\"...",
                        step);
                    StatusChanged?.Invoke(
                        this,
                        $"[阶段 {i + 1}/{totalCount}] 等待 {delayDesc} (预计 {TargetTime:HH:mm:ss} 触发)");
                }

                // 在 Quartz.NET 中注册当前阶段的精确触发 Job 与 Trigger (启用 MisfireFireNow 防止休眠/唤醒漏触发)
                var stageExecId = Guid.NewGuid().ToString("N");
                var triggerTcs = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
                s_pendingStageTriggers[stageExecId] = triggerTcs;

                try
                {
                    var job = JobBuilder.Create<QuartzCommandStageJob>()
                        .WithIdentity($"StageJob_{i + 1}_{stageExecId}", "CliTerminalPipeline")
                        .UsingJobData(QuartzCommandStageJob.StageExecutionIdKey, stageExecId)
                        .Build();

                    var triggerTimeOffset = new DateTimeOffset(TargetTime);
                    if (triggerTimeOffset <= DateTimeOffset.Now)
                    {
                        triggerTimeOffset = DateTimeOffset.Now.AddMilliseconds(50);
                    }

                    var trigger = TriggerBuilder.Create()
                        .WithIdentity($"StageTrigger_{i + 1}_{stageExecId}", "CliTerminalPipeline")
                        .StartAt(triggerTimeOffset)
                        .WithSimpleSchedule(x => x.WithMisfireHandlingInstructionFireNow())
                        .Build();

                    await quartzScheduler.ScheduleJob(job, trigger, token);

                    using var cancelReg = token.Register(() => triggerTcs.TrySetCanceled(token));

                    // 等待 Quartz 触发器精准唤醒，同时每秒刷新 UI 倒计时并以系统绝对时钟兜底
                    while (!token.IsCancellationRequested && !triggerTcs.Task.IsCompleted)
                    {
                        var remaining = TargetTime - DateTime.Now;
                        if (remaining <= TimeSpan.Zero)
                        {
                            RemainingTime = TimeSpan.Zero;
                            CountdownTick?.Invoke(this, TimeSpan.Zero);
                            await Task.WhenAny(triggerTcs.Task, Task.Delay(120, token));
                            triggerTcs.TrySetResult(DateTimeOffset.Now);
                            break;
                        }

                        RemainingTime = remaining;
                        CountdownTick?.Invoke(this, remaining);

                        await Task.WhenAny(triggerTcs.Task, Task.Delay(1000, token));
                    }

                    // 若因手动取消而退出等待循环，立即返回，避免发出 CountdownTick(00:00:00) 覆盖界面复位后的倒计时
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    RemainingTime = TimeSpan.Zero;
                    CountdownTick?.Invoke(this, TimeSpan.Zero);
                }
                finally
                {
                    s_pendingStageTriggers.TryRemove(stageExecId, out _);
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                var cmdText = stage.CommandText;
                if (totalCount > 1)
                {
                    StatusChanged?.Invoke(this, $"[阶段 {i + 1}/{totalCount}] 正在注入指令...");
                    _loggingService.LogInfo(
                        $"[Quartz触发] 第 {i + 1}/{totalCount} 阶段定时时间到达 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})，正在向 {cfg.TargetCliDisplayName} 终端 (PID: {cfg.TargetProcessId}) 注入指令: \"{cmdText}\"",
                        step);
                }
                else
                {
                    StatusChanged?.Invoke(this, "正在执行注入...");
                    _loggingService.LogInfo($"[Quartz触发] 定时时间到达 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})，开始向目标终端执行指令注入: \"{cmdText}\"...", step);
                }

                // 若是短间隔连续指令（<= 10秒）且终端已在前台，跳过冗余的 2.5 秒避峰等待；
                // 若是长间隔续接指令（如 300 秒、5 小时后），则完整执行避峰检测，保护用户 5 小时后可能正在进行的打字操作。
                bool skipIdleWait = i > 0 && stage.GetEffectiveDelay().TotalSeconds <= 10;

                var stepSuccess = await _injectionService.InjectCommandAsync(
                    cfg.TargetHwnd,
                    cfg.TargetProcessId,
                    cmdText,
                    cfg.AutoPressEnter,
                    restorePreviousFocus: false,
                    skipIdleWait: skipIdleWait);

                // 容错重试与后台静默兜底：若首次前台注入因焦点切换暂时受阻（如夜间锁屏或其它窗口短暂抢焦），
                // 延迟 1 秒重试一次前台注入，仍未成功则自动启用底层 WriteConsoleInput 静默通道兜底投递，确保 5 小时长周期任务绝不轻易流产。
                if (!stepSuccess && !token.IsCancellationRequested)
                {
                    _loggingService.LogWarning(
                        $"第 {i + 1}/{totalCount} 阶段首次前台注入未确认，1 秒后自动尝试重试与后台控制台静默通道兜底...",
                        step);
                    await Task.Delay(1000, token);

                    stepSuccess = await _injectionService.InjectCommandAsync(
                        cfg.TargetHwnd,
                        cfg.TargetProcessId,
                        cmdText,
                        cfg.AutoPressEnter,
                        restorePreviousFocus: false,
                        skipIdleWait: true);

                    if (!stepSuccess && !token.IsCancellationRequested)
                    {
                        stepSuccess = await _injectionService.InjectCommandSilentlyAsync(
                            cfg.TargetHwnd,
                            cfg.TargetProcessId,
                            cmdText,
                            cfg.AutoPressEnter,
                            targetCli: cfg.TargetCli);
                    }
                }

                if (!stepSuccess)
                {
                    allSuccess = false;
                    _loggingService.LogError(
                        totalCount > 1
                            ? $"第 {i + 1}/{totalCount} 阶段指令 \"{cmdText}\" 注入失败，已中止后续阶段调度。"
                            : $"向 {cfg.TargetCliDisplayName} 终端注入指令 \"{cmdText}\" 失败。",
                        step);
                    break;
                }

                injectedCount++;
            }

            string finishMsg;
            if (allSuccess)
            {
                finishMsg = totalCount > 1
                    ? $"已在 {DateTime.Now:HH:mm:ss} 圆满完成 {cfg.TargetCliDisplayName} 终端全部 {totalCount} 个阶段的链式指令注入！"
                    : $"已在 {DateTime.Now:HH:mm:ss} 成功向 {cfg.TargetCliDisplayName} 终端 (PID: {cfg.TargetProcessId}) 发送指令并确认！";
            }
            else
            {
                finishMsg = totalCount > 1
                    ? $"向 {cfg.TargetCliDisplayName} 终端执行多阶段指令未完全成功 (已完成 {injectedCount}/{totalCount} 个阶段)，请检查终端窗口状态。"
                    : $"向 {cfg.TargetCliDisplayName} 终端 (PID: {cfg.TargetProcessId}) 注入指令失败，请检查终端窗口是否已关闭。";
            }

            bool isCurrentRun = false;
            lock (_lock)
            {
                if (ReferenceEquals(_cts, ownerCts))
                {
                    IsRunning = false;
                    RemainingTime = TimeSpan.Zero;
                    isCurrentRun = true;
                }
            }

            if (isCurrentRun)
            {
                ExecutionCompleted?.Invoke(this, (allSuccess, finishMsg));
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Claude 终端定时调度执行异常: {ex.Message}", step, ex);
            bool isCurrentRun = false;
            lock (_lock)
            {
                if (ReferenceEquals(_cts, ownerCts))
                {
                    IsRunning = false;
                    RemainingTime = TimeSpan.Zero;
                    isCurrentRun = true;
                }
            }

            if (isCurrentRun)
            {
                ExecutionCompleted?.Invoke(this, (false, $"执行异常: {ex.Message}"));
            }
        }
        finally
        {
            if (quartzScheduler != null)
            {
                try
                {
                    await quartzScheduler.Shutdown(waitForJobsToComplete: false, CancellationToken.None);
                }
                catch
                {
                    // 忽略关闭异常
                }
            }

            lock (_lock)
            {
                if (ReferenceEquals(_cts, ownerCts))
                {
                    IsRunning = false;
                }
            }

            try
            {
                ownerCts.Dispose();
            }
            catch
            {
                // 忽略释放异常
            }
        }
    }

    public void Dispose()
    {
        CancelSchedule();
    }
}

/// <summary>
/// Quartz.NET 阶段触发任务：到达各阶段预定时间点时精确唤醒指令注入管线。
/// 注意：必须保持为 public 且具备无参构造函数，供 Quartz SimpleJobFactory 跨程序集反射实例化。
/// </summary>
public sealed class QuartzCommandStageJob : IJob
{
    public const string StageExecutionIdKey = "StageExecutionId";

    public QuartzCommandStageJob()
    {
    }

    public Task Execute(IJobExecutionContext context)
    {
        var execId = context.MergedJobDataMap.GetString(StageExecutionIdKey);
        if (!string.IsNullOrEmpty(execId))
        {
            ClaudeSchedulerService.TryCompleteStageTrigger(execId, context.FireTimeUtc);
        }
        return Task.CompletedTask;
    }
}
