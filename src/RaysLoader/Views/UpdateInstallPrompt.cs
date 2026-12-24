using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RaysLoader.Services;
using RaysLoader.Theming;

namespace RaysLoader.Views;

/// <summary>Asks how to install an app update while downloads are unfinished.</summary>
public static class UpdateInstallPrompt
{
    public static async Task<UpdateInstallChoice> ShowAsync(XamlRoot xamlRoot, int unfinishedDownloads)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Downloads are not finished",
            Content = new TextBlock
            {
                Text = unfinishedDownloads == 1
                    ? $"{AppIdentity.DisplayName} has to close to install the update, and 1 download is not finished. The update can wait for it, or stop it and install now."
                    : $"{AppIdentity.DisplayName} has to close to install the update, and {unfinishedDownloads} downloads are not finished. The update can wait for them, or stop them and install now.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Install after downloads finish",
            SecondaryButtonText = "Stop downloads and install now",
            CloseButtonText = "Cancel installation",
            DefaultButton = ContentDialogButton.Primary,
        };
        // Leaves room for the full button texts.
        dialog.Resources["ContentDialogMinWidth"] = 760d;
        dialog.Resources["ContentDialogMaxWidth"] = 760d;
        try
        {
            return await dialog.ShowThemedAsync() switch
            {
                ContentDialogResult.Primary => UpdateInstallChoice.AfterDownloads,
                ContentDialogResult.Secondary => UpdateInstallChoice.StopDownloads,
                _ => UpdateInstallChoice.Cancel,
            };
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
            // Another dialog is already open, so nothing was chosen.
            return UpdateInstallChoice.Cancel;
        }
    }
}
