// 文件用途：WPF 应用程序代码后台。
// 职责：
//   1. OnStartup：构建 ServiceCollection 注册三个后台服务（按命名约定），
//      初始化 Serilog 全局 logger，构建 ServiceProvider 解析 MainViewModel，
//      创建 MainWindow 注入 ViewModel 并显示。
//   2. OnExit：释放 ServiceProvider 与 LoggingService，关闭并刷新 Serilog logger。
// 说明：服务实现类（LoggingService / ElementExplorerService / ElectronAutomationService）
//       由另一工程师并行创建，本文件按命名约定引用。若其尚未存在，编译将失败，属预期情况。

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using AntigravityAutomation.Services;
using AntigravityAutomation.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace AntigravityAutomation;

/// <summary>
/// WPF 应用程序类。对应 App.xaml 的代码后台。
/// </summary>
public partial class App : System.Windows.Application
{
    [Flags]
    private enum ExecutionState : uint
    {
        EsSystemRequired = 0x00000001,
        EsDisplayRequired = 0x00000002,
        EsContinuous = 0x80000000
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    // 依赖注入容器，OnExit 时释放。
    private ServiceProvider? _serviceProvider;

    // 日志服务引用，OnExit 时显式 Dispose 以刷新并关闭日志 Sink。
    private ILoggingService? _loggingService;

    // 周期性刷新系统防休眠状态的定时器（防止系统或组策略超时重置空闲计时器）。
    private DispatcherTimer? _keepAwakeTimer;

    /// <summary>
    /// 向操作系统声明保持系统与显示器唤醒，阻止自动进入睡眠/休眠。
    /// </summary>
    private static void ApplyPreventSleep()
    {
        try
        {
            SetThreadExecutionState(
                ExecutionState.EsContinuous |
                ExecutionState.EsSystemRequired |
                ExecutionState.EsDisplayRequired);
        }
        catch
        {
            // 忽略极端环境下的异常。
        }
    }

    /// <summary>
    /// 退出时清除防休眠标志，恢复操作系统正常电源管理策略。
    /// </summary>
    private static void ClearPreventSleep()
    {
        try
        {
            SetThreadExecutionState(ExecutionState.EsContinuous);
        }
        catch
        {
            // 忽略。
        }
    }

    /// <summary>
    /// 应用启动事件处理。构建 DI 容器、初始化 Serilog、创建并显示主窗口。
    /// </summary>
    /// <param name="sender">事件发送者。</param>
    /// <param name="e">启动事件参数。</param>
    private void OnStartup(object sender, StartupEventArgs e)
    {
        // 初始化 Serilog 全局 logger：按日期滚动写入 logs 目录，便于事后分析调试。
        InitializeSerilog();

        // 启动时立即通知操作系统阻止系统休眠与息屏，并每 60 秒续期一次。
        ApplyPreventSleep();
        _keepAwakeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        _keepAwakeTimer.Tick += (_, _) => ApplyPreventSleep();
        _keepAwakeTimer.Start();

        // 构建依赖注入容器并注册服务。
        var serviceCollection = new ServiceCollection();
        ConfigureServices(serviceCollection);

        _serviceProvider = serviceCollection.BuildServiceProvider();

        // 解析日志服务（单例），OnExit 时显式释放。
        _loggingService = _serviceProvider.GetRequiredService<ILoggingService>();

        // 解析主视图模型（其构造函数注入服务）。
        var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
        var trayService = _serviceProvider.GetRequiredService<ITrayService>();
        var claudeVm = _serviceProvider.GetRequiredService<ClaudeSchedulerViewModel>();
        var schedulerService = _serviceProvider.GetRequiredService<IClaudeSchedulerService>();
        var hotkeyService = _serviceProvider.GetRequiredService<IGlobalHotkeyService>();
        var kimiWatcherService = _serviceProvider.GetRequiredService<IKimiTerminalWatcherService>();
        var codeBuddyVm = _serviceProvider.GetRequiredService<CodeBuddyMonitorViewModel>();
        var codeBuddyService = _serviceProvider.GetRequiredService<ICodeBuddyMonitorService>();
        var claudeWatcherService = _serviceProvider.GetRequiredService<IClaudeCodeWatcherService>();

        if (codeBuddyService.Config.AutoStartOnLaunch)
        {
            codeBuddyService.Start(codeBuddyService.Config);
        }

        // 记入启动日志，便于确认界面层装配完成。
        _loggingService.LogInfo("Antigravity IDE 自动化工具启动完成，界面层已装配就绪");
        _loggingService.LogInfo("已启用系统防休眠保护（阻止系统睡眠与息屏），程序运行期间保持本机唤醒", "电源守护");

        // 创建主窗口注入 ViewModel 并显示。
        var mainWindow = new MainWindow(
            mainViewModel,
            trayService,
            claudeVm,
            schedulerService,
            hotkeyService,
            kimiWatcherService,
            codeBuddyVm,
            codeBuddyService,
            claudeWatcherService);
        MainWindow = mainWindow;
        SessionEnding += (_, _) => mainWindow.PrepareForExit();
        mainWindow.Show();
    }

