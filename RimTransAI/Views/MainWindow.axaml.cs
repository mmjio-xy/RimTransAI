using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RimTransAI.Models;
using RimTransAI.ViewModels;

namespace RimTransAI.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        PropertyChanged += OnShellPropertyChanged;
    }

    /// <summary>
    /// 最大化时去掉圆角外壳留白，避免边缘露出桌面。
    /// </summary>
    private void OnShellPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property.Name == nameof(WindowState))
        {
            UpdateShellForWindowState();
        }
    }

    private void UpdateShellForWindowState()
    {
        var maximized = WindowState == WindowState.Maximized;
        ShellBorder.Margin = maximized ? new Avalonia.Thickness(0) : new Avalonia.Thickness(8);
        ShellBorder.CornerRadius = maximized ? new Avalonia.CornerRadius(0) : new Avalonia.CornerRadius(12);
    }

    /// <summary>
    /// 自定义标题栏拖拽
    /// </summary>
    private void OnTitleBarPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 点击译文列编辑按钮，弹出编辑窗口。
    /// </summary>
    private async void OnEditTranslationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        if (button.Tag is not TranslationItem item)
            return;

        await TranslationEditWindow.ShowEditDialog(this, item);
    }

    /// <summary>
    /// 双击译文文本，弹出编辑窗口。
    /// </summary>
    private async void OnEditTranslationDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Grid grid)
            return;

        if (grid.Tag is not TranslationItem item)
            return;

        await TranslationEditWindow.ShowEditDialog(this, item);
    }
}
