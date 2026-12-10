using BinBack.App.Services;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BinBack.App.Views;

public partial class MainWindow : FluentWindow
{
    public MainWindow(INavigationViewPageProvider pageProvider, WpfDialogService dialogs, NavigationViewNavigator navigator)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(navigator);
        InitializeComponent();
        dialogs.SetHost(RootDialogHost);
        navigator.Attach(RootNavigation);

        // Light/dark follows Windows, also when it changes while the tool runs; Mica is re-applied on each change.
        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);

        RootNavigation.SetPageProviderService(pageProvider);
        Loaded += (_, _) => RootNavigation.Navigate(typeof(ProgramsPage));
    }
}
