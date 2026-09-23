using System.Globalization;
using System.Windows;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Rpcs3;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.App.Views;

/// <summary>
/// The hunting-goal creation dialog (the v12 pair, docs/V12-FLAGS-GOALS-PLAN.md).
/// Three owner-approved templates only; a finish-the-pinned goal snapshots the
/// game's pinned rows AT CREATION (owner decision 1 Aug 2026 — later pin changes
/// never touch it); a score goal records the metric's current value as its
/// baseline. Deadlines are soft: the field says so up front.
/// </summary>
public partial class GoalWindow : Window
{
    private sealed record GameChoice(string Name, string Key);

    private sealed record MetricChoice(string Label, string Metric, string Platform);

    private sealed record PickerDay(
        DateOnly Date, string Text, string Label, bool InMonth, bool IsToday, bool IsSelected);

    private const string KindCompleteGame = "Complete a game";
    private const string KindScoreTarget = "Reach a score target";
    private const string KindFinishPinned = "Finish what's pinned in a game";

    private readonly AppSettings _settings;
    private readonly CacheDb _cache;
    private bool _titleEdited;
    private bool _updatingTitle;
    private bool _initialized;
    private DateOnly? _deadline;
    private int _pickerYear;
    private int _pickerMonth;

    public GoalWindow(AppSettings settings, CacheDb cache)
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        _settings = settings;
        _cache = cache;

        KindBox.ItemsSource = new[] { KindCompleteGame, KindScoreTarget, KindFinishPinned };
        var platforms = new List<string>();
        if (settings.SteamId64 is { Length: > 0 }) platforms.Add("Steam");
        if (settings.XboxXuid is { Length: > 0 }) platforms.Add("Xbox");
        if (settings.PsnAccountId is { Length: > 0 }) platforms.Add("PlayStation");
        // RPCS3 (0.55.23): the two game-based kinds only; the profile is its account key.
        if (Rpcs3Install.HistoryProfile(settings) is not null) platforms.Add("RPCS3");
        PlatformBox.ItemsSource = platforms;

        var metrics = new List<MetricChoice>();
        if (settings.XboxXuid is { Length: > 0 })
            metrics.Add(new MetricChoice("Gamerscore (Xbox)", GoalMetrics.Gamerscore, GoalPlatforms.Xbox));
        if (settings.PsnAccountId is { Length: > 0 })
        {
            metrics.Add(new MetricChoice("Total trophies (PlayStation)", GoalMetrics.TrophiesTotal, GoalPlatforms.Psn));
            metrics.Add(new MetricChoice("Platinum trophies (PlayStation)", GoalMetrics.TrophiesPlatinum, GoalPlatforms.Psn));
        }
        MetricBox.ItemsSource = metrics;

