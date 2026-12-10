using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.App.Views;
using BinBack.Core.Backup;
using BinBack.Core.Inventory;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Settings;
using BinBack.Core.Uninstall;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BinBack.App;

/// <summary>Composition root: data folders, DI container, theme, main window.</summary>
public partial class App : Application
{
    private static readonly TimeSpan LogRetention = TimeSpan.FromDays(30);

    private ServiceProvider? _services;

    public App()
    {
        // Raised after every theme application (start, SystemThemeWatcher on theme or accent changes).
        ApplicationThemeManager.Changed += (_, _) => UpdateAccentButtonText();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Texts follow the Windows display language (CurrentUICulture, English fallback); WPF formatting follows it too.
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));

        AppStatus status;
        try
        {
            ApplySystemTheme();

            var secureFolder = new WindowsSecureFolder();
            status = EnsureDataFolders(secureFolder);
            _services = ConfigureServices(secureFolder, status);

            var log = _services.GetRequiredService<ActionLog>();
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                log.Write("UnobservedTaskException", args.Exception.GetBaseException().ToString());
                args.SetObserved();
            };

            var window = _services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();

            _ = Task.Run(() => log.DeleteOlderThan(LogRetention)); // never throws; errors land in ActionLog.LastError
        }
        catch (Exception ex)
        {
            // Nothing usable exists yet (no window, no container): tell the user and exit instead of crashing silently.
            System.Windows.MessageBox.Show(ex.Message, Strings.StartupError_Title, System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        if (!status.BackupAvailable)
        {
            await ShowMessageAsync(Strings.Backup_Unavailable_Title,
                string.Format(CultureInfo.CurrentCulture, Strings.Backup_Unavailable_Message, status.BackupProblem));
        }
        else
        {
            await OfferBackupCleanupAsync();
        }
    }

    /// <summary>
    /// Spec §7.5: backups older than 30 days are offered for deletion at startup — once the main window (and with it the
    /// content dialog host) is loaded. Silent if there are none.
    /// </summary>
    private async Task OfferBackupCleanupAsync()
    {
        if (_services is null || MainWindow is not { } window)
            return;
        try
        {
            if (!window.IsLoaded)
            {
                var loaded = new TaskCompletionSource();
                window.Loaded += (_, _) => loaded.TrySetResult();
                await loaded.Task;
            }
            await _services.GetRequiredService<HistoryViewModel>().OfferCleanupAtStartupAsync();
        }
        catch (Exception ex)
        {
            _services.GetRequiredService<ActionLog>().Write("Alte Sicherungen beim Start", ex.Message);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    /// <summary>R38: creates/checks <c>%ProgramData%\BinBack\Backups</c> and <c>\Logs</c>; unsafe = no backups.</summary>
    private static AppStatus EnsureDataFolders(WindowsSecureFolder secureFolder)
    {
        try
        {
            secureFolder.EnsureAppFolders();
            return new AppStatus();
        }
        catch (UnsafeBackupFolderException ex)
        {
            return new AppStatus { BackupAvailable = false, BackupProblem = ex.Message };
        }
    }

    internal static ServiceProvider ConfigureServices(WindowsSecureFolder secureFolder, AppStatus status)
    {
        var services = new ServiceCollection();

        // Core (Windows implementations)
        services.AddSingleton<IFileSystem, FileSystem>();
        services.AddSingleton<IRegistryView, WindowsRegistryView>();
        services.AddSingleton<IMsiApi, WindowsMsiApi>();
        services.AddSingleton<IStoreAppSource, WindowsStoreAppSource>();
        services.AddSingleton<IMachineEnvironment>(WindowsMachineEnvironment.Instance);
        services.AddSingleton<BundleResolver>();
        services.AddSingleton<ProgramInventory>();
        services.AddSingleton(secureFolder);
        services.AddSingleton<ISecureFolder>(secureFolder);
        services.AddSingleton(sp => new ActionLog(sp.GetRequiredService<IFileSystem>(), secureFolder, secureFolder.LogsFolder));
        services.AddSingleton<ISettingsStore>(sp => new SettingsStore(sp.GetRequiredService<IFileSystem>(), secureFolder,
            Path.Combine(secureFolder.BaseFolder, SettingsStore.FileName), sp.GetRequiredService<ActionLog>()));

        // App services
        services.AddSingleton(status);
        services.AddSingleton<IProgramSource, InventoryProgramSource>();
        services.AddSingleton<IIconProvider, ShellIconProvider>();
        AddUninstallFlow(services, secureFolder);
        services.AddSingleton<IProgramDetailsSource, RegistryProgramDetailsSource>();
        services.AddSingleton<IShellLauncher, WindowsShellLauncher>();
        services.AddSingleton<INavigationViewPageProvider, ServicePageProvider>();

        // Pages: "Programme" and "Store-Apps" use the same view model type in different modes.
        services.AddSingleton(sp => new ProgramsPage(CreateProgramsViewModel(sp, ProgramListMode.All)));
        services.AddSingleton(sp => new StoreAppsPage(CreateProgramsViewModel(sp, ProgramListMode.StoreOnly)));
        services.AddSingleton<LeftoversPage>();
        services.AddSingleton<IBackupHistory, CoreBackupHistory>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<HistoryPage>();
        services.AddSingleton(sp => new SettingsViewModel(sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IDialogService>(), sp.GetRequiredService<ActionLog>(), secureFolder.BackupsFolder,
            secureFolder.LogsFolder));
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Task 15: uninstall → leftover scan → backup → delete (Core objects over the Windows implementations; the
    /// user-dependent ones per session user through <see cref="CoreSessionFactory"/>).
    /// </summary>
    private static void AddUninstallFlow(ServiceCollection services, WindowsSecureFolder secureFolder)
    {
        services.AddSingleton<IServiceView, WindowsServiceView>();
        services.AddSingleton<ITaskView, WindowsTaskView>();
        services.AddSingleton<IShortcutReader, WindowsShortcutReader>();
        services.AddSingleton<IServiceControl, WindowsServiceControl>();
        services.AddSingleton<IProcessKiller, WindowsProcessKiller>();
        services.AddSingleton<INativeFileOps, WindowsNativeFileOps>();
        services.AddSingleton<IPathResolver, WindowsPathResolver>();
        services.AddSingleton<IRestoreTarget, WindowsRestoreTarget>();
        services.AddSingleton<IProcessRunner, JobObjectProcessRunner>();
        services.AddSingleton(sp => new BackupService(sp.GetRequiredService<IFileSystem>(),
            sp.GetRequiredService<IRegistryView>(), sp.GetRequiredService<ITaskView>(), secureFolder.BackupsFolder,
            secureFolder, sp.GetRequiredService<IRestoreTarget>()));
        services.AddSingleton(sp => new UninstallRunner(sp.GetRequiredService<IRegistryView>(),
            sp.GetRequiredService<IMsiApi>(), sp.GetRequiredService<IStoreAppSource>(),
            sp.GetRequiredService<IProcessRunner>(), secureFolder, secureFolder.LogsFolder));
        services.AddSingleton(_ => new RestorePointService());
        services.AddSingleton<CoreSessionFactory>();

        services.AddSingleton<IUninstallService, CoreUninstallService>();
        services.AddSingleton<IScanService, CoreScanService>();
        services.AddSingleton<IBackupService, CoreBackupService>();
        services.AddSingleton<IRemovalService, CoreRemovalService>();
        services.AddSingleton<IRestorePointCreator, CoreRestorePointCreator>();
        services.AddSingleton<IUninstallSettings, StoredUninstallSettings>();
        services.AddSingleton<WpfDialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<WpfDialogService>());
        services.AddSingleton<NavigationViewNavigator>();
        services.AddSingleton<IPageNavigator>(sp => sp.GetRequiredService<NavigationViewNavigator>());
        services.AddSingleton<LeftoversViewModel>();
        services.AddSingleton<ILeftoverReview>(sp => sp.GetRequiredService<LeftoversViewModel>());
        services.AddSingleton<UninstallFlowViewModel>();
        services.AddSingleton<IProgramActions>(sp => sp.GetRequiredService<UninstallFlowViewModel>());
    }

    private static ProgramsViewModel CreateProgramsViewModel(IServiceProvider sp, ProgramListMode mode) =>
        new(sp.GetRequiredService<IProgramSource>(), sp.GetRequiredService<IIconProvider>(),
            sp.GetRequiredService<IProgramActions>(), sp.GetRequiredService<IProgramDetailsSource>(),
            sp.GetRequiredService<IShellLauncher>(), mode);

    /// <summary>Applies the current Windows theme (light/dark/high contrast); the main window then follows changes.</summary>
    private static void ApplySystemTheme()
    {
        var theme = ApplicationThemeManager.GetSystemTheme() switch
        {
            SystemTheme.Dark or SystemTheme.CapturedMotion or SystemTheme.Glow => ApplicationTheme.Dark,
            SystemTheme.HC1 or SystemTheme.HC2 or SystemTheme.HCBlack or SystemTheme.HCWhite => ApplicationTheme.HighContrast,
            _ => ApplicationTheme.Light,
        };
        ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
    }

    private static readonly string[] AccentButtonTextKeys =
        ["AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed"];

    /// <summary>
    /// Text on accent ("Primary") buttons. WPF-UI fixes it per theme (white in light, black in dark), which is unreadable
    /// on light accents in light mode (yellow: 2.1:1) and weak on dark accents in dark mode. Here: black or white,
    /// whichever contrasts more with the accent fill the button actually uses. High contrast keeps the system colours.
    /// </summary>
    internal static void UpdateAccentButtonText()
    {
        if (Current is not { } app)
            return;
        foreach (var key in AccentButtonTextKeys)
            app.Resources.Remove(key); // read the theme's own values below, not the previous override
        if (ApplicationThemeManager.GetAppTheme() == ApplicationTheme.HighContrast
            || app.TryFindResource("AccentButtonBackground") is not System.Windows.Media.SolidColorBrush { Color: var fill })
            return;

        var black = System.Windows.Media.Colors.Black;
        var white = System.Windows.Media.Colors.White;
        var text = Contrast(fill, black) >= Contrast(fill, white) ? black : white;
        app.Resources["AccentButtonForeground"] = Frozen(text, 1);
        app.Resources["AccentButtonForegroundPointerOver"] = Frozen(text, 1);
        app.Resources["AccentButtonForegroundPressed"] = Frozen(text, 0.7);

        static System.Windows.Media.SolidColorBrush Frozen(System.Windows.Media.Color color, double opacity)
        {
            var brush = new System.Windows.Media.SolidColorBrush(color) { Opacity = opacity };
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>WCAG 2 contrast ratio of two opaque colours (1 … 21).</summary>
    internal static double Contrast(System.Windows.Media.Color first, System.Windows.Media.Color second)
    {
        static double Channel(byte value)
        {
            var c = value / 255d;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double Luminance(System.Windows.Media.Color c) =>
            0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (l1, l2) = (Luminance(first), Luminance(second));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    /// <summary>Last line of defence: an unexpected UI exception is shown, never crashes the tool mid-action.</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        _ = ShowMessageAsync(Strings.ActionError_Title, e.Exception.Message);
    }

    private static async Task ShowMessageAsync(string title, string message)
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = title,
            Content = message,
            CloseButtonText = Strings.Ok,
        };
        await box.ShowDialogAsync();
    }
}
