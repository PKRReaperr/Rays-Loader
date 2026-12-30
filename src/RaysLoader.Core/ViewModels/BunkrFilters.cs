using CommunityToolkit.Mvvm.ComponentModel;
using RaysLoader.Models;

namespace RaysLoader.ViewModels;

/// <summary>
/// One field of an album listing. A file has to match every active filter. Within one filter any
/// choice is enough, and "unknown" is a choice of its own: a file without a value never matches a
/// text or a range by accident.
/// </summary>
public abstract partial class BunkrFilter(string label, int unknownCount) : ObservableObject
{
    [ObservableProperty] private bool includesUnknown;

    public string Label { get; } = label;
    public int UnknownCount { get; } = unknownCount;
    public bool HasUnknown => UnknownCount > 0;
    public string UnknownText => $"UNKNOWN ({UnknownCount})";
    public string UnknownName => $"{Label}: include files where it is unknown";

    public event EventHandler? Changed;

    public abstract bool IsActive { get; }
    public abstract bool Matches(BunkrMediaItem item);
    public abstract void Reset();

    protected void NotifyChanged()
    {
        OnPropertyChanged(nameof(IsActive));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIncludesUnknownChanged(bool value) => NotifyChanged();
}

/// <summary>Finds text anywhere in a value, whatever its case.</summary>
public sealed partial class BunkrTextFilter(string label, IReadOnlyList<BunkrMediaItem> items, Func<BunkrMediaItem, string> value)
    : BunkrFilter(label, items.Count(item => value(item).Length == 0))
{
    [ObservableProperty] private string text = string.Empty;

    private string Wanted => Text.Trim();

    public override bool IsActive => Wanted.Length > 0 || IncludesUnknown;

    public override bool Matches(BunkrMediaItem item)
    {
        var actual = value(item);
        return !IsActive ||
            (actual.Length == 0 ? IncludesUnknown : Wanted.Length > 0 && actual.Contains(Wanted, StringComparison.OrdinalIgnoreCase));
    }

    public override void Reset()
    {
        Text = string.Empty;
        IncludesUnknown = false;
    }

    partial void OnTextChanged(string value) => NotifyChanged();
}

public sealed partial class BunkrChoice(string label, string value, int count) : ObservableObject
{
    [ObservableProperty] private bool isSelected;

    public string Label { get; } = label;
    public string Value { get; } = value;
    public int Count { get; } = count;
    public string Text => $"{Label} ({Count})";
    public string Name => $"{Label}, {Count} {(Count == 1 ? "file" : "files")}";
}

/// <summary>Offers every value that occurs. Files without a value are offered as the last choice.</summary>
public sealed class BunkrChoiceFilter : BunkrFilter
{
    private readonly Func<BunkrMediaItem, string> _value;
    private readonly HashSet<string> _wanted = new(StringComparer.Ordinal);

    public BunkrChoiceFilter(string label, IReadOnlyList<BunkrMediaItem> items, Func<BunkrMediaItem, string> value, Func<string, string>? display = null)
        // Unknown is one of the choices here.
        : base(label, unknownCount: 0)
    {
        _value = value;
        Choices = items.GroupBy(value, StringComparer.Ordinal)
            .OrderBy(group => group.Key.Length == 0)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new BunkrChoice(group.Key.Length == 0 ? "UNKNOWN" : display?.Invoke(group.Key) ?? group.Key, group.Key, group.Count()))
            .ToArray();
        foreach (var choice in Choices) choice.PropertyChanged += (_, _) => OnChoiceChanged(choice);
    }

    public IReadOnlyList<BunkrChoice> Choices { get; }

    public override bool IsActive => _wanted.Count > 0;
    public override bool Matches(BunkrMediaItem item) => _wanted.Count == 0 || _wanted.Contains(_value(item));

    public override void Reset()
    {
        foreach (var choice in Choices) choice.IsSelected = false;
    }

    private void OnChoiceChanged(BunkrChoice choice)
    {
        if (choice.IsSelected ? _wanted.Add(choice.Value) : _wanted.Remove(choice.Value)) NotifyChanged();
    }
}

/// <summary>Limits a number. Both ends belong to the range, and either can be left open.</summary>
public sealed partial class BunkrRangeFilter(string label, IReadOnlyList<BunkrMediaItem> items, Func<BunkrMediaItem, double?> value)
    : BunkrFilter(label, items.Count(item => value(item) is null))
{
    // NaN is what an empty number box holds.
    [ObservableProperty] private double minimum = double.NaN;
    [ObservableProperty] private double maximum = double.NaN;

    public string MinimumName => $"{Label}, from";
    public string MaximumName => $"{Label}, to";

    private bool HasRange => !double.IsNaN(Minimum) || !double.IsNaN(Maximum);
    public override bool IsActive => HasRange || IncludesUnknown;

    public override bool Matches(BunkrMediaItem item) => !IsActive || (value(item) is { } actual
        ? HasRange && !(actual < Minimum) && !(actual > Maximum)
        : IncludesUnknown);

    public override void Reset()
    {
        Minimum = double.NaN;
        Maximum = double.NaN;
        IncludesUnknown = false;
    }

    partial void OnMinimumChanged(double value) => NotifyChanged();
    partial void OnMaximumChanged(double value) => NotifyChanged();
}

/// <summary>
/// Limits the date that the site shows. That date names no time zone, so only the calendar days are
/// compared, exactly as they were shown and picked.
/// </summary>
public sealed partial class BunkrDateFilter(string label, IReadOnlyList<BunkrMediaItem> items)
    : BunkrFilter(label, items.Count(item => item.Date is null))
{
    // The type that a date picker uses. Its time and offset mean nothing here.
    [ObservableProperty] private DateTimeOffset? from;
    [ObservableProperty] private DateTimeOffset? to;

    private bool HasRange => From is not null || To is not null;
    public override bool IsActive => HasRange || IncludesUnknown;

    public override bool Matches(BunkrMediaItem item) => !IsActive || (item.Date is { } date
        ? HasRange && !(date.Date < From?.Date) && !(date.Date > To?.Date)
        : IncludesUnknown);

    public override void Reset()
    {
        From = null;
        To = null;
        IncludesUnknown = false;
    }

    partial void OnFromChanged(DateTimeOffset? value) => NotifyChanged();
    partial void OnToChanged(DateTimeOffset? value) => NotifyChanged();
}

/// <summary>What to sort by. <paramref name="Value"/> returns null for a file that has no value.</summary>
public sealed record BunkrSortOption(string Label, Func<BunkrMediaItem, IComparable?> Value)
{
    /// <summary>
    /// Files without a value come last in both directions. Files with equal values keep the order of
    /// the album in both directions.
    /// </summary>
    public IEnumerable<T> Sort<T>(IEnumerable<T> files, Func<T, BunkrMediaItem> item, bool descending)
    {
        var known = files.Select(file => (File: file, Item: item(file), Key: Value(item(file)))).ToArray();
        var ordered = known.OrderBy(entry => entry.Key is null);
        return (descending ? ordered.ThenByDescending(entry => entry.Key, KeyComparer) : ordered.ThenBy(entry => entry.Key, KeyComparer))
            .ThenBy(entry => entry.Item.Position)
            .Select(entry => entry.File);
    }

    // Text is compared the same way on every computer.
    private static readonly Comparer<IComparable?> KeyComparer = Comparer<IComparable?>.Create((left, right) =>
        left is string first && right is string second ? string.Compare(first, second, StringComparison.OrdinalIgnoreCase) : Comparer<IComparable?>.Default.Compare(left, right));

    public override string ToString() => Label;
}
