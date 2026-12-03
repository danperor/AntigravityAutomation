using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace AntigravityAutomation;

/// <summary>
/// 主窗口关闭确认弹窗的用户选择结果。
/// </summary>
public enum CloseConfirmAction
{
    Cancel,
    MinimizeToTray,
    ExitApplication
}

/// <summary>
/// 现代深色风格关闭确认对话框（替代原生 Win32 MessageBox）。
/// 清晰呈现当前正在运行的全部后台守护任务，提供“最小化到托盘（推荐）”、“直接退出”与“取消”三项明确操作。
/// </summary>
public partial class CloseConfirmDialog : Window
{
    public CloseConfirmAction SelectedAction { get; private set; } = CloseConfirmAction.Cancel;

    public CloseConfirmDialog(IReadOnlyList<string> runningTasks)
    {
        InitializeComponent();

        var tasks = (runningTasks is { Count: > 0 })
            ? runningTasks
            : new[] { "后台监控守护任务" };
        RunningTasksItemsControl.ItemsSource = tasks;

        Loaded += (_, _) =>
        {
            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            DialogRoot.BeginAnimation(OpacityProperty, fadeIn);
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void MinimizeToTrayButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedAction = CloseConfirmAction.MinimizeToTray;
        DialogResult = true;
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedAction = CloseConfirmAction.ExitApplication;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedAction = CloseConfirmAction.Cancel;
        DialogResult = false;
    }
}
