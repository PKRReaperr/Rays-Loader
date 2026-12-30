using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using RaysLoader.Services;

namespace RaysLoader.Views;

/// <summary>Shows the highlights that come with the app. See <see cref="WhatsNew"/> for when.</summary>
public sealed partial class WhatsNewDialog : ContentDialog
{
    // The same size as the update window with its release notes.
    private const double PreferredContentWidth = 592;
    private const double PreferredContentHeight = 552;
    private const double MinimumContentSize = 320;
    private XamlRoot? _observedXamlRoot;

    public WhatsNewDialog()
    {
        InitializeComponent();
        Logo.Source = new BitmapImage(new Uri(AppIdentity.LogoUri));
        TitleText.Text = $"What's new in {AppIdentity.DisplayName} {WhatsNew.Version}";
        ReleaseNotesView.Fill(NotesContent, WhatsNew.Highlights);
    }

    private void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args) => NotesScrollViewer.Focus(FocusState.Programmatic);

    private void ContentPanel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
        _observedXamlRoot = XamlRoot;
        if (_observedXamlRoot is not null) _observedXamlRoot.Changed += XamlRoot_Changed;
        UpdateResponsiveSize();
    }

    private void ContentPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
        _observedXamlRoot = null;
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateResponsiveSize();

    private void UpdateResponsiveSize()
    {
        if (XamlRoot is null) return;
        // Leaves room for the padding, the button and a margin to the window edge.
        ContentPanel.Width = Math.Clamp(XamlRoot.Size.Width - 96, MinimumContentSize, PreferredContentWidth);
        ContentPanel.Height = Math.Clamp(XamlRoot.Size.Height - 176, MinimumContentSize, PreferredContentHeight);
    }
}
