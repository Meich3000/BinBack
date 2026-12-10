using System.Windows.Controls;
using BinBack.App.ViewModels;

namespace BinBack.App.Views;

/// <summary>Page "Einstellungen": restore point and silent default, data folders, version and license.</summary>
public partial class SettingsPage : Page
{
    public SettingsPage(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadAsync(); // never throws: the store falls back to the defaults
    }

    public SettingsViewModel ViewModel { get; }
}
