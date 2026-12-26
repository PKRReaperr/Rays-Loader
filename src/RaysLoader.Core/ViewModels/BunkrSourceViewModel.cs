using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.ViewModels;

public enum BunkrSourceState
{
    /// <summary>Recognized, but not inspected yet.</summary>
    Waiting,
    Loading,
    /// <summary>There is a listing. <see cref="BunkrSourceViewModel.IsPartial"/> says whether files are known to be missing.</summary>
    Ready,
    Empty,
    Failed,
    Cancelled,
    /// <summary>A link that claims to be from Bunkr but is not passed to any tool.</summary>
    Invalid,
    /// <summary>Quick download has put the album in the downloads list, which reads it. It is no longer part of the batch.</summary>
    Queued,
}

/// <summary>
/// One pasted Bunkr link in the Add download dialog, with its inspection and selection. It lives as
/// long as the link is in the text box, so editing another link does not lose the selection.
/// </summary>
public sealed partial class BunkrSourceViewModel : ObservableObject, IDisposable
{
    private readonly IBunkrInspectionService _inspections;
    private readonly IBunkrPreviewService _previews;
    private Inspection? _running;
    private bool _isOnScreen;
    private bool _disposed;
    private string? _queuedTitle;
    // Outlives a listing, so that reading the album again keeps what was selected.
    private BunkrSelection? _selected;

    [ObservableProperty] private BunkrSourceState state;
    [ObservableProperty] private bool isExpanded = true;
    [ObservableProperty] private BunkrPickerViewModel? picker;

    /// <summary>The user agreed to go on with a listing that is known to be incomplete.</summary>
    [ObservableProperty] private bool acceptsPartial;

    internal BunkrSourceViewModel(PastedLink link, IBunkrInspectionService inspections, IBunkrPreviewService previews)
    {
        Source = link.Bunkr.Source;
        LinkProblem = link.Bunkr.Problem;
        // The rest of an invalid link can contain a password.
        Address = Source is null ? link.Uri.Host : Source.Page.Host + Uri.UnescapeDataString(Source.Page.AbsolutePath);
        _inspections = inspections;
        _previews = previews;
        state = Source is null ? BunkrSourceState.Invalid : BunkrSourceState.Waiting;
    }

    /// <summary>Null for an invalid link.</summary>
    public BunkrSource? Source { get; }
    public BunkrLinkProblem LinkProblem { get; }
    public BunkrInspectionResult? Result { get; private set; }

    /// <summary>Raised when something changed that decides what can be queued.</summary>
    public event EventHandler? Changed;

    public bool IsAlbum => Source?.Kind is BunkrSourceKind.Album;
    public bool IsPending => State is BunkrSourceState.Waiting or BunkrSourceState.Loading;
    public bool IsReady => State is BunkrSourceState.Ready;
    public bool IsQueued => State is BunkrSourceState.Queued;
    public bool IsPartial => IsReady && Result?.Status is BunkrListingStatus.Partial;

    /// <summary>The link gave nothing, and has to be retried or removed before the batch can be queued.</summary>
    public bool HasFailed => State is BunkrSourceState.Failed or BunkrSourceState.Cancelled or BunkrSourceState.Invalid;
    public bool NeedsConsent => IsPartial && !AcceptsPartial;

    /// <summary>Whether this link lets the batch be queued. A partial album only matters once something in it is selected.</summary>
    internal bool AllowsBatch => !IsPending && !HasFailed && (!NeedsConsent || SelectedItems.Count == 0);

    internal IReadOnlyList<BunkrItemViewModel> SelectedItems => IsReady && Picker is { } files ? files.SelectedItems.ToArray() : [];

    /// <summary>The downloads list reads the album, so there is no need to wait for it here, or to agree to missing files.</summary>
    public bool CanQuickDownload => IsAlbum && (IsPending || (IsReady && Picker is { EligibleItems.Count: > 0 }));
    public bool CanChooseFiles => IsAlbum && IsReady;
    public bool CanCancel => State is BunkrSourceState.Loading;
    public bool CanRetry => Source is not null && !IsPending && !IsQueued;
    public string RetryText => HasFailed || IsPartial ? "RETRY" : "REFRESH";

