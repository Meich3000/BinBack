using System.Windows.Controls;
using BinBack.App.ViewModels;

namespace BinBack.App.Views;

/// <summary>Page "Programme": all programs (spec §7.1).</summary>
public partial class ProgramsPage : Page
{
    public ProgramsPage(ProgramsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.EnsureLoadedAsync(); // first navigation loads; errors go to the InfoBar
    }

    public ProgramsViewModel ViewModel { get; }
}
