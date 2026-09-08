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

    /// <summary>The tooltip only when there is a description (0.54.47: an empty one drew a blank box).</summary>
    public bool HasDescription => Description.Length > 0;

    /// <summary>False while the find box hides this row (0.54.47).</summary>
    [ObservableProperty]
    private bool isVisible = true;

    /// <summary>True on every second row that SHOWS in its section: the zebra tint (0.54.47).</summary>
    [ObservableProperty]
    private bool isAlternate;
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

    /// <summary>A group that already had a name when the dialog opened (0.54.48): shown folded, never proposed for.</summary>
    public bool IsExisting { get; init; }

    /// <summary>Folded: the header only, no rows drawn (0.54.48; named groups start this way).</summary>
    [ObservableProperty]
    private bool isCollapsed;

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
        string gameName, string intro, DlcSortPlan plan, IReadOnlyList<DlcSortRow> rows, bool offersDontAsk = false,
        IReadOnlyList<DlcSortExistingGroup>? existing = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(rows);
        GameName = gameName;
        Intro = intro;
        OffersDontAsk = offersDontAsk;
        var byKey = rows.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);
        // 0.54.48: the named groups first, folded, in the list's order — so the arrows can put
        // a new DLC among them and an old game's order can be fixed.
        foreach (var group in existing ?? [])
        {
            if (group.Keys.Count == 0) continue;   // a named group with no rows draws no header anywhere
            var vm = new DlcSortSectionViewModel(group.Label, ExistingReason(group.Source), null, isUnsorted: false)
            { IsExisting = true, IsCollapsed = true };
            foreach (var key in group.Keys)
            {
                if (byKey.TryGetValue(key, out var row)) Place(new DlcSortRowViewModel(row.Key, row.Name, row.Description), vm);
            }
            Sections.Add(vm);
        }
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
        foreach (var section in Sections) Restripe(section);
        _others = [.. plan.Others];
        Others = new ObservableCollection<DlcSortCandidate>(_others);
        RefreshConfirmText();
    }

    /// <summary>The find box's text (0.54.47, his ask on Borderlands 4's 63 rows): hides rows that miss it, in every section.</summary>
    [ObservableProperty]
    private string filter = "";

    /// <summary>"n of m shown" while the find box has text; empty otherwise.</summary>
    [ObservableProperty]
    private string filterSummary = "";

    partial void OnFilterChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var text = Filter.Trim();
        var shown = 0;
        var total = 0;
        foreach (var section in Sections)
        {
            foreach (var row in section.Rows)
            {
                total++;
                row.IsVisible = text.Length == 0
                    || row.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || row.Description.Contains(text, StringComparison.OrdinalIgnoreCase);
                if (row.IsVisible) shown++;
            }
            Restripe(section);
        }
        FilterSummary = text.Length == 0 ? "" : $"{shown} of {total} shown";
    }

    /// <summary>The zebra alternates over the rows that show, not over hidden ones.</summary>
    private static void Restripe(DlcSortSectionViewModel section)
    {
        var visible = 0;
        foreach (var row in section.Rows)
        {
            if (!row.IsVisible) continue;
            row.IsAlternate = visible % 2 == 1;
            visible++;
        }
    }

    /// <summary>Rows sit A to Z inside a section (0.54.47), whichever way they arrive.</summary>
    private static void InsertByName(DlcSortSectionViewModel section, DlcSortRowViewModel row)
    {
        var at = 0;
        while (at < section.Rows.Count
               && string.Compare(section.Rows[at].Name, row.Name, StringComparison.CurrentCultureIgnoreCase) < 0)
        {
            at++;
        }
        section.Rows.Insert(at, row);
    }

    public string GameName { get; }
    public string Intro { get; }

    private static string ExistingReason(string source) => source switch
    {
        "psn-import" => "named from your PlayStation trophies",
        _ => "your group",
    };

    /// <summary>Moves a section one place up (0.54.48); Unsorted stays last.</summary>
    [RelayCommand]
    private void MoveSectionUp(DlcSortSectionViewModel? section)
    {
        var at = section is null ? -1 : Sections.IndexOf(section);
        if (at <= 0 || section!.IsUnsorted) return;
        Sections.Move(at, at - 1);
    }

    /// <summary>Moves a section one place down (0.54.48); never past Unsorted.</summary>
    [RelayCommand]
    private void MoveSectionDown(DlcSortSectionViewModel? section)
    {
        var at = section is null ? -1 : Sections.IndexOf(section);
        if (at < 0 || section!.IsUnsorted || at >= Sections.Count - 2) return;
        Sections.Move(at, at + 1);
    }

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
        var from = row.Section;
        from?.Rows.Remove(row);
        InsertByName(target, row);
        row.Section = target;
        if (from is not null) Restripe(from);
        Restripe(target);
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
        // 0.54.48: a store entry slots into date order among the dated sections (the oldest DLC
        // stays at the top); a typed name, or an entry with no date, goes just above Unsorted.
        var at = Sections.Count - 1;
        if (section.Candidate?.Released is { } released)
        {
            for (var i = 0; i < Sections.Count - 1; i++)
            {
                if (Sections[i].Candidate?.Released is { } laterThan && laterThan > released)
                {
                    at = i;
                    break;
                }
            }
        }
        Sections.Insert(at, section);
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
        InsertByName(section, row);
        row.Section = section;
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DlcSortRowViewModel.Section) && row.Section is { } target && !target.Rows.Contains(row))
            {
                // The combo box changed the row's section; complete the move on the lists.
                foreach (var s in Sections)
                {
                    if (s.Rows.Remove(row)) Restripe(s);
                }
                InsertByName(target, row);
                Restripe(target);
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
