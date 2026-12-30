using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RaysLoader.Theming;
using RaysLoader.Models;
using RaysLoader.ViewModels;

namespace RaysLoader.Views;

public sealed partial class SupportedSitesPage : Page
{
    public SupportedSitesPage(SupportedSitesViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        Loaded += SupportedSitesPage_Loaded;
    }

    public SupportedSitesViewModel ViewModel { get; }

    private async void SupportedSitesPage_Loaded(object sender, RoutedEventArgs e) => await ViewModel.LoadAsync();

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ContentPanel.Padding = new Thickness(AdaptiveLayout.IsCompact(XamlRoot) ? 24 : 32);

    private async void KnownIssue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SupportedSite site } || XamlRoot is null)
        {
            return;
        }

        var sourceName = string.Equals(site.SiteName, site.ExtractorName, StringComparison.OrdinalIgnoreCase)
            ? site.ExtractorName
            : $"{site.ExtractorName} ({site.SiteName})";
        // A style resolves its brushes in the dialog's own theme. A brush read here would
        // come from the application's theme, which can differ.
        var resources = Application.Current.Resources;
        var details = new StackPanel { Spacing = 16, MaxWidth = 560 };
        details.Children.Add(new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Title = "Currently marked as broken",
            Message = "This status comes from the extractor list in your installed copy of yt-dlp.",
        });
        details.Children.Add(new TextBlock
        {
            Text = $"Source: {sourceName}\nInstalled yt-dlp: {ViewModel.YtDlpVersion}",
            Style = (Style)resources["RlBodyTextStyle"],
        });
        details.Children.Add(new TextBlock
        {
            Text = "yt-dlp's local extractor list does not include an issue number or first-discovered date. " +
                "Related issue reports are opened oldest-first so you can find the original report, creation date, updates, and discussion.",
            Style = (Style)resources["RlCaptionTextStyle"],
        });

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"{site.ExtractorName} issue details",
            Content = details,
            PrimaryButtonText = "View issue reports",
            SecondaryButtonText = "Open support listing",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
        };
        // Three buttons share the width, and the longest label does not fit in the stock maximum.
        dialog.Resources["ContentDialogMaxWidth"] = 620d;

        var result = await dialog.ShowThemedAsync();
        var destination = result switch
        {
            ContentDialogResult.Primary => SupportedSiteLinks.CreateIssueSearch(site),
            ContentDialogResult.Secondary => SupportedSiteLinks.OfficialSupportedSites,
            _ => null,
        };

        if (destination is not null)
        {
            await Windows.System.Launcher.LaunchUriAsync(destination);
        }
    }
}
