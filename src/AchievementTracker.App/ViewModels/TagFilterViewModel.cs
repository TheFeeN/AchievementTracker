using AchievementTracker.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// One toggle chip in the tag-filter popup (0.54.17).
/// </summary>
public sealed partial class TagChipViewModel : ObservableObject
{
    private readonly TagFilterViewModel _owner;

    internal TagChipViewModel(TagFilterViewModel owner, string? flag, string label)
    {
        _owner = owner;
        Flag = flag;
        Label = label;
    }

    /// <summary>The stored flag this chip selects, or null for the Untagged chip.</summary>
    public string? Flag { get; }

    public string Label { get; }

    [ObservableProperty]
    private bool isSelected;

    partial void OnIsSelectedChanged(bool value) => _owner.OnChipChanged();
}

/// <summary>
/// Per-pane state for the tag filter (0.54.17, owner design 31 August 2026):
/// a compact button under Refresh/✕ opens a chip popup — an exclusive All
/// chip (the default), one chip per flag, and an Untagged chip for rows
/// carrying no flags. Ticked chips combine as a union, and the whole filter
/// ANDs with the state radios and the search box. Pinned rows get no
/// exemption. Selection resets to All on every game switch (unlike the
/// radios, which persist — his explicit pick).
/// </summary>
public sealed partial class TagFilterViewModel : ObservableObject
{
    // Ordered as the right-click menu is: mode tags first, then maintenance.
    private static readonly (string Flag, string Label)[] ChipDefinitions =
    [
        (AchievementFlags.Campaign, "📖 Campaign"),
        (AchievementFlags.Coop, "🤝 Co-op"),
        (AchievementFlags.Multiplayer, "🌐 Multiplayer"),
        (AchievementFlags.Missable, "⏳ Missable"),
        (AchievementFlags.Glitched, "⚠ Glitched"),
        (AchievementFlags.Unobtainable, "⛔ Unobtainable"),
    ];

    private bool _muted;

    public TagFilterViewModel()
    {
        var chips = new List<TagChipViewModel>();
        foreach (var (flag, label) in ChipDefinitions)
            chips.Add(new TagChipViewModel(this, flag, label));
        chips.Add(new TagChipViewModel(this, null, "Untagged"));
        Chips = chips;
    }

    public IReadOnlyList<TagChipViewModel> Chips { get; }

    /// <summary>Raised whenever the effective selection changes; the owning
    /// pane refreshes its achievements view.</summary>
    public event Action? Changed;

    /// <summary>True while no chip is ticked — the All state.</summary>
    public bool IsAll => Chips.All(c => !c.IsSelected);

    /// <summary>The button face: "🏷 Tags: All ▾", or a summary of the selection.</summary>
    public string ButtonText => $"🏷 Tags: {Summary} ▾";

    private string Summary
    {
        get
        {
            var selected = Chips.Where(c => c.IsSelected).ToList();
            if (selected.Count == 0) return "All";
            // The emoji stays in the popup; the button face keeps the word only.
            var first = selected[0].Label.Split(' ')[^1];
            return selected.Count == 1 ? first : $"{first} +{selected.Count - 1}";
        }
    }

    /// <summary>The All chip: exclusive by owner decision — ticking it clears
    /// every tag chip (and ticking any tag chip implicitly unticks All,
    /// because All simply means "nothing ticked").</summary>
    [RelayCommand]
    private void SelectAll()
    {
        if (IsAll)
        {
            // Re-ticking All while already in the All state: nothing to clear,
            // but the bound chip re-raises visual state, so notify anyway.
            OnPropertyChanged(nameof(IsAll));
            return;
        }
        Clear(notify: true);
    }

    /// <summary>Game-switch reset (owner decision): back to All, silently —
    /// the pane reloads its rows anyway, so no refresh is raised.</summary>
    public void Reset() => Clear(notify: false);

    private void Clear(bool notify)
    {
        _muted = true;
        try
        {
            foreach (var chip in Chips) chip.IsSelected = false;
        }
        finally
        {
            _muted = false;
        }
        OnPropertyChanged(nameof(IsAll));
        OnPropertyChanged(nameof(ButtonText));
        if (notify) Changed?.Invoke();
    }

    internal void OnChipChanged()
    {
        if (_muted) return;
        OnPropertyChanged(nameof(IsAll));
        OnPropertyChanged(nameof(ButtonText));
        Changed?.Invoke();
    }

    /// <summary>
    /// The filter predicate arm: true with nothing ticked; otherwise the union
    /// of the ticked chips — a row passes if it carries ANY selected tag, or
    /// carries no tag at all while Untagged is ticked.
    /// </summary>
    public bool Matches(AchievementItemViewModel item)
    {
        var any = false;
        foreach (var chip in Chips)
        {
            if (!chip.IsSelected) continue;
            any = true;
            if (chip.Flag is null ? !item.HasAnyFlag : item.HasFlag(chip.Flag))
                return true;
        }
        return !any;
    }
}
