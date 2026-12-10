using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.App.Views;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using static BinBack.App.Tests.FlowData;
using DataGrid = System.Windows.Controls.DataGrid;

namespace BinBack.App.Tests;

/// <summary>
/// Render harness: builds the real main window (App.xaml resources, WPF-UI theme, NavigationView) with fake view-model
/// data off-screen, shows every page and a content dialog in the light and the dark theme and writes PNGs to
/// <c>tests/ui-renders/</c> (gitignored) for a visual check. Also asserts, measured on the rendered pixels, what made
/// the program list unreadable once: text contrast (list headers/cells and accent buttons WCAG AA 4.5:1, every other
/// enabled text 3:1, disabled text 2:1; accent buttons also for ten Windows accent colours) and the toolbar staying inside the visible page
/// (the page must not scroll as a whole). Runs in about 25 s; filter with <c>Category!=UiRender</c> to skip it.
/// </summary>
public class UiRenderTests
{
    // MainWindow's default size: what a user sees on first start (1500 x 900 pixels at 125 % scaling).
    private const double WindowWidth = 1200;
    private const double WindowHeight = 720;
    private const double MinContrast = 4.5; // WCAG AA for normal text: list headers and cells
    private const double MinTextContrast = 3.0; // every other enabled text (secondary hints, placeholders, large text)
    private const double MinDisabledContrast = 2.0; // disabled controls: dimmed on purpose, but never invisible

