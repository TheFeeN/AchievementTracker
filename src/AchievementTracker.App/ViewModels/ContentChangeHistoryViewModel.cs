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

    // Code review M7 (STM-14 + STO-14): each pane loads the history when a game is selected,
    // which is BEFORE the live fetch that detects the changes, and nothing re-read it after, so
    // the Changes button could not appear on the first view of a changed game (item 171 looked
    // broken). The history now listens for the store's own "changes recorded" and re-reads when
    // they are for the game it shows. Badge only: this repaints the button, never a toast.
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private CacheDb? _watched;

    private void Watch(CacheDb? cache)
    {
        if (ReferenceEquals(cache, _watched)) return;
        if (_watched is not null) _watched.ContentChangesRecorded -= OnChangesRecorded;
        _watched = cache;
        if (cache is not null) cache.ContentChangesRecorded += OnChangesRecorded;
    }

    // Raised after the saving transaction commits, on whatever thread saved; the re-read and the
    // repaint happen on the thread that made this view model (the UI thread in the app).
    private void OnChangesRecorded(string platform, string gameKey, int count)
    {
        if (_ui is null)
        {
            if (IsShowing(platform, gameKey)) Reload();
            return;
        }
        _ui.Post(_ => { if (IsShowing(platform, gameKey)) Reload(); }, null);
    }

    /// <summary>Reads the game's changes from the cache (a small, indexed read) and repaints.</summary>
    public void Load(CacheDb? cache, string platform, string? account, string? gameKey)
    {
        Watch(cache);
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
