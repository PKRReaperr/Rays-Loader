using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RaysLoader.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace RaysLoader.Views;

public sealed partial class LogDialog : ContentDialog
{
    // Often enough to feel live, without showing the whole log again for every line.
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);
    private const double PreferredContentWidth = 900;
    private const double MinimumContentWidth = 520;
    private const double PreferredContentHeight = 560;
    private const double MinimumContentHeight = 220;
    private readonly DownloadTask _task;
    private readonly DispatcherQueueTimer _refreshTimer;
    private long _shownRevision = -1;
    private XamlRoot? _observedXamlRoot;

    public LogDialog(DownloadTask task)
    {
        InitializeComponent();
        _task = task;
        DataContext = task;
        Title = "Download log";
        // The timer runs only while the dialog is open. It keeps running after the download
        // ends, so the last lines always appear.
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = RefreshInterval;
        _refreshTimer.Tick += (_, _) => RefreshLog();
        Opened += (_, _) =>
        {
            RefreshLog();
            _refreshTimer.Start();
        };
        Closed += (_, _) => _refreshTimer.Stop();
    }

    private void ContentPanel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot != XamlRoot)
        {
            if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
            _observedXamlRoot = XamlRoot;
            if (_observedXamlRoot is not null) _observedXamlRoot.Changed += XamlRoot_Changed;
        }
        UpdateResponsiveSize();
    }

    private void ContentPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
        _observedXamlRoot = null;
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateResponsiveSize();

    // A set size keeps the dialog still while lines arrive, and inside a small window.
    private void UpdateResponsiveSize()
    {
        if (XamlRoot is null) return;
        var viewport = XamlRoot.Size;
        // Leaves room for the dialog's title, buttons and padding, and a margin to the window edge.
        ContentPanel.Width = Math.Clamp(viewport.Width - 140, MinimumContentWidth, PreferredContentWidth);
        ContentPanel.Height = Math.Clamp(viewport.Height - 230, MinimumContentHeight, PreferredContentHeight);
    }

    private void Copy_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        ProblemInfoBar.IsOpen = false;
        try
        {
            var package = new DataPackage();
            package.SetText(_task.LogText);
            Clipboard.SetContent(package);
        }
        catch (Exception exception)
        {
            // Another program can hold the clipboard.
            ShowProblem("The log was not copied", exception);
        }
    }

    private async void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        ProblemInfoBar.IsOpen = false;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "RaysLoader-download.log" };
            picker.FileTypeChoices.Add("Log file", [".log"]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            if (await picker.PickSaveFileAsync() is { } file) await FileIO.WriteTextAsync(file, _task.LogText);
        }
        catch (Exception exception)
        {
            // Nothing awaits this handler, so an error that leaves it closes the app and ends every download.
            ShowProblem("The log was not saved", exception);
        }
    }

    private void ShowProblem(string title, Exception exception)
    {
        ProblemInfoBar.Title = title;
        ProblemInfoBar.Message = exception.Message.Trim();
        ProblemInfoBar.IsOpen = true;
    }

    private void RefreshLog()
    {
        if (!_task.TryReadLog(ref _shownRevision, out var text)) return;
        var (start, length) = (LogTextBox.SelectionStart, LogTextBox.SelectionLength);
        LogTextBox.Text = text;
        if (FollowOutputCheck.IsChecked is true) LogTextBox.Select(LogTextBox.Text.Length, 0);
        else LogTextBox.Select(Math.Min(start, LogTextBox.Text.Length), Math.Min(length, LogTextBox.Text.Length - Math.Min(start, LogTextBox.Text.Length)));
    }
}