    [Fact]
    [Trait("Category", "UiRender")]
    public void Every_page_is_readable_in_light_and_dark()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var frame = new DispatcherFrame();
            var task = RenderAllAsync();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            failure = task.Exception?.GetBaseException();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(3)), "render thread timed out");
        if (failure is not null)
            throw new InvalidOperationException("UI render failed: " + failure.Message, failure);
    }

    private static async Task RenderAllAsync()
    {
        var app = Application.Current as App ?? new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var outDir = Path.Combine(RepoRoot(), "tests", "ui-renders");
        Directory.CreateDirectory(outDir);

        var problems = new List<string>();
        foreach (var theme in new[] { ApplicationTheme.Light, ApplicationTheme.Dark })
        {
            // Same order as App.OnStartup: theme first, then a new window. A theme switch on an open window re-resolves
            // brushes and once hid texts that only start right (pages that inherited black from WPF's Page default).
            ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
            var suffix = theme.ToString().ToLowerInvariant();
            var pages = new Pages();
            var dialogs = new WpfDialogService();
            var navigator = new NavigationViewNavigator();
            var window = new MainWindow(pages, dialogs, navigator)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Width = WindowWidth,
                Height = WindowHeight,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            window.Show();
            await IdleAsync(800);
            // MainWindow's SystemThemeWatcher applies the Windows theme on load. Only when that is not the theme under
            // test does the harness switch on the open window (masks start-only faults for that theme).
            if (ApplicationThemeManager.GetAppTheme() != theme)
            {
                ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
                await IdleAsync(300);
            }
            var navigation = (NavigationView)window.FindName("RootNavigation");

            navigation.Navigate(typeof(ProgramsPage));
            await IdleAsync(900);
            var list = Find<ProgramListView>(pages.Programs)!;
            var grid = (DataGrid)list.FindName("ProgramGrid");
            await pages.ProgramsVm.EnsureLoadedAsync();
            pages.ProgramsVm.Selected = pages.ProgramsVm.Rows.First(r => r.Name.StartsWith("Contoso", StringComparison.Ordinal));
            await pages.ProgramsVm.DetailsLoading;
            await IdleAsync(300);
            Save(window, Path.Combine(outDir, $"programs-overview-{suffix}.png")); // details collapsed, as on start (README)
            foreach (var expander in FindAll<Expander>(list))
                expander.IsExpanded = true;
            await IdleAsync(500);
            // The expander slides its content in (animation); on a busy machine the first shot can catch the details
            // grid's header still clipped. A real defect stays in every attempt; a pending animation does not.
            Shot shot = null!;
            List<string> pageProblems = [];
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0)
                    await IdleAsync(500);
                pageProblems = [];
                shot = Save(window, Path.Combine(outDir, $"programs-{suffix}.png"));
                CheckList(pageProblems, $"programs/{suffix}", shot, grid);
                CheckSelectionDoesNotShift(pageProblems, $"programs/{suffix}", grid);
                CheckColumnsFit(pageProblems, $"programs/{suffix}", grid);
                // With the registry values expanded at the default window size, the list still shows a few rows.
                if (grid.ActualHeight < 150)
                    pageProblems.Add($"programs/{suffix}: list only {grid.ActualHeight:0} px high with the details expanded");
                CheckToolbar(pageProblems, $"programs/{suffix}", window, list);
                foreach (var details in FindAll<DataGrid>(list).Where(g => g != grid))
                    CheckList(pageProblems, $"programs-registry-values/{suffix}", shot, details);
                CheckTexts(pageProblems, $"programs/{suffix}", shot, window);
                if (pageProblems.Count == 0)
                    break;
            }
            problems.AddRange(pageProblems);

            // a broken row: "Deinstallieren" disabled, only "Erzwungen entfernen"
            pages.ProgramsVm.Selected = pages.ProgramsVm.Rows.First(r => r.IsBroken);
            await pages.ProgramsVm.DetailsLoading;
            await IdleAsync(300);
            shot = Save(window, Path.Combine(outDir, $"programs-broken-selected-{suffix}.png"));
            CheckTexts(problems, $"programs-broken/{suffix}", shot, window);

            var confirm = dialogs.ConfirmAsync(new DialogRequest(DialogKind.ConfirmUninstall, "Contoso Studio deinstallieren?",
                "Contoso Studio 12.4 (Contoso Ltd.) wird mit dem Deinstaller des Herstellers entfernt.", "Deinstallieren",
                "Abbrechen") { OptionText = "Wiederherstellungspunkt anlegen" });
            await IdleAsync(700);
            shot = Save(window, Path.Combine(outDir, $"dialog-{suffix}.png"));
            var host = (ContentDialogHost)window.FindName("RootDialogHost");
            foreach (var open in FindAll<ContentDialog>(host))
                CheckTexts(problems, $"dialog/{suffix}", shot, open);
            foreach (var open in FindAll<ContentDialog>(host))
                open.Hide();
            await confirm;
            await IdleAsync(300);

            navigation.Navigate(typeof(StoreAppsPage));
            await IdleAsync(900);
            await pages.StoreVm.EnsureLoadedAsync();
            await IdleAsync(300);
            var storeList = Find<ProgramListView>(pages.Store)!;
            shot = Save(window, Path.Combine(outDir, $"store-apps-{suffix}.png"));
            CheckList(problems, $"store-apps/{suffix}", shot, (DataGrid)storeList.FindName("ProgramGrid"));
            CheckColumnsFit(problems, $"store-apps/{suffix}", (DataGrid)storeList.FindName("ProgramGrid"));
            CheckToolbar(problems, $"store-apps/{suffix}", window, storeList);
            CheckTexts(problems, $"store-apps/{suffix}", shot, window);

            navigation.Navigate(typeof(LeftoversPage));
            await IdleAsync(900);
            shot = Save(window, Path.Combine(outDir, $"leftovers-{suffix}.png"));
            CheckTexts(problems, $"leftovers/{suffix}", shot, window);

            navigation.Navigate(typeof(HistoryPage));
            await IdleAsync(900);
            shot = Save(window, Path.Combine(outDir, $"history-{suffix}.png"));
            CheckTexts(problems, $"history/{suffix}", shot, window);

            navigation.Navigate(typeof(SettingsPage));
            await IdleAsync(900);
            shot = Save(window, Path.Combine(outDir, $"settings-{suffix}.png"));
            CheckTexts(problems, $"settings/{suffix}", shot, window);

            // "Deinstallieren" (accent button) with other Windows accent colours. Last: switching the theme on the open
            // window re-resolves inherited brushes and would hide texts that are only wrong right after the start.
            navigation.Navigate(typeof(ProgramsPage));
            await IdleAsync(900);
            pages.ProgramsVm.Selected = pages.ProgramsVm.Rows.First(r => r.Name.StartsWith("Contoso", StringComparison.Ordinal));
            await pages.ProgramsVm.DetailsLoading;
            await IdleAsync(300);
            foreach (var accent in Accents)
            {
                // WPF-UI resolves part of its accent brushes when the theme dictionary loads: reload it after the accent.
                ApplicationAccentColorManager.Apply(accent, theme);
                ApplicationThemeManager.Apply(theme == ApplicationTheme.Dark ? ApplicationTheme.Light : ApplicationTheme.Dark,
                    WindowBackdropType.Mica, false);
                ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, false);
                await IdleAsync(150);
                shot = Save(window, Path.Combine(outDir, $"accent-{accent.ToString()[3..]}-{suffix}.png"));
                foreach (var button in FindAll<Wpf.Ui.Controls.Button>(list).Where(b => b.Appearance == ControlAppearance.Primary))
                {
                    foreach (var caption in FindAll<System.Windows.Controls.TextBlock>(button).Where(IsText))
                        CheckContrast(problems, $"programs/{suffix} accent {accent}", shot, caption, MinContrast);
                }
            }
            ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true); // back to the Windows accent
            await IdleAsync(150);
            window.Close();
        }

        app.Shutdown();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>Windows accent presets (blue, red, rose, pink, purple, green, orange, yellow, grey, dark grey).</summary>
    private static readonly Color[] Accents =
    [
        Color.FromRgb(0x00, 0x78, 0xD4), Color.FromRgb(0xE8, 0x11, 0x23), Color.FromRgb(0xEA, 0x00, 0x5E),
        Color.FromRgb(0xE3, 0x00, 0x8C), Color.FromRgb(0x88, 0x17, 0x98), Color.FromRgb(0x10, 0x7C, 0x10),
        Color.FromRgb(0xCA, 0x50, 0x10), Color.FromRgb(0xFF, 0xB9, 0x00), Color.FromRgb(0x68, 0x76, 0x8A),
        Color.FromRgb(0x4C, 0x4A, 0x48),
    ];

    /// <summary>Lets layout, bindings, async loads and the page transition settle.</summary>
    private static async Task IdleAsync(int milliseconds)
    {
        await Task.Delay(milliseconds);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// Renders the window's content over the theme's background colour (Mica, drawn by DWM and transparent for WPF, is
    /// approximated by <c>ApplicationBackgroundBrush</c>), writes the PNG and keeps the pixels for the contrast checks.
    /// </summary>
    private static Shot Save(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        var width = (int)Math.Ceiling(root.ActualWidth);
        var height = (int)Math.Ceiling(root.ActualHeight);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var background = Application.Current.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.Gray;
            context.DrawRectangle(background, null, new Rect(0, 0, width, height));
            context.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path))
            encoder.Save(stream);

        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return new Shot(root, pixels, width, height);
    }

    /// <summary>A rendered window: opaque BGRA pixels (the background is drawn first) and the element they show.</summary>
    private sealed record Shot(FrameworkElement Root, byte[] Pixels, int Width, int Height)
    {
        public Color At(int x, int y)
        {
            var i = (y * Width + x) * 4;
            return Color.FromRgb(Pixels[i + 2], Pixels[i + 1], Pixels[i]);
        }
    }

    /// <summary>Column header and the cell texts of the visible rows must be readable (WCAG AA).</summary>
    private static void CheckList(List<string> problems, string where, Shot shot, DataGrid grid)
    {
        var headers = FindAll<System.Windows.Controls.Primitives.DataGridColumnHeader>(grid)
            .SelectMany(h => FindAll<System.Windows.Controls.TextBlock>(h).Where(IsText).Take(1))
            .ToList();
        if (headers.Count == 0)
            problems.Add($"{where}: no column header text");
        foreach (var header in headers)
            CheckContrast(problems, $"{where} header", shot, header, MinContrast);

        var cells = FindAll<DataGridCell>(grid)
            .SelectMany(c => FindAll<System.Windows.Controls.TextBlock>(c).Where(IsText).Take(1))
            .ToList();
        if (cells.Count == 0)
            problems.Add($"{where}: no cell text rendered");
        foreach (var cell in cells)
            CheckContrast(problems, $"{where} cell", shot, cell, MinContrast);
    }

    /// <summary>
    /// At the default window size the list fits its view (no horizontal scrolling, last column not cut off), no column
    /// header is clipped and the cells of fixed-content columns (all but the star-sized name columns) show in full.
    /// </summary>
    private static void CheckColumnsFit(List<string> problems, string where, DataGrid grid)
    {
        var viewer = Find<ScrollViewer>(grid);
        if (viewer is not null && viewer.ExtentWidth > viewer.ViewportWidth + 1)
            problems.Add($"{where}: list is {viewer.ExtentWidth:0} px wide, view {viewer.ViewportWidth:0} px (columns cut off)");
        foreach (var header in FindAll<System.Windows.Controls.Primitives.DataGridColumnHeader>(grid).Where(h => h.Column is not null))
        {
            foreach (var text in FindAll<System.Windows.Controls.TextBlock>(header).Where(IsText).Take(1))
            {
                if (IsClipped(text))
                    problems.Add($"{where}: column header '{text.Text}' clipped");
            }
        }
        foreach (var cell in FindAll<DataGridCell>(grid).Where(c => c.IsVisible && !c.Column.Width.IsStar))
        {
            foreach (var text in FindAll<System.Windows.Controls.TextBlock>(cell).Where(IsText))
            {
                if (IsClipped(text))
                    problems.Add($"{where}: cell '{text.Text}' clipped");
            }
        }
    }

    /// <summary>The text needs more width than it got (cut off or trimmed with an ellipsis).</summary>
    private static bool IsClipped(System.Windows.Controls.TextBlock text)
    {
        if (!text.IsVisible || text.ActualWidth < 1)
            return false;
        var formatted = new FormattedText(text.Text, System.Globalization.CultureInfo.CurrentUICulture, text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black,
            VisualTreeHelper.GetDpi(text).PixelsPerDip);
        var available = text.ActualWidth;
        for (DependencyObject? parent = VisualTreeHelper.GetParent(text); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is DataGridCell or System.Windows.Controls.Primitives.DataGridColumnHeader)
            {
                var element = (FrameworkElement)parent;
                var origin = text.TransformToAncestor(element).Transform(default).X;
                available = Math.Min(available, element.ActualWidth - origin);
                break;
            }
        }
        return formatted.WidthIncludingTrailingWhitespace > available + 0.5;
    }

    /// <summary>
    /// M2: selecting a row must not move its cells (the selection pill once sat in the row header's Auto column and
    /// widened it by 3 px on selection). The first cell of the selected row starts where the other rows' first cells do.
    /// </summary>
    private static void CheckSelectionDoesNotShift(List<string> problems, string where, DataGrid grid)
    {
        var rows = FindAll<DataGridRow>(grid)
            .Where(r => r.IsVisible && FindAll<DataGridCell>(r).Any())
            .Select(r => (r.IsSelected, X: FindAll<DataGridCell>(r).First().TransformToAncestor(grid).Transform(default).X))
            .ToList();
        if (!rows.Any(r => r.IsSelected) || !rows.Any(r => !r.IsSelected))
        {
            problems.Add($"{where}: no selected and unselected row to compare");
            return;
        }
        var shift = rows.First(r => r.IsSelected).X - rows.First(r => !r.IsSelected).X;
        if (Math.Abs(shift) > 0.5)
            problems.Add($"{where}: selecting a row shifts its cells by {shift:0.##} px");
    }

    /// <summary>
    /// Every visible text below <paramref name="root"/>: at least 3:1 (catches white on white and similar), disabled
    /// controls at least 2:1 (dimmed on purpose, WCAG exempts them, but they must stay visible); texts scrolled partly
    /// out of their viewport are skipped.
    /// </summary>
    private static void CheckTexts(List<string> problems, string where, Shot shot, DependencyObject root)
    {
        foreach (var text in FindAll<System.Windows.Controls.TextBlock>(root))
        {
            if (IsText(text) && text.IsVisible)
                CheckContrast(problems, where, shot, text, text.IsEnabled ? MinTextContrast : MinDisabledContrast);
        }
    }

    /// <summary>Real text, not an icon glyph (SymbolIcon/FontIcon render private-use characters).</summary>
    private static bool IsText(System.Windows.Controls.TextBlock text) =>
        text.Text.Any(c => !char.IsWhiteSpace(c) && c is < '' or > '');

    /// <summary>
    /// Contrast from the rendered pixels inside the text's bounds: the most frequent colour is the background, the colour
    /// that differs most from it is the glyph colour.
    /// </summary>
    private static void CheckContrast(List<string> problems, string what, Shot shot, System.Windows.Controls.TextBlock text,
        double minimum)
    {
        if (text.ActualWidth < 2 || text.ActualHeight < 2 || !shot.Root.IsAncestorOf(text))
            return;
        var bounds = text.TransformToAncestor(shot.Root).TransformBounds(new Rect(text.RenderSize));
        for (var parent = VisualTreeHelper.GetParent(text); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollContentPresenter viewport && shot.Root.IsAncestorOf(viewport))
            {
                var visible = viewport.TransformToAncestor(shot.Root).TransformBounds(new Rect(viewport.RenderSize));
                if (!visible.Contains(bounds))
                    return; // partly scrolled out of view
            }
        }
        var x0 = Math.Max(0, (int)Math.Floor(bounds.Left));
        var y0 = Math.Max(0, (int)Math.Floor(bounds.Top));
        var x1 = Math.Min(shot.Width, (int)Math.Ceiling(bounds.Right));
        var y1 = Math.Min(shot.Height, (int)Math.Ceiling(bounds.Bottom));
        if (x1 - x0 < 2 || y1 - y0 < 2)
            return;

        var counts = new Dictionary<Color, int>();
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var c = shot.At(x, y);
                counts[c] = counts.GetValueOrDefault(c) + 1;
            }
        }
        var background = counts.MaxBy(kv => kv.Value).Key;
        var glyph = counts.Keys.MaxBy(c => Contrast(c, background));
        var ratio = Contrast(glyph, background);
        if (ratio < minimum)
            problems.Add($"{what} '{text.Text}': contrast {ratio:0.00} < {minimum} (text {glyph}, background {background})");
    }

    private static double Contrast(Color first, Color second) => App.Contrast(first, second);

    /// <summary>The search box must be inside the window, i.e. the page does not scroll the toolbar away.</summary>
    private static void CheckToolbar(List<string> problems, string where, Window window, ProgramListView list)
    {
        var search = FindAll<Wpf.Ui.Controls.TextBox>(list).FirstOrDefault();
        if (search is null || !search.IsVisible)
        {
            problems.Add($"{where}: search box not visible");
            return;
        }
        var top = search.TranslatePoint(new Point(0, 0), (UIElement)window.Content).Y;
        if (top < 0 || top > WindowHeight / 3)
            problems.Add($"{where}: search box at y={top:0} (scrolled out of the toolbar position)");
        var grid = (DataGrid)list.FindName("ProgramGrid");
        if (grid.ActualHeight > WindowHeight)
            problems.Add($"{where}: program grid is {grid.ActualHeight:0} px high (not virtualized, page scrolls)");
    }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject => FindAll<T>(root).FirstOrDefault();

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is T match)
                yield return match;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(current, i));
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BinBack.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("BinBack.sln not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The pages of the main window over fake data (the same view-model wiring as App.ConfigureServices).</summary>
    private sealed class Pages : INavigationViewPageProvider
    {
        private readonly Log _log = new();

        public Pages()
        {
            var source = new FakeProgramSource { Snapshot = new ProgramSnapshot(User(), SamplePrograms()) };
            var actions = new NoActions();
            ProgramsVm = new ProgramsViewModel(source, new SampleIcons(), actions, new SampleDetails(), new NoShell(),
                ProgramListMode.All);
            StoreVm = new ProgramsViewModel(source, new SampleIcons(), actions, new SampleDetails(), new NoShell(),
                ProgramListMode.StoreOnly);
            Programs = new ProgramsPage(ProgramsVm);
            Store = new StoreAppsPage(StoreVm);

            var leftovers = new LeftoversViewModel(new FakeBackup(), new FakeRemoval(), new FakeDialogs(), new FakeNavigator(),
                _log.Instance);
            _ = leftovers.ReviewAsync(new LeftoverReviewRequest("Contoso Studio", SampleLeftovers(), User(), false));
            Leftovers = new LeftoversPage(leftovers);

            var history = new FakeBackupHistory();
            var now = history.Now;
            history.Sets.Add(FakeBackupHistory.Set("Contoso Studio", now.AddHours(-2), new BackupItem
            {
                Kind = LeftoverKind.Directory, Path = @"C:\Program Files\Contoso\Studio", ReasonKey = "scan.test", BackedUp = true,
                Files = [new BackupFileEntry { Path = @"C:\Program Files\Contoso\Studio\a.dll", Length = 5_400_000, BackedUp = true }],
            }));
            history.Sets.Add(FakeBackupHistory.Set("Ein sehr langer Programmname, der in der Spalte abgeschnitten werden muss",
                now.AddDays(-3), new BackupItem { Kind = LeftoverKind.RegistryKey, Path = @"HKLM\SOFTWARE\Long", ReasonKey = "scan.test", BackedUp = true }));
            history.Sets.Add(FakeBackupHistory.Set("Altes Tool", now.AddDays(-45)));
            History = new HistoryPage(new HistoryViewModel(new AppStatus(), history, new FakeDialogs(), _log.Instance));

            Settings = new SettingsPage(new SettingsViewModel(new FakeSettingsStore(), new FakeDialogs(), _log.Instance,
                @"C:\ProgramData\BinBack\Backups", @"C:\ProgramData\BinBack\Logs"));
        }

        public ProgramsViewModel ProgramsVm { get; }

        public ProgramsViewModel StoreVm { get; }

        public ProgramsPage Programs { get; }

        public StoreAppsPage Store { get; }

        public LeftoversPage Leftovers { get; }

        public HistoryPage History { get; }

        public SettingsPage Settings { get; }

        public object? GetPage(Type pageType) =>
            pageType == typeof(ProgramsPage) ? Programs
            : pageType == typeof(StoreAppsPage) ? Store
            : pageType == typeof(LeftoversPage) ? Leftovers
            : pageType == typeof(HistoryPage) ? History
            : pageType == typeof(SettingsPage) ? Settings
            : null;
    }

    private static InstalledProgram[] SamplePrograms()
    {
        var list = new List<InstalledProgram>
        {
            Sample("Contoso Studio", "Contoso Ltd.", "12.4.0.1", ProgramKind.Msi, size: 1_250_000,
                productCode: "{6F1B2C3D-0000-4E5F-8A9B-0123456789AB}", location: @"C:\Program Files\Contoso\Studio"),
            Sample("Ein außergewöhnlich langer Programmname mit Zusatz (x64) – Enterprise Edition 2026 Update 3",
                "Hersteller mit sehr langem Firmennamen GmbH & Co. KG", "26100.171.280.0"), // longest real-world version format (Windows packages)
            Sample("Altes Tool", "Foo GmbH", "0.9", broken: true),
            Sample("Per-User Helper", "Fabrikam", "3.1", scope: ProgramScope.User),
            Sample("Adobe Acrobat Reader", "Adobe Inc.", "25.1.0.0", ProgramKind.Store, ProgramScope.User),
            Sample("Paint 3D", "Microsoft Corporation", "6.2.0.0", ProgramKind.Store, ProgramScope.User),
        };
        for (var i = 1; i <= 40; i++)
            list.Add(Sample($"Programm {i:00}", i % 3 == 0 ? "Northwind Traders" : "Tailspin Toys", $"1.{i}.0",
                i % 4 == 0 ? ProgramKind.Msi : ProgramKind.Exe, size: i * 4_321, icon: i % 2 == 0));
        return [.. list];
    }

    private static InstalledProgram Sample(string name, string publisher, string version, ProgramKind kind = ProgramKind.Exe,
        ProgramScope scope = ProgramScope.Machine, bool broken = false, long? size = null, string? productCode = null,
        string? location = null, bool icon = true) =>
        new(Id: $"{kind}|{name}", DisplayName: name, Publisher: publisher, Version: version, Kind: kind, Scope: scope,
            Arch: name.Length % 2 == 0 ? RegArch.X64 : RegArch.X86, InstallLocation: location,
            UninstallString: kind == ProgramKind.Store ? null : $@"C:\Program Files\{name}\uninst.exe",
            QuietUninstallString: null, DisplayIcon: icon ? name : null, EstimatedSizeKb: size,
            InstallDate: new DateOnly(2025, 3, 14), ProductCode: productCode,
            RegistryKeyPath: kind == ProgramKind.Store ? "" : $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{name}",
            IsSystemComponent: false, HasParent: false, BundleProviderKey: null,
            PackageFullName: kind == ProgramKind.Store ? $"{name.Replace(' ', '.')}_1.0.0.0_x64__8wekyb3d8bbwe" : null,
            PackageFamilyName: kind == ProgramKind.Store ? $"{name.Replace(' ', '.')}_8wekyb3d8bbwe" : null)
        {
            IsBroken = broken,
        };

    private static Leftover[] SampleLeftovers() =>
    [
        new(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Contoso\Studio", null, Confidence.Safe, ScanReasonKeys.ExactNameKey),
        new(LeftoverKind.RegistryValue, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "ContosoTray", Confidence.Likely,
            ScanReasonKeys.RunValue),
        new(LeftoverKind.Directory, @"C:\Program Files\Contoso\Studio", null, Confidence.Safe, ScanReasonKeys.InInstallFolder,
            48_000_000),
        new(LeftoverKind.Directory, @"C:\ProgramData\Contoso", null, Confidence.Unsafe, ScanReasonKeys.PublisherOnly, 1_200),
        new(LeftoverKind.File, @"C:\Program Files\Contoso\Studio\locked.dll", null, Confidence.Safe,
            ScanReasonKeys.InInstallFolder, 4096, Locked: true),
        new(LeftoverKind.Service, @"HKLM\SYSTEM\CurrentControlSet\Services\ContosoUpdate", null, Confidence.Likely,
            ScanReasonKeys.Service),
        new(LeftoverKind.InfoOnly, @"HKLM\SYSTEM\CurrentControlSet\Services\contosodrv", null, Confidence.Unsafe,
            ScanReasonKeys.ServiceDriverInfo),
    ];

    private sealed class SampleIcons : IIconProvider
    {
        public ImageSource? Load(string? displayIcon)
        {
            if (displayIcon is null)
                return null;
            var hue = (byte)(Math.Abs(displayIcon.GetHashCode(StringComparison.Ordinal)) % 200 + 30);
            var brush = new SolidColorBrush(Color.FromRgb(hue, (byte)(230 - hue), 200));
            var drawing = new GeometryDrawing(brush, null, new RectangleGeometry(new Rect(0, 0, 16, 16), 3, 3));
            var image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }
    }

    private sealed class SampleDetails : IProgramDetailsSource
    {
        public IReadOnlyList<DetailValue> Load(InstalledProgram program) =>
        [
            new("DisplayName", "REG_SZ", program.DisplayName),
            new("DisplayVersion", "REG_SZ", program.Version ?? ""),
            new("Publisher", "REG_SZ", program.Publisher ?? ""),
            new("EstimatedSize", "REG_DWORD", "1250000"),
            new("UninstallString", "REG_SZ", program.UninstallString ?? ""),
            new("WindowsInstaller", "REG_DWORD", "1"),
        ];
    }

    private sealed class NoShell : IShellLauncher
    {
        public string? ResolveOpenableFolder(string? installLocation) => installLocation;

        public void OpenFolder(string folder)
        {
        }

        public void OpenRegistryKey(string regeditKeyPath)
        {
        }
    }

    private sealed class NoActions : IProgramActions
    {
        public string? UnavailableReason => null;

        public Task<bool> UninstallAsync(ProgramRow row) => Task.FromResult(false);

        public Task<bool> ForceRemoveAsync(ProgramRow row) => Task.FromResult(false);
    }
}
