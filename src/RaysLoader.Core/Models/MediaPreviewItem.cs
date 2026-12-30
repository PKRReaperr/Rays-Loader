using CommunityToolkit.Mvvm.ComponentModel;

namespace RaysLoader.Models;

public enum MediaPreviewState
{
    Loading,
    Ready,
    Failed,
}

public sealed partial class MediaPreviewItem(string url) : ObservableObject
{
    public string Url { get; } = url;
    [ObservableProperty] private string title = "Reading media details...";
    [ObservableProperty] private string thumbnailUrl = string.Empty;
    /// <summary>Set instead of <see cref="ThumbnailUrl"/> when the app loaded and checked the preview itself.</summary>
    [ObservableProperty] private byte[]? thumbnailImage;
    [ObservableProperty] private string source = "Connecting to source";
    [ObservableProperty] private string message = string.Empty;
    [ObservableProperty] private MediaPreviewState state = MediaPreviewState.Loading;

    /// <summary>Empty when the link is not a playlist.</summary>
    public string PlaylistTitle { get; set; } = string.Empty;

    public bool IsLoading => State is MediaPreviewState.Loading;
    public bool IsReady => State is MediaPreviewState.Ready;
    public bool HasFailed => State is MediaPreviewState.Failed;

    partial void OnStateChanged(MediaPreviewState value)
    {
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(HasFailed));
    }
}
