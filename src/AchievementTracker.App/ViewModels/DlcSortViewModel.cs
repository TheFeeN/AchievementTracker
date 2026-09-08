using System.Collections.ObjectModel;
using AchievementTracker.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AchievementTracker.App.ViewModels;

/// <summary>One achievement in the sorter, and the section it currently sits in.</summary>
public sealed partial class DlcSortRowViewModel(string key, string name, string description) : ObservableObject
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Description { get; } = description;

    /// <summary>
    /// Bound two-way to the row's combo box. Setting it is the move: the owning
    /// <see cref="DlcSortViewModel"/> listens and shifts the row between section lists.
    /// </summary>
    [ObservableProperty]
    private DlcSortSectionViewModel? section;
}

/// <summary>One proposed group in the sorter: an editable label, the reason it exists, its rows.</summary>
public sealed partial class DlcSortSectionViewModel(
    string initialLabel, string reason, uint? dlcId, bool isUnsorted, DlcSortCandidate? candidate = null) : ObservableObject
{
    /// <summary>The group's name; editable for every section but Unsorted.</summary>
    [ObservableProperty]
    private string label = initialLabel;

    public string Reason { get; } = reason;
    public uint? DlcId { get; } = dlcId;

    /// <summary>The store entry behind this section, so removing it can offer the entry again; null for a typed name.</summary>
    public DlcSortCandidate? Candidate { get; } = candidate;

    /// <summary>The rows that stay where they are: never applied, never renamed.</summary>
    public bool IsUnsorted { get; } = isUnsorted;

    public ObservableCollection<DlcSortRowViewModel> Rows { get; } = [];

    /// <summary>What the combo box shows for this section.</summary>
    public string DisplayLabel => IsUnsorted ? "Unsorted (stays as it is)" : Label;

    partial void OnLabelChanged(string value) => OnPropertyChanged(nameof(DisplayLabel));
}

/// <summary>
/// The DLC sorter's state (0.54.42): the proposal from <see cref="DlcSorter.Plan"/> as editable
/// sections, moves between them, extra sections from the store's remaining DLC or a typed
/// name, and the confirmed plan handed back to the cache.
/// </summary>
/// <remarks>
/// Nothing here touches the cache or the network: the view model is built from a plan and
/// hands back label-and-keys pairs, which is what the checks drive.
/// </remarks>
public sealed partial class DlcSortViewModel : ObservableObject
{
    private readonly List<DlcSortCandidate> _others;

