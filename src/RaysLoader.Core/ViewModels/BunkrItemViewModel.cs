using CommunityToolkit.Mvvm.ComponentModel;
using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.ViewModels;

/// <summary>One file of a listing, as a tile. The picker owns whether it is selected.</summary>
public sealed partial class BunkrItemViewModel : ObservableObject
{
    private readonly BunkrPickerViewModel _picker;
    private readonly string? _safeName;
    private CancellationTokenSource? _loading;
    private bool _hasNoPreview;

    /// <summary>The preview, while the tile is on screen and once it was loaded.</summary>
    [ObservableProperty] private byte[]? image;

    internal BunkrItemViewModel(BunkrMediaItem item, BunkrPickerViewModel picker)
    {
        Item = item;
        Identity = BunkrFileIdentity.Of(item);
        _picker = picker;
        // The download refuses a name that does not fit the kind of file, so it is not offered here either.
        _safeName = item is { IsEligible: true, Page: not null } && Identity.IsUsable ? BunkrFileName.Create(item.DisplayName, item.Kind) : null;
    }

    public BunkrMediaItem Item { get; }
    internal BunkrFileIdentity Identity { get; }
    public bool CanSelect => _safeName is not null;
    public string Title => _safeName ?? Item.DisplayName;

    public string KindLabel => Item.Kind switch
    {
        BunkrMediaKind.Video => "Video",
        BunkrMediaKind.Image => "Image",
        _ => "Other file",
    };

    /// <summary>Why the file cannot be selected, or an empty text.</summary>
    public string Problem => CanSelect ? string.Empty : Item.SkipReason switch
    {
        BunkrSkipReason.MissingIdentity => "Bunkr gave no usable file ID",
        BunkrSkipReason.AmbiguousIdentity => "Its file ID is not unique",
        BunkrSkipReason.MissingPage => "No page in the listing",
        BunkrSkipReason.UnsupportedType => "Not a video or image",
        BunkrSkipReason.Unavailable => "Not available",
        _ => "Its name does not fit its type",
    };

    public string Detail => string.Join("  /  ", new[]
    {
        Item.Extension.Length > 0 ? Item.Extension.ToUpperInvariant() : KindLabel.ToUpperInvariant(),
        Item.SizeBytes is { } size ? ByteSize.Format(size) : "Unknown size",
    });

    /// <summary>Empty when the listing gave no duration.</summary>
    public string DurationText => Item.Duration is { } duration
        ? duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}:{duration:mm\\:ss}" : duration.ToString("m\\:ss")
        : string.Empty;

    /// <summary>Everything that the tile shows, for a screen reader.</summary>
    public string AccessibleName => string.Join(", ", new[]
    {
        Title, KindLabel, Item.SizeBytes is { } size ? ByteSize.Format(size) : "unknown size", DurationText,
        !CanSelect ? $"cannot be selected: {Problem}" : IsSelected ? "selected" : "not selected",
    }.Where(part => part.Length > 0));

    public bool IsSelected
    {
        get => _picker.IsSelected(this);
        set => _picker.SetSelected(this, value);
    }

    /// <summary>Starts to load the preview. Call it only while the tile is on screen.</summary>
    public async Task LoadPreviewAsync()
    {
        if (Image is not null || _hasNoPreview || _loading is not null || Item.Thumbnail is null || _picker.Previews is not { } previews) return;
        using var loading = new CancellationTokenSource();
        _loading = loading;
        try
        {
            var loaded = await previews.LoadAsync(Item, loading.Token);
            // The tile may have left the screen, and even come back, in the meantime.
            if (!ReferenceEquals(_loading, loading)) return;
            Image = loaded;
            _hasNoPreview = loaded is null;
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_loading, loading)) _loading = null;
        }
    }

    /// <summary>Call it when the tile leaves the screen. The preview service may still keep the image.</summary>
    public void ReleasePreview()
    {
        var loading = _loading;
        _loading = null;
        Image = null;
        loading?.Cancel();
    }

    internal BunkrOriginalFile CreateOriginal() => new()
    {
        Page = Item.Page!,
        Uuid = Item.Uuid,
        ProviderId = Item.ProviderId,
        Name = _safeName!,
        Kind = Item.Kind,
        SizeBytes = Item.SizeBytes,
    };

    internal void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(IsSelected));
        OnPropertyChanged(nameof(AccessibleName));
    }
}
