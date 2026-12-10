using BinBack.App.Views;
using Wpf.Ui.Controls;

namespace BinBack.App.Services;

/// <summary>
/// <see cref="IPageNavigator"/> over the main window's <see cref="INavigationView"/>. The leftovers page has no menu
/// entry; returning goes back to the menu page it was opened from (default: "Programme").
/// </summary>
public sealed class NavigationViewNavigator : IPageNavigator
{
    private INavigationView? _view;
    private Type _returnPage = typeof(ProgramsPage);

    /// <summary>Set once by the main window.</summary>
    public void Attach(INavigationView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        _view = view;
    }

    public void ShowLeftovers()
    {
        if (_view is null)
            return;
        if (_view.SelectedItem?.TargetPageType is { } current && current != typeof(LeftoversPage))
            _returnPage = current;
        _view.Navigate(typeof(LeftoversPage));
    }

    public void ReturnFromLeftovers() => _view?.Navigate(_returnPage);
}