    public DlcSortViewModel(
        string gameName, string intro, DlcSortPlan plan, IReadOnlyList<DlcSortRow> rows, bool offersDontAsk = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(rows);
        GameName = gameName;
        Intro = intro;
        OffersDontAsk = offersDontAsk;
        var byKey = rows.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var section in plan.Sections)
        {
            var vm = new DlcSortSectionViewModel(section.Label, section.Reason, section.DlcId, isUnsorted: false,
                candidate: section.DlcId is { } dlcId ? new DlcSortCandidate(dlcId, section.Label, section.Released, null) : null);
            foreach (var key in section.Keys)
            {
                if (byKey.TryGetValue(key, out var row)) Place(new DlcSortRowViewModel(row.Key, row.Name, row.Description), vm);
            }
            Sections.Add(vm);
        }
        Unsorted = new DlcSortSectionViewModel("Unsorted", "could not be placed; stays in its current group", null, isUnsorted: true);
        foreach (var key in plan.Unsorted)
        {
            if (byKey.TryGetValue(key, out var row)) Place(new DlcSortRowViewModel(row.Key, row.Name, row.Description), Unsorted);
        }
        Sections.Add(Unsorted);
        _others = [.. plan.Others];
        Others = new ObservableCollection<DlcSortCandidate>(_others);
        RefreshConfirmText();
    }

    public string GameName { get; }
    public string Intro { get; }

    /// <summary>
    /// True when the sorter opened by itself (0.54.44): only then does the window offer "Don't ask
    /// for this game", because only the automatic offer is what that answer switches off.
    /// </summary>
    public bool OffersDontAsk { get; }

    /// <summary>Set by the window when "Don't ask for this game" closed it; the caller settles the offer.</summary>
    public bool DontAskAgain { get; set; }

    /// <summary>Every section, Unsorted always last.</summary>
    public ObservableCollection<DlcSortSectionViewModel> Sections { get; } = [];

    public DlcSortSectionViewModel Unsorted { get; }

    /// <summary>The store's DLC entries that received nothing — offered by "Add a section".</summary>
    public ObservableCollection<DlcSortCandidate> Others { get; }

    [ObservableProperty]
    private DlcSortCandidate? selectedOther;

    [ObservableProperty]
    private string customSectionName = "";

    [ObservableProperty]
    private string confirmText = "Confirm";

    /// <summary>True when at least one section would be applied.</summary>
    public bool CanConfirm => Sections.Any(s => !s.IsUnsorted && s.Rows.Count > 0 && !string.IsNullOrWhiteSpace(s.Label));

    /// <summary>Moves a row into a section, keeping every list consistent.</summary>
    public void Move(DlcSortRowViewModel row, DlcSortSectionViewModel target)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(target);
        if (ReferenceEquals(row.Section, target)) return;
        row.Section?.Rows.Remove(row);
        target.Rows.Add(row);
        row.Section = target;
        RefreshConfirmText();
    }

    /// <summary>
    /// Adds an empty section for the chosen store DLC, or for the typed name, so rows can be
    /// moved into it. A store entry leaves the "others" list once added.
    /// </summary>
    [RelayCommand]
    private void AddSection()
    {
        DlcSortSectionViewModel section;
        if (SelectedOther is { } other)
        {
            section = new DlcSortSectionViewModel(other.Name, "added by you from the store's list", other.Id, isUnsorted: false, candidate: other);
            Others.Remove(other);
            SelectedOther = null;
        }
        else if (!string.IsNullOrWhiteSpace(CustomSectionName))
        {
            section = new DlcSortSectionViewModel(CustomSectionName.Trim(), "added by you", null, isUnsorted: false);
            CustomSectionName = "";
        }
        else
        {
            return;
        }
        Sections.Insert(Sections.Count - 1, section);   // above Unsorted
        RefreshConfirmText();
    }

    /// <summary>
    /// Removes a section (0.54.44; the owner's report of 8 September 2026: <i>"I can't delete auto
    /// suggested DLC name groups so they are just blank"</i>): its rows go back to Unsorted, and a
    /// store-backed section returns to the "Add a section" list, in release order, so it can come
    /// back. Unsorted itself is never removed.
    /// </summary>
    [RelayCommand]
    private void RemoveSection(DlcSortSectionViewModel? section)
    {
        if (section is null || section.IsUnsorted || !Sections.Contains(section)) return;
        foreach (var row in section.Rows.ToList()) Move(row, Unsorted);
        Sections.Remove(section);
        if (section.Candidate is { } candidate && !Others.Any(o => o.Id == candidate.Id))
        {
            var at = 0;
            while (at < Others.Count && ReleasedBefore(Others[at], candidate)) at++;
            Others.Insert(at, candidate);
        }
        RefreshConfirmText();
    }

    private static bool ReleasedBefore(DlcSortCandidate a, DlcSortCandidate b)
    {
        var byDate = (a.Released ?? DateTimeOffset.MaxValue).CompareTo(b.Released ?? DateTimeOffset.MaxValue);
        return byDate != 0 ? byDate < 0 : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) < 0;
    }

    /// <summary>The confirmed groups: every named section that holds rows, with their keys.</summary>
    public IReadOnlyList<(string Label, IReadOnlyList<string> Keys)> Plan() =>
        [.. Sections
            .Where(s => !s.IsUnsorted && s.Rows.Count > 0 && !string.IsNullOrWhiteSpace(s.Label))
            .Select(s => (s.Label.Trim(), (IReadOnlyList<string>)[.. s.Rows.Select(r => r.Key)]))];

    private void Place(DlcSortRowViewModel row, DlcSortSectionViewModel section)
    {
        section.Rows.Add(row);
        row.Section = section;
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DlcSortRowViewModel.Section) && row.Section is { } target && !target.Rows.Contains(row))
            {
                // The combo box changed the row's section; complete the move on the lists.
                foreach (var s in Sections) s.Rows.Remove(row);
                target.Rows.Add(row);
                RefreshConfirmText();
            }
        };
    }

    private void RefreshConfirmText()
    {
        var groups = Sections.Count(s => !s.IsUnsorted && s.Rows.Count > 0 && !string.IsNullOrWhiteSpace(s.Label));
        ConfirmText = groups switch
        {
            0 => "Confirm",
            1 => "Confirm 1 group",
            _ => $"Confirm {groups} groups",
        };
        OnPropertyChanged(nameof(CanConfirm));
    }
}