    /// <summary>The one file of a file link, shown as a row.</summary>
    public BunkrItemViewModel? File => !IsAlbum && IsReady ? Picker?.Items.FirstOrDefault() : null;
    public bool HasFile => File is not null;
    public bool ShowsLoading => IsPending;
    public bool ShowsProblem => HasFailed;

    public string Title => Source is null ? "Unsupported Bunkr link"
        : !IsAlbum ? File?.Title ?? "Bunkr file"
        : _queuedTitle is { } queued ? queued
        : Result?.Album?.Title is { Length: > 0 } title ? title
        : "Bunkr album";

    /// <summary>Tells links apart before anything else is known about them. Only the host of an invalid link.</summary>
    public string Address { get; }

    public string KindText => Source is null ? "BUNKR" : IsAlbum ? "BUNKR ALBUM" : "BUNKR FILE";

    /// <summary>Counts of what was listed. It never says that this is everything in the album.</summary>
    public string Summary
    {
        get
        {
            if (!IsReady || Picker is not { } files) return string.Empty;
            var parts = new List<string> { $"{BunkrPickerViewModel.Count(files.EligibleItems.Count, "file")} available" };
            if (files.SkippedCount > 0) parts.Add($"{files.SkippedCount} skipped");
            if (files.EligibleItems.Count > 0) parts.Add(BunkrPickerViewModel.SizeSummary(files.EligibleItems));
            if (IsAlbum) parts.Add($"{files.SelectedCount} selected");
            return string.Join("  /  ", parts);
        }
    }

    public string Message => State switch
    {
        BunkrSourceState.Waiting => "Waiting to read this link.",
        BunkrSourceState.Loading => "Reading the file list. A large album takes minutes, and a Bunkr download that is running has to finish first.",
        BunkrSourceState.Queued => "Added to the downloads list. Its files start there as soon as the album has been read.",
        BunkrSourceState.Cancelled => "Reading this link was cancelled.",
        BunkrSourceState.Invalid => LinkProblem switch
        {
            BunkrLinkProblem.Host => "This address looks like Bunkr but is not one of its known sites, so it was not opened.",
            BunkrLinkProblem.Credentials => "This link contains a user name or password, so it was not opened. Use the plain link.",
            BunkrLinkProblem.Port => "This link names a port, so it was not opened. Use the plain link.",
            _ => "Only links to one Bunkr album or file are supported.",
        },
        _ when Result is { } result => result.Message + result.MissingText + IdentityText(result) + result.RetryAfterText,
        _ => string.Empty,
    };

    public string QuickText => Picker is { } files && IsReady
        ? $"QUICK DOWNLOAD {(IsPartial ? "LISTED FILES" : "ALBUM")} ({files.EligibleItems.Count})"
        : "QUICK DOWNLOAD ALBUM";

    /// <summary>
    /// Reads the listing. A call while one is running joins it. Without <paramref name="refresh"/>
    /// nothing happens once there is an answer, whatever it is.
    /// </summary>
    internal Task InspectAsync(bool refresh)
    {
        if (_disposed || Source is null || IsQueued) return Task.CompletedTask;
        if (_running is { } running) return running.Task;
        var isFirst = State is BunkrSourceState.Waiting;
        if (!isFirst && !refresh) return Task.CompletedTask;

        var inspection = _running = new Inspection();
        SetListing(null);
        AcceptsPartial = false;
        State = BunkrSourceState.Loading;
        return inspection.Task = RunAsync(inspection, Source, refresh && !isFirst);
    }

