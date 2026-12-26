using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace DC07Pro.Wpf;

/// <summary>A song in the music browser, with its place in the player's list.</summary>
internal sealed class LibraryItem(int position, LibrarySong song) : INotifyPropertyChanged
{
    private bool _isPlaying;

    /// <summary>The song's place in the player's own list, which playing it needs.</summary>
    public int Position { get; } = position;
    public LibrarySong Song { get; } = song;
    public string Title => Song.Title;
    public string Subtitle => string.Join(" · ", new[] { Song.Artist, Song.Album }.Where(t => t.Length > 0));
    private string SearchText { get; } = Fold($"{song.Title} {song.Artist} {song.Album}");

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value) return;
            _isPlaying = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlaying)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Every word must appear in the title, artist or album, in any order.</summary>
    public bool Matches(string[] words) => words.All(w => SearchText.Contains(w, StringComparison.Ordinal));

    /// <summary>Lower case without accents, so "beyonce" finds "Beyoncé".</summary>
    public static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char c in text.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) builder.Append(c);
        return builder.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}
