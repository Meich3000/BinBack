using System.Windows.Controls;
using BinBack.App.ViewModels;

namespace BinBack.App.Views;

/// <summary>Page "Store-Apps": the program list in <see cref="ProgramListMode.StoreOnly"/> mode.</summary>
public partial class StoreAppsPage : Page
{
    public StoreAppsPage(ProgramsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.EnsureLoadedAsync();
    }

    public ProgramsViewModel ViewModel { get; }
}
