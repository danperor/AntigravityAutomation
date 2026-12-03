// 文件用途：CodeBuddyMonitorWindow.xaml 代码后台。
// 负责设置 DataContext、处理选择 CodeBuddy CN.exe 可执行文件对话框、打开日志目录以及关闭窗口时自动保存配置。

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using AntigravityAutomation.ViewModels;
using Microsoft.Win32;

namespace AntigravityAutomation;

/// <summary>
/// CodeBuddy CN 监控与自动重试独立配置窗口。
/// </summary>
public partial class CodeBuddyMonitorWindow : Window
{
    private readonly CodeBuddyMonitorViewModel? _viewModel;

    public CodeBuddyMonitorWindow()
    {
        InitializeComponent();
    }

    public CodeBuddyMonitorWindow(CodeBuddyMonitorViewModel viewModel) : this()
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
    }

    private void BrowseExeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;

        var initialDir = string.Empty;
        try
        {
            if (!string.IsNullOrWhiteSpace(_viewModel.ExePath))
            {
                initialDir = Path.GetDirectoryName(Environment.ExpandEnvironmentVariables(_viewModel.ExePath)) ?? string.Empty;
            }
        }
        catch
        {
            initialDir = string.Empty;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择 CodeBuddy CN 可执行文件",
            Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            InitialDirectory = Directory.Exists(initialDir) ? initialDir : string.Empty,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.ExePath = dialog.FileName;
            _viewModel.RefreshWindows();
        }
    }

    private void OpenCodeBuddyLogDirButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        try
        {
            var cfg = _viewModel.BuildConfig();
            var firstDir = cfg.UserDataDirs.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstDir))
            {
                return;
            }

            var logsDir = Path.Combine(Environment.ExpandEnvironmentVariables(firstDir), "logs");
            var targetDir = Directory.Exists(logsDir) ? logsDir : Environment.ExpandEnvironmentVariables(firstDir);
            if (!Directory.Exists(targetDir))
            {
                MessageBox.Show(this, $"目录不存在：{targetDir}", "打开日志目录", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = targetDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开目录：{ex.Message}", "打开日志目录", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // 关闭配置窗口时自动保存最新配置（不中断正在后台运行的 CodeBuddy 监控）。
        try
        {
            _viewModel?.SaveConfig();
        }
        catch
        {
            // 忽略。
        }

        base.OnClosed(e);
    }
}
