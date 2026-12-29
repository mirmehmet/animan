using AniMan.Core.Domain.Models;

namespace AniMan.ViewModels.Detail;

internal static class DetailNotes
{
    internal static string SeriesText(LibraryItem? item) =>
        item?.Notes.FirstOrDefault(n => n.EpisodeNumber is null && n.ChapterNumber is null &&
            !string.IsNullOrWhiteSpace(n.Content))?.Content ?? string.Empty;

    internal static string ItemText(LibraryItem? item, int? episode, int? chapter) =>
        item?.Notes.FirstOrDefault(n => n.EpisodeNumber == episode && n.ChapterNumber == chapter)?.Content
        ?? string.Empty;

    internal static void ApplySaved(LibraryItem? item, int? episodeNumber, int? chapterNumber, string content)
    {
        if (item is null) return;

        bool hasText = !string.IsNullOrWhiteSpace(content);
        var note = item.Notes.FirstOrDefault(n =>
            n.EpisodeNumber == episodeNumber && n.ChapterNumber == chapterNumber);
        if (!hasText)
        {
            if (note is not null)
                item.Notes.Remove(note);
        }
        else if (note is null)
        {
            item.Notes.Add(new Note
            {
                LibraryItemId = item.Id,
                EpisodeNumber = episodeNumber,
                ChapterNumber = chapterNumber,
                Content = content
            });
        }
        else
        {
            note.Content = content;
        }
    }
}
