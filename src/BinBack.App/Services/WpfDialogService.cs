using System.Windows;
using System.Windows.Controls;
using BinBack.App.Resources;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace BinBack.App.Services;

/// <summary>
/// <see cref="IDialogService"/> with WPF-UI <see cref="ContentDialog"/>s in the main window's
/// <see cref="ContentDialogHost"/> (spec §7.6). Call on the UI thread. Only one dialog is shown at a time: a new dialog
/// first waits until a closing progress dialog is gone.
/// </summary>
public sealed class WpfDialogService : IDialogService
{
    private const double TextWidth = 460;

    private ContentDialogHost? _host;
    private Task _busyClosed = Task.CompletedTask;

    /// <summary>Set once by the main window.</summary>
    public void SetHost(ContentDialogHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    public async Task<DialogAnswer> ConfirmAsync(DialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _busyClosed;

        var panel = new StackPanel();
        panel.Children.Add(Text(request.Message));
        CheckBox? option = null;
        if (request.OptionText is not null)
        {
            option = new CheckBox { Content = request.OptionText, IsChecked = request.OptionDefault, Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(option);
        }

        var dialog = NewDialog(request.Title, panel);
        dialog.PrimaryButtonText = request.PrimaryText;
        dialog.CloseButtonText = request.CloseText;
        dialog.DefaultButton = ContentDialogButton.Close; // destructive steps are never the default
        var result = await dialog.ShowAsync();
        return new DialogAnswer(result == ContentDialogResult.Primary, option?.IsChecked == true);
    }

    public async Task ShowMessageAsync(DialogKind kind, string title, string message)
    {
        await _busyClosed;
        var dialog = NewDialog(title, Text(message));
        dialog.CloseButtonText = Strings.Ok;
        await dialog.ShowAsync();
    }

    public async Task<IReadOnlyList<int>> SelectAsync(DialogRequest request, IReadOnlyList<SelectableOption> options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        await _busyClosed;

        var panel = new StackPanel();
        panel.Children.Add(Text(request.Message));
        var boxes = options
            .Select(o => new CheckBox { Content = o.Label, IsChecked = o.IsSelected, Margin = new Thickness(0, 8, 0, 0) })
            .ToList();
        foreach (var box in boxes)
            panel.Children.Add(box);

        var dialog = NewDialog(request.Title, new ScrollViewer { Content = panel, MaxHeight = 360 });
        dialog.PrimaryButtonText = request.PrimaryText;
        dialog.CloseButtonText = request.CloseText;
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return [];
        return boxes.Select((b, i) => (b, i)).Where(x => x.b.IsChecked == true).Select(x => x.i).ToList();
    }

    public IBusyIndicator ShowBusy(string title, string message, string? stopText = null, Action? onStop = null)
    {
        var status = Text(message);
        var panel = new StackPanel();
        panel.Children.Add(new ProgressRing { IsIndeterminate = true, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(status);

        var dialog = NewDialog(title, panel);
        if (stopText is not null)
            dialog.CloseButtonText = stopText;
        else
            dialog.IsFooterVisible = false;

        var busy = new BusyDialog(dialog, status);
        var previous = _busyClosed;
        _busyClosed = busy.ShowAsync(previous, onStop);
        return busy;
    }

    private ContentDialog NewDialog(string title, object content)
    {
        var host = _host ?? throw new InvalidOperationException("The dialog host has not been set.");
        return new ContentDialog(host) { Title = title, Content = content, DialogMaxWidth = 560 };
    }

    private static TextBlock Text(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = TextWidth };

    /// <summary>A progress dialog; closed by <see cref="Dispose"/> or (if it has one) by its stop button.</summary>
    private sealed class BusyDialog(ContentDialog dialog, TextBlock status) : IBusyIndicator
    {
        private bool _closedByCode;

        public async Task ShowAsync(Task previous, Action? onStop)
        {
            await previous;
            if (_closedByCode)
                return;
            dialog.Loaded += (_, _) =>
            {
                if (_closedByCode)
                    dialog.Hide(ContentDialogResult.None); // disposed before it was shown
            };
            await dialog.ShowAsync();
            if (!_closedByCode)
                onStop?.Invoke(); // the stop button (or Esc) closed it
        }

        public void Report(string text)
        {
            if (status.Dispatcher.CheckAccess())
                status.Text = text;
            else
                status.Dispatcher.BeginInvoke(() => status.Text = text);
        }

        public void Dispose()
        {
            if (_closedByCode)
                return;
            _closedByCode = true;
            if (dialog.IsLoaded)
                dialog.Hide(ContentDialogResult.None);
        }
    }
}