        TitleBox.TextChanged += (_, _) => { if (!_updatingTitle) _titleEdited = true; };
        KindBox.SelectedIndex = 0;
        if (platforms.Count > 0) PlatformBox.SelectedIndex = 0;
        if (metrics.Count > 0) MetricBox.SelectedIndex = 0;
        _initialized = true;
        OnChoiceChanged(this, null!);
    }

    private string SelectedKind => KindBox.SelectedItem as string ?? KindCompleteGame;

    private string? SelectedPlatformId => (PlatformBox.SelectedItem as string) switch
    {
        "Steam" => GoalPlatforms.Steam,
        "Xbox" => GoalPlatforms.Xbox,
        "PlayStation" => GoalPlatforms.Psn,
        "RPCS3" => GoalPlatforms.Rpcs3,
        _ => null,
    };

    /// <summary>The account key a goal on <paramref name="platform"/> is stored under.</summary>
    private string? AccountFor(string platform) => platform switch
    {
        GoalPlatforms.Steam => _settings.SteamId64,
        GoalPlatforms.Xbox => _settings.XboxXuid,
        GoalPlatforms.Rpcs3 => Rpcs3Install.HistoryProfile(_settings),
        _ => _settings.PsnAccountId,
    };

    private static string NounFor(string platform) =>
        GoalPlatforms.SaysTrophy(platform) ? "trophies" : "achievements";

    private void OnChoiceChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        var score = SelectedKind == KindScoreTarget;
        SetVisible(score, MetricLabel, MetricBox, TargetLabel, TargetBox);
        SetVisible(!score, PlatformLabel, PlatformBox, GameLabel, GameBox);
        if (!score && ReferenceEquals(sender, PlatformBox)) LoadGames();
        if (!score && GameBox.ItemsSource is null) LoadGames();
        RefreshHint();
        RefreshTitleSuggestion();
    }

    private void OnTargetChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        RefreshTitleSuggestion();
    }

    private static void SetVisible(bool visible, params UIElement[] elements)
    {
        foreach (var element in elements)
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadGames()
    {
        var games = SelectedPlatformId switch
        {
            GoalPlatforms.Steam => _cache.GetOwnedGames(_settings.SteamId64!)
                .Select(g => new GameChoice(
                    g.Name, g.AppId.ToString(CultureInfo.InvariantCulture))),
            GoalPlatforms.Xbox => _cache.GetXboxGames(_settings.XboxXuid!)
                .Select(g => new GameChoice(g.Name, g.TitleId)),
            GoalPlatforms.Psn => _cache.GetPsnGames(_settings.PsnAccountId!)
                .Select(g => new GameChoice(g.Name, g.NpCommunicationId)),
            GoalPlatforms.Rpcs3 => _cache.GetRpcs3Games(Rpcs3Install.HistoryProfile(_settings)!)
                .Select(g => new GameChoice(g.DisplayName, g.NpCommId)),
            _ => Enumerable.Empty<GameChoice>(),
        };
        GameBox.ItemsSource = games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        GameBox.SelectedIndex = -1;
    }

    private void RefreshHint()
    {
        if (SelectedKind == KindFinishPinned &&
            SelectedPlatformId is { } platform && GameBox.SelectedItem is GameChoice game)
        {
            var pinned = PinnedItems(platform, game.Key).Count;
            var noun = NounFor(platform);
            Hint(pinned > 0
                ? $"{pinned} pinned {noun} in this game will make up the goal."
                : $"This game has no pinned {noun}. Pin the ones you're hunting first.");
        }
        else
        {
            HintText.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshTitleSuggestion()
    {
        if (_titleEdited) return;
        var suggestion = SelectedKind switch
        {
            KindScoreTarget when MetricBox.SelectedItem is MetricChoice metric =>
                long.TryParse(TargetBox.Text.Trim(), NumberStyles.AllowThousands,
                    CultureInfo.CurrentCulture, out var target) && target > 0
                    ? metric.Metric switch
                    {
                        GoalMetrics.Gamerscore => $"Reach {target:N0} G",
                        GoalMetrics.TrophiesPlatinum => $"Reach {target:N0} platinums",
                        _ => $"Reach {target:N0} trophies",
                    }
                    : $"Reach a {metric.Label.ToLowerInvariant()} target",
            KindFinishPinned when GameBox.SelectedItem is GameChoice pinnedGame =>
                $"Finish the pinned in {pinnedGame.Name}",
            KindCompleteGame when GameBox.SelectedItem is GameChoice completeGame =>
                $"Complete {completeGame.Name}",
            _ => "",
        };
        if (suggestion.Length == 0) return;
        _updatingTitle = true;
        TitleBox.Text = suggestion;
        _updatingTitle = false;
    }

    private void Hint(string text)
    {
        HintText.Text = text;
        HintText.Visibility = Visibility.Visible;
    }

    // ---------- The deadline month picker ----------

    private void OnPickDeadline(object sender, RoutedEventArgs e)
    {
        var anchor = _deadline ?? DateOnly.FromDateTime(DateTime.Now);
        _pickerYear = anchor.Year;
        _pickerMonth = anchor.Month;
        BuildPickerMonth();
        DeadlinePopup.IsOpen = true;
    }

    private void OnClearDeadline(object sender, RoutedEventArgs e)
    {
        _deadline = null;
        UpdateDeadlineButton();
    }

    private void OnPickerPreviousMonth(object sender, RoutedEventArgs e) => MovePickerMonth(-1);

    private void OnPickerNextMonth(object sender, RoutedEventArgs e) => MovePickerMonth(1);

    private void MovePickerMonth(int delta)
    {
        var moved = new DateOnly(_pickerYear, _pickerMonth, 1).AddMonths(delta);
        _pickerYear = moved.Year;
        _pickerMonth = moved.Month;
        BuildPickerMonth();
    }

    private void OnPickerDay(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PickerDay day) return;
        _deadline = day.Date;
        UpdateDeadlineButton();
        DeadlinePopup.IsOpen = false;
    }

    private void BuildPickerMonth()
    {
        PickerTitle.Text = MonthGrid.Title(_pickerYear, _pickerMonth);
        var today = DateOnly.FromDateTime(DateTime.Now);
        PickerDays.ItemsSource = MonthGrid.Build(_pickerYear, _pickerMonth, today)
            .Select(day => new PickerDay(
                day.Date,
                day.Date.Day.ToString(CultureInfo.CurrentCulture),
                day.Date.ToString("d MMM yyyy", CultureInfo.CurrentCulture),
                day.InMonth, day.IsToday, _deadline == day.Date))
            .ToList();
    }

    private void UpdateDeadlineButton()
    {
        // The button hosts a named Emoji.Wpf text (0.54.20) so 📅 draws in
        // colour; setting Content directly would replace it with plain text.
        DeadlineButtonText.Text = _deadline is { } deadline
            ? $"📅 {deadline.ToString("d MMM yyyy", CultureInfo.CurrentCulture)}"
            : "📅 No deadline";
        DeadlineClearButton.Visibility = _deadline is null
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private IReadOnlyCollection<string> PinnedItems(string platform, string key) => platform switch
    {
        GoalPlatforms.Steam => _cache.GetPins(
            _settings.SteamId64!, uint.Parse(key, CultureInfo.InvariantCulture)).ToList(),
        GoalPlatforms.Xbox => _cache.GetXboxPins(_settings.XboxXuid!, key).ToList(),
        GoalPlatforms.Rpcs3 => _cache.GetRpcs3Pins(Rpcs3Install.HistoryProfile(_settings)!, key)
            .Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList(),
        _ => _cache.GetPsnPins(_settings.PsnAccountId!, key)
            .Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList(),
    };

    private void OnCreate(object sender, RoutedEventArgs e)
    {
        var now = DateTimeOffset.Now;
        // End of the picked local day: the goal stays live through the date named.
        long? deadline = _deadline is { } picked
            ? new DateTimeOffset(
                picked.ToDateTime(TimeOnly.MinValue).AddDays(1).AddTicks(-1)).ToUnixTimeSeconds()
            : null;

        if (SelectedKind == KindScoreTarget)
        {
            if (MetricBox.SelectedItem is not MetricChoice metric)
            {
                Hint("Pick a target type.");
                return;
            }
            if (!long.TryParse(TargetBox.Text.Trim(), NumberStyles.AllowThousands,
                    CultureInfo.CurrentCulture, out var target) || target <= 0)
            {
                Hint("Enter a whole-number target above zero.");
                return;
            }
            var account = metric.Platform == GoalPlatforms.Xbox
                ? _settings.XboxXuid
                : _settings.PsnAccountId;
            var baseline = GoalEvaluator.CurrentMetricValue(
                _cache, _settings.SteamId64, _settings.XboxXuid, _settings.PsnAccountId,
                MetricValues(), metric.Metric);
            _cache.AddGoal(new GoalRecord(
                0, GoalKind.ScoreTarget, metric.Platform, account!,
                GameKey: null, metric.Metric, target, baseline,
                FinalTitle(), now.ToUnixTimeSeconds(), deadline, CompletedAtUnix: null));
            DialogResult = true;
            return;
        }

        if (SelectedPlatformId is not { } platformId || GameBox.SelectedItem is not GameChoice game)
        {
            Hint("Pick a platform and a game.");
            return;
        }
        var platformAccount = AccountFor(platformId);
        IReadOnlyCollection<string>? items = null;
        if (SelectedKind == KindFinishPinned)
        {
            items = PinnedItems(platformId, game.Key);
            if (items.Count == 0)
            {
                var noun = NounFor(platformId);
                Hint($"This game has no pinned {noun}. Pin the ones you're hunting first.");
                return;
            }
        }
        _cache.AddGoal(new GoalRecord(
            0,
            SelectedKind == KindFinishPinned ? GoalKind.FinishPinned : GoalKind.CompleteGame,
            platformId, platformAccount!, game.Key,
            Metric: null, Target: null, Baseline: null,
            FinalTitle(), now.ToUnixTimeSeconds(), deadline, CompletedAtUnix: null), items);
        DialogResult = true;
    }

    private string FinalTitle()
    {
        var title = TitleBox.Text.Trim();
        return title.Length > 0 ? title : "Goal";
    }

    private GoalMetricValues MetricValues() => new(
        _settings.XboxGamerscore,
        _settings.PsnPlatinumTrophies, _settings.PsnGoldTrophies,
        _settings.PsnSilverTrophies, _settings.PsnBronzeTrophies);
}
