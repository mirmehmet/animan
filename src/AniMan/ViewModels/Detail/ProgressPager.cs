using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AniMan.ViewModels.Detail;

/// <summary>
/// Shows a long episode/chapter list a hundred rows at a time, with "1–100, 101–200 …" pills
/// to switch. The page sits in one outer scroll view, so its list cannot virtualize; drawing
/// only one range keeps a 1,000-episode series as quick to open as a short one. Lists of up
/// to <see cref="PageSize"/> rows show whole, with no pills.
/// </summary>
public sealed partial class ProgressPager : ObservableObject
{
    public const int PageSize = 100;
    private readonly Dictionary<int, ProgressRowViewModel> _rows = [];
    private Func<int, ProgressRowViewModel>? _create;
    public int Count { get; private set; }
    internal IEnumerable<ProgressRowViewModel> Loaded => _rows.Values;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRanges))]
    private IReadOnlyList<ProgressRange> _ranges = [];

    /// <summary>Rows of the selected range (all rows when there is only one range).</summary>
    [ObservableProperty]
    private IReadOnlyList<ProgressRowViewModel> _visible = [];

    public bool HasRanges => Ranges.Count > 1;

    internal void Reset(ProgressRowState state, Func<int, ProgressRowViewModel> create)
    {
        _rows.Clear();
        _create = create;
        Resize(state.Count, state);
    }

    internal void Resize(int count, ProgressRowState state)
    {
        Count = count;
        var ranges = new List<ProgressRange>();
        for (var start = 0; start < count; start += PageSize)
        {
            var end = Math.Min(start + PageSize, count);
            ranges.Add(new ProgressRange(start, end - 1, start + 1, end));
        }
        Ranges = ranges;
        var first = 0;
        while (first < count && state.IsDone(first + 1)) first++;
        Select(count == 0 ? null : ranges[first == count ? 0 : first / PageSize]);
    }

    [RelayCommand]
    private void Select(ProgressRange? range)
    {
        foreach (var r in Ranges)
            r.IsSelected = ReferenceEquals(r, range);

        // Keep a pending checkbox write attached to the same row if the user switches back.
        foreach (var row in _rows.Values.ToArray())
            if (!row.IsSaving && (range is null || row.Number <= range.FirstIndex || row.Number > range.LastIndex + 1))
                _rows.Remove(row.Number);

        var visible = new List<ProgressRowViewModel>();
        if (range is not null && _create is not null)
        {
            for (int n = range.FirstIndex + 1; n <= range.LastIndex + 1; n++)
            {
                if (!_rows.TryGetValue(n, out var row)) _rows[n] = row = _create(n);
                visible.Add(row);
            }
        }
        Visible = visible;
    }
}

/// <summary>One pill: rows <see cref="FirstIndex"/>..<see cref="LastIndex"/> of the list.</summary>
public sealed partial class ProgressRange(int firstIndex, int lastIndex, int firstNumber, int lastNumber)
    : ObservableObject
{
    public int FirstIndex { get; } = firstIndex;
    public int LastIndex { get; } = lastIndex;
    public string Label { get; } = $"{firstNumber}–{lastNumber}";

    [ObservableProperty]
    private bool _isSelected;
}
