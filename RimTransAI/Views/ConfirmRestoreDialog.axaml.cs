using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RimTransAI.ViewModels;

namespace RimTransAI.Views;

public partial class ConfirmRestoreDialog : Window
{
    public ConfirmRestoreDialog()
    {
        InitializeComponent();
    }

    public ConfirmRestoreDialog(string modName, string version, string targetLanguage, string backupFileName, string backupDate, string backupSize)
    {
        InitializeComponent();
        var viewModel = new ConfirmRestoreDialogViewModel(modName, version, targetLanguage, backupFileName, backupDate, backupSize);
        viewModel.CurrentWindow = this;
        DataContext = viewModel;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
