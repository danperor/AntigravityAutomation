using System.Windows;
using AntigravityAutomation.ViewModels;

namespace AntigravityAutomation;

/// <summary>
/// Claude 终端定时指令调度器子窗口的代码后台。
/// </summary>
public partial class ClaudeSchedulerWindow : Window
{
    private readonly ClaudeSchedulerViewModel _viewModel;

    public ClaudeSchedulerWindow(ClaudeSchedulerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.RequestCloseWindow = () =>
        {
            Dispatcher.Invoke(Close);
        };
    }

    private void Preset5Hours_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCountdown(5, 0, 0);
    }

    private void Preset1Hour_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCountdown(1, 0, 0);
    }

    private void Preset30Mins_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCountdown(0, 30, 0);
    }

    private void Preset10Secs_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCountdown(0, 0, 10);
    }

    private void PresetKimiSession_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCommand("2");
    }

    private void PresetKimiOnce_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCommand("1");
    }

    private void PresetContinue_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPresetCommand("继续");
    }

    private void CommandItemTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            _viewModel.ActiveCommandItem = item;
        }
    }

    private void ItemDelay2Secs_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            item.SetDelayPreset(0, 0, 2);
        }
    }

    private void ItemDelay10Secs_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            item.SetDelayPreset(0, 0, 10);
        }
    }

    private void ItemDelay300Secs_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            item.SetDelayPreset(0, 0, 300);
        }
    }

    private void ItemDelay30Mins_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            item.SetDelayPreset(0, 30, 0);
        }
    }

    private void ItemDelay1Hour_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            item.SetDelayPreset(1, 0, 0);
        }
    }

    private void ItemDelay5Hours_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduledCommandItem item })
        {
            item.SetDelayPreset(5, 0, 0);
        }
    }

    private void OpenLogDirButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var logDir = System.IO.Path.Combine(System.AppContext.BaseDirectory, "logs");
            if (!System.IO.Directory.Exists(logDir))
            {
                System.IO.Directory.CreateDirectory(logDir);
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = logDir,
                UseShellExecute = true
            });
        }
        catch (System.Exception ex)
        {
            MessageBox.Show($"无法打开日志目录: {ex.Message}", "打开日志", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
