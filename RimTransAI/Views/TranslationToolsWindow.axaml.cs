using System;
using Avalonia.Controls;
using RimTransAI.ViewModels;

namespace RimTransAI.Views;

public partial class TranslationToolsWindow : Window
{
    public TranslationToolsWindow()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is TranslationToolsViewModel viewModel)
        {
            viewModel.CurrentWindow = this;
        }
    }
}
