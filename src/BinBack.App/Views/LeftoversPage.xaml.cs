using System.Windows.Controls;
using BinBack.App.ViewModels;

namespace BinBack.App.Views;

/// <summary>Page "Reste": leftover review after uninstall/forced removal (spec §7.3, §7.6). No menu entry.</summary>
public partial class LeftoversPage : Page
{
    public LeftoversPage(LeftoversViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    public LeftoversViewModel ViewModel { get; }
}
