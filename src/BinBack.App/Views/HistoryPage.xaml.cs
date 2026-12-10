using System.Windows.Controls;
using BinBack.App.ViewModels;

namespace BinBack.App.Views;

/// <summary>Page "Verlauf": backups with "Rückgängig" and the cleanup of old backups (spec §7.5).</summary>
public partial class HistoryPage : Page
{
    public HistoryPage(HistoryViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadAsync(); // every visit: new backups may exist; errors go to the InfoBar
    }

    public HistoryViewModel ViewModel { get; }
}