    /// <summary>Stops reading because the user asked for it.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (_running is not null) Stop(BunkrSourceState.Cancelled);
    }

    /// <summary>Reads this link again, asking the site and not the kept listing.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetryAsync() => InspectAsync(refresh: true);

    [RelayCommand]
    private void AcceptPartial()
    {
        if (NeedsConsent) AcceptsPartial = true;
    }

    /// <summary>Forgets the listing because it was read under other conditions, such as another proxy.</summary>
    internal void Invalidate()
    {
        if (_disposed || Source is null || IsQueued || State is BunkrSourceState.Waiting) return;
        Stop(BunkrSourceState.Waiting);
    }

    /// <summary>
    /// Lets the downloads list go on with an inspection that is running. Call it before the album
    /// is added there, and <see cref="MarkQueued"/> afterwards.
    /// </summary>
    internal void HandOver()
    {
        if (_running is not null) _inspections.HandOver(Source!);
    }

    internal void MarkQueued()
    {
        // The listing with the title is not kept.
        _queuedTitle = Title;
        Stop(BunkrSourceState.Queued);
    }

    /// <summary>Call it when the row comes on screen. A single file then shows its preview.</summary>
    public void Show()
    {
        _isOnScreen = true;
        _ = File?.LoadPreviewAsync();
    }

    public void Hide()
    {
        _isOnScreen = false;
        File?.ReleasePreview();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var running = _running;
        _running = null;
        Picker?.Dispose();
        running?.Cancellation.Cancel();
    }

    private async Task RunAsync(Inspection inspection, BunkrSource source, bool refresh)
    {
        BunkrInspectionResult result;
        using (inspection.Cancellation)
        {
            try
            {
                result = await _inspections.InspectAsync(source, refresh, inspection.Cancellation.Token);
            }
            catch (OperationCanceledException) when (inspection.Cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Dropped, because its text can contain a path or the link.
                result = BunkrInspectionResult.Failed(source, BunkrInspectionProblem.ToolError);
            }

            // Late, because the link was removed, cancelled or read again in the meantime.
            if (!ReferenceEquals(_running, inspection)) return;
            _running = null;
        }

        SetListing(result);
        State = result.Status switch
        {
            BunkrListingStatus.Failed => BunkrSourceState.Failed,
            BunkrListingStatus.Empty => BunkrSourceState.Empty,
            _ => BunkrSourceState.Ready,
        };
        if (_isOnScreen) Show();
    }

    private void Stop(BunkrSourceState next)
    {
        var running = _running;
        _running = null;
        SetListing(null);
        AcceptsPartial = false;
        State = next;
        // Last, because it can run other code at once.
        running?.Cancellation.Cancel();
    }

    private void SetListing(BunkrInspectionResult? result)
    {
        Result = result;
        if (Picker is { } previous)
        {
            // A listing in which nothing could be selected says nothing about what the user wants.
            if (previous.EligibleItems.Count > 0) _selected = previous.RememberSelection();
            previous.SelectionChanged -= OnSelectionChanged;
            previous.Dispose();
        }

        if (result is null or { Status: BunkrListingStatus.Failed or BunkrListingStatus.Empty })
        {
            Picker = null;
            return;
        }

        // A link to one file means that file. An album starts without a selection.
        var selected = _selected ?? (IsAlbum ? BunkrSelection.None : BunkrSelection.None with { Files = result.EligibleItems.Select(BunkrFileIdentity.Of).ToArray() });
        var files = new BunkrPickerViewModel(result.Items, _previews, selected);
        files.SelectionChanged += OnSelectionChanged;
        Picker = files;
    }

    private void OnSelectionChanged(object? sender, EventArgs e) => NotifyAll();

    partial void OnStateChanged(BunkrSourceState value) => NotifyAll();
    partial void OnAcceptsPartialChanged(bool value) => NotifyAll();

    private void NotifyAll()
    {
        // An empty name stands for every property. Nearly all of them depend on each other here.
        OnPropertyChanged(string.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string IdentityText(BunkrInspectionResult result)
    {
        var count = result.Items.Count(item => item.SkipReason is BunkrSkipReason.MissingIdentity or BunkrSkipReason.AmbiguousIdentity);
        return count == 0 ? string.Empty
            : result.Source.Kind is BunkrSourceKind.File
                ? " It cannot be downloaded, because Bunkr gave no file ID that can be checked. Read the link again later."
                : $" {BunkrPickerViewModel.Count(count, "file")} cannot be selected, because Bunkr gave no file ID that can be checked. Read the album again later.";
    }

    private sealed class Inspection
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
    }
}