    /// <summary>
    /// 应用退出事件处理。释放容器与日志服务，关闭 Serilog logger。
    /// </summary>
    /// <param name="sender">事件发送者。</param>
    /// <param name="e">退出事件参数。</param>
    private void OnExit(object sender, ExitEventArgs e)
    {
        _keepAwakeTimer?.Stop();
        _keepAwakeTimer = null;
        ClearPreventSleep();

        _loggingService?.LogInfo("Antigravity IDE 自动化工具退出，已恢复系统默认休眠策略，开始释放资源");

        // 释放日志服务（若其实现 IDisposable，会刷新并关闭日志 Sink）。
        if (_loggingService is IDisposable disposableLoggingService)
        {
            disposableLoggingService.Dispose();
        }

        // 释放 DI 容器及其管理的所有单例服务。
        _serviceProvider?.Dispose();

        // 关闭并刷新 Serilog 全局 logger。
        Log.CloseAndFlush();
    }

    /// <summary>
    /// 配置依赖注入容器：注册三个后台服务（按命名约定）与 MainViewModel。
    /// 日志服务注册为单例，确保界面订阅与业务写入共享同一实例。
    /// </summary>
    /// <param name="services">服务集合。</param>
    private static void ConfigureServices(IServiceCollection services)
    {
        // 日志服务：单例，界面订阅 LogStream 与业务写入须共享同一实例。
        services.AddSingleton<ILoggingService, LoggingService>();

        // 元素探索服务：作用域或单例均可，此处注册为单例避免重复创建底层 Playwright 资源。
        services.AddSingleton<IElementExplorerService, ElementExplorerService>();

        // Electron 自动化服务：单例，保留 StatusChanged 事件订阅的稳定性。
        services.AddSingleton<IElectronAutomationService, ElectronAutomationService>();

        // 应用调试重启服务：单例，供"调试重启"按钮使用。
        services.AddSingleton<IAppRelaunchService, AppRelaunchService>();

        // 审批审计服务：单例，监控服务写入、界面启动时读取历史共用同一实例。
        services.AddSingleton<IApprovalAuditService, ApprovalAuditService>();

        // 终端探测与定时调度、Kimi打断智能审批服务
        services.AddSingleton<ITerminalFinderService, TerminalFinderService>();
        services.AddSingleton<ITerminalInjectionService, TerminalInjectionService>();
        services.AddSingleton<IClaudeSchedulerService, ClaudeSchedulerService>();
        services.AddSingleton<IKimiTerminalWatcherService, KimiTerminalWatcherService>();
        services.AddSingleton<IClaudeCodeWatcherService, ClaudeCodeWatcherService>();
        services.AddSingleton<IGlobalHotkeyService, GlobalHotkeyService>();
        services.AddSingleton<ITrayService, TrayService>();
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<ClaudeSchedulerViewModel>();

        // CodeBuddy CN 独立 5 小时限额监控与自动重试服务
        services.AddSingleton<ICodeBuddyMonitorService, CodeBuddyMonitorService>();
        services.AddSingleton<CodeBuddyMonitorViewModel>();

        // 主视图模型：单例，整个应用生命周期共享一个 ViewModel 实例。
        services.AddSingleton<MainViewModel>();
    }

    /// <summary>
    /// 初始化 Serilog 全局 logger。配置按日期滚动的文件 Sink，输出到 logs 目录。
    /// 若 LoggingService 内部已自行初始化 Serilog，此处配置作为全局兜底。
    /// </summary>
    private static void InitializeSerilog()
    {
        try
        {
            var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, "antigravity-.log");

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Async(a => a.File(
                    path: logPath,
                    rollingInterval: RollingInterval.Day,
                    outputTemplate:
                        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level:u3}] {Message:lj}{NewLine}{Exception}"))
                .CreateLogger();

            Log.Information("Serilog 全局 logger 初始化完成，日志输出目录：logs");
        }
        catch (Exception ex)
        {
            // 日志初始化失败不应阻止应用启动，仅输出到调试通道。
            System.Diagnostics.Debug.WriteLine($"Serilog 初始化失败：{ex}");
        }
    }
}
