using System.Collections.ObjectModel;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AchievementTracker.App.ViewModels;

/// <summary>One line of the Changes popup.</summary>
public sealed record ContentChangeLineViewModel(string Text, string DateText, bool Unseen);

/// <summary>
/// The pane's Changes button and popup (0.55.26, the content-detection leftovers; owner picks
/// 23 September 2026: a button beside Tags, hidden until the game has a change, badge-only).
/// Each platform view model owns one and loads it for the selected game; the popup marks the
/// game's changes seen when it opens, which clears the badge and nothing else.
/// </summary>
public sealed partial class ContentChangeHistoryViewModel : ObservableObject
{
    private CacheDb? _cache;
    private string _platform = "";
    private string? _account;
    private string? _gameKey;

    public ObservableCollection<ContentChangeLineViewModel> Lines { get; } = [];

    /// <summary>The button shows only when the game has any recorded change.</summary>
    [ObservableProperty]
    private bool hasEntries;

    [ObservableProperty]
    private int unseenCount;

    [ObservableProperty]
    private string buttonText = ContentChangeText.ButtonText(0);

    [ObservableProperty]
    private string heading = ContentChangeText.Heading(saysTrophy: false);

    /// <summary>Reads the game's changes from the cache (a small, indexed read) and repaints.</summary>
    public void Load(CacheDb? cache, string platform, string? account, string? gameKey)
    {
        _cache = cache;
        _platform = platform;
        _account = account;
        _gameKey = gameKey;
        Heading = ContentChangeText.Heading(PlatformTerms.SaysTrophy(platform));
        if (cache is null || string.IsNullOrEmpty(account) || string.IsNullOrEmpty(gameKey))
        {
            Clear();
            return;
        }
        Apply(cache.GetContentChanges(platform, account, gameKey));
    }

    /// <summary>Re-reads the same game; a no-op until <see cref="Load"/> has named one.</summary>
    public void Reload()
    {
        if (_cache is { } cache && _gameKey is { Length: > 0 })
            Apply(cache.GetContentChanges(_platform, _account, _gameKey));
    }

    /// <summary>Whether this history is showing the given game of the given platform.</summary>
    public bool IsShowing(string platform, string gameKey) =>
        string.Equals(_platform, platform, StringComparison.Ordinal)
        && string.Equals(_gameKey, gameKey, StringComparison.OrdinalIgnoreCase);

    public void Clear()
    {
        _gameKey = null;
        Lines.Clear();
        HasEntries = false;
        UnseenCount = 0;
        ButtonText = ContentChangeText.ButtonText(0);
    }

    /// <summary>The popup opened: every line of this game is seen, in the store and on screen.</summary>
    public void MarkSeen()
    {
        if (_cache is { } cache && _gameKey is { Length: > 0 })
            cache.MarkContentChangesSeen(_platform, _account, _gameKey);
        for (var i = 0; i < Lines.Count; i++)
            if (Lines[i].Unseen) Lines[i] = Lines[i] with { Unseen = false };
        UnseenCount = 0;
        ButtonText = ContentChangeText.ButtonText(0);
    }

    private void Apply(IReadOnlyList<ContentChange> changes)
    {
        Lines.Clear();
        var unseen = 0;
        foreach (var (text, when, isUnseen) in ContentChangeText.Lines(changes, PlatformTerms.SaysTrophy(_platform)))
        {
            Lines.Add(new ContentChangeLineViewModel(text, when.LocalDateTime.ToString("d MMM yyyy"), isUnseen));
            if (isUnseen) unseen++;
        }
        HasEntries = Lines.Count > 0;
        UnseenCount = unseen;
        ButtonText = ContentChangeText.ButtonText(unseen);
    }
}
