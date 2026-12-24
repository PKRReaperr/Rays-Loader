using Microsoft.UI.Dispatching;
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
    private readonly DownloadTask _task;
    private readonly DispatcherQueueTimer _refreshTimer;
    private long _shownRevision = -1;

    public LogDialog(DownloadTask task)
    {
        InitializeComponent();
        _task = task;
        DataContext = task;
        Title = "Live terminal";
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

    private void Copy_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var package = new DataPackage();
        package.SetText(_task.LogText);
        Clipboard.SetContent(package);
        args.Cancel = true;
    }

    private async void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var picker = new FileSavePicker { SuggestedFileName = "RaysLoader-download.log" };
        picker.FileTypeChoices.Add("Log file", [".log"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        if (await picker.PickSaveFileAsync() is { } file) await FileIO.WriteTextAsync(file, _task.LogText);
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
