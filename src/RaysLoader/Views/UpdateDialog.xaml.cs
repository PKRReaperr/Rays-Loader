using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using RaysLoader.Services;
using RaysLoader.ViewModels;

namespace RaysLoader.Views;

/// <summary>
/// The one window for an app update, from the check to the installation. The view model keeps
/// the update when the window closes.
/// </summary>
public sealed partial class UpdateDialog : ContentDialog
{
    // The dialog adds 24 on each side and 80 for the buttons, which makes it 640 by 680.
    private const double PreferredContentWidth = 592;
    private const double PreferredContentHeight = 552;
    private const double MinimumContentWidth = 320;
    private const double MinimumContentHeight = 320;
    private readonly UpdateDialogViewModel _viewModel;
    private AppUpdate? _shownNotes;
    private XamlRoot? _observedXamlRoot;
    private bool _closed;

    public UpdateDialog(UpdateDialogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        Logo.Source = new BitmapImage(new Uri(AppIdentity.LogoUri));
        CurrentVersionText.Text = viewModel.CurrentVersionText;
        ChannelText.Text = viewModel.ChannelName;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Refresh();
    }

    /// <summary>The user chose to install. The installation starts once this dialog is closed, because it can ask about downloads.</summary>
    public bool InstallRequested { get; private set; }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Every other property follows from these.
        if (args.PropertyName is nameof(UpdateDialogViewModel.State) or nameof(UpdateDialogViewModel.Update)) Refresh();
        else if (args.PropertyName is nameof(UpdateDialogViewModel.Progress)) RefreshProgress();
    }

    private void Refresh()
    {
        // The buttons keep their texts while the dialog closes.
        if (_closed) return;
        var state = _viewModel.State;
        TitleText.Text = _viewModel.Title;
        MessageText.Text = _viewModel.Message;
        PrimaryButtonText = _viewModel.PrimaryButtonText;
        CloseButtonText = _viewModel.CloseButtonText;

        AvailableVersionText.Text = _viewModel.AvailableVersionText;
        SizeText.Text = _viewModel.SizeText;
        VersionPanel.Visibility = NotesPanel.Visibility = VisibleWhen(_viewModel.ShowsUpdate);
        if (_viewModel.ShowsUpdate && _viewModel.Update is { } update && _shownNotes != update)
        {
            _shownNotes = update;
            ReleaseLink.NavigateUri = update.ReleasePage;
            ReleaseNotesView.Fill(NotesContent, _viewModel.ReleaseNotes);
            NotesScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }

        var failed = state is UpdateDialogState.Failed;
        ActivityPanel.Visibility = VisibleWhen(_viewModel.IsBusy || failed);
        ActivityProgress.Visibility = VisibleWhen(_viewModel.IsBusy);
        ActivityProgress.IsIndeterminate = state is UpdateDialogState.Checking or UpdateDialogState.Verifying;
        ProgressText.Visibility = VisibleWhen(state is UpdateDialogState.Downloading);
        ErrorBar.Message = _viewModel.ErrorMessage;
        ErrorBar.IsOpen = failed;
        ErrorBar.Visibility = VisibleWhen(failed);
        RefreshProgress();
        UpdateResponsiveSize();
        // The button that had the focus can be gone.
        FocusNotes();
    }

    private void RefreshProgress()
    {
        ActivityProgress.Value = _viewModel.Progress;
        ProgressText.Text = _viewModel.ProgressText;
    }

    private void FocusNotes()
    {
        if (ContentPanel.IsLoaded && _viewModel.ShowsUpdate) NotesScrollViewer.Focus(FocusState.Programmatic);
    }

    private void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args) => FocusNotes();

    private async void PrimaryButton_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_viewModel.State is UpdateDialogState.Ready)
        {
            InstallRequested = true;
            return;
        }

        args.Cancel = true;
        if (_viewModel.State is UpdateDialogState.Failed) await _viewModel.RetryAsync();
        else await _viewModel.DownloadAsync();
    }

    // Reached by the close button and by Escape.
    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (InstallRequested) return;
        // Cancelling a download goes back to the update. Cancelling a check has nothing to go back to.
        args.Cancel = _viewModel.State is UpdateDialogState.Downloading or UpdateDialogState.Verifying;
        _closed = !args.Cancel;
        _viewModel.Dismiss();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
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

    /// <summary>A set size with release notes, which take the room that is left. Without them the dialog is only as high as its text.</summary>
    private void UpdateResponsiveSize()
    {
        if (XamlRoot is null) return;
        var viewport = XamlRoot.Size;
        // Leaves room for the padding, the buttons and a margin to the window edge.
        ContentPanel.Width = Math.Clamp(viewport.Width - 96, MinimumContentWidth, PreferredContentWidth);
        ContentPanel.Height = _viewModel.ShowsUpdate
            ? Math.Clamp(viewport.Height - 176, MinimumContentHeight, PreferredContentHeight)
            : double.NaN;
    }

    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
