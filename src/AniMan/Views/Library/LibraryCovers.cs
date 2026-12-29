using System.Windows.Media.Imaging;
using AniMan.Controls;
using AniMan.Imaging;
using AniMan.ViewModels.Library;

namespace AniMan.Views.Library;

/// <summary>One queue per library page. Scrolling replaces queued work, never the active decode.</summary>
internal sealed class LibraryCovers
{
    private readonly Func<string, int, Task<BitmapImage?>> _decode;
    private readonly Queue<LibraryCardViewModel> _pending = new();
    private readonly Dictionary<LibraryCardViewModel, int> _active = [];
    private Task _drain = Task.CompletedTask;
    private int _width;

    internal LibraryCovers() : this((path, width) => Task.Run(() => CoverImageLoader.FromFile(path, width))) { }

    internal LibraryCovers(Func<string, int, Task<BitmapImage?>> decode) => _decode = decode;

    internal Task UpdateAsync(IReadOnlyList<LibraryCardViewModel> items, CardRange range, int width)
    {
        var keep = new HashSet<LibraryCardViewModel>();
        _pending.Clear();
        Enqueue(range.VisibleStart, range.VisibleEnd);
        Enqueue(range.VisibleEnd, range.End);
        Enqueue(range.Start, range.VisibleStart);

        foreach (var card in _active.Keys.Where(c => !keep.Contains(c)).ToArray())
        {
            card.CoverImage = null;
            _active.Remove(card);
        }

        _width = width;
        if (_drain.IsCompleted && _pending.Count > 0)
            _drain = DrainAsync();
        return _drain;

        void Enqueue(int start, int end)
        {
            for (int i = start; i < end && i < items.Count; i++)
            {
                var card = items[i];
                if (string.IsNullOrWhiteSpace(card.CoverLocalPath)) continue;
                keep.Add(card);
                _active.TryAdd(card, 0);
                if (_active[card] != width) _pending.Enqueue(card);
            }
        }
    }

    private async Task DrainAsync()
    {
        while (_pending.TryDequeue(out var card))
        {
            var width = _width;
            if (_active[card] == width) continue;
            var image = await _decode(card.CoverLocalPath!, width);
            // A recycled container may now show a different item at the same index.
            if (width != _width || !_active.ContainsKey(card)) continue;
            _active[card] = width;
            card.CoverImage = image;
        }
    }
}
