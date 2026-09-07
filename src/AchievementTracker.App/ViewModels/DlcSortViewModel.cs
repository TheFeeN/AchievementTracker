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
public sealed partial class DlcSortSectionViewModel(string initialLabel, string reason, uint? dlcId, bool isUnsorted) : ObservableObject
{
    /// <summary>The group's name; editable for every section but Unsorted.</summary>
    [ObservableProperty]
    private string label = initialLabel;

    public string Reason { get; } = reason;
    public uint? DlcId { get; } = dlcId;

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

    public DlcSortViewModel(string gameName, string intro, DlcSortPlan plan, IReadOnlyList<DlcSortRow> rows)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(rows);
        GameName = gameName;
        Intro = intro;
        var byKey = rows.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var section in plan.Sections)
        {
            var vm = new DlcSortSectionViewModel(section.Label, section.Reason, section.DlcId, isUnsorted: false);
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
            section = new DlcSortSectionViewModel(other.Name, "added by you from the store's list", other.Id, isUnsorted: false);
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
