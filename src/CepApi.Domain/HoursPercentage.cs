using System.Text.Json;

namespace CepApi.Domain;

public sealed record HoursPercentage(long? BaseSeconds, decimal? BalancePercent,
    decimal? DivergencePercent, int ExcludedDays, int IncompleteDays)
{
    public const decimal Limit = 7m;
    public int ComparableDays { get; init; }
    public int InProgressDays { get; init; }
    public int NoActivityDays { get; init; }
    public int UnobservedDays { get; init; }
    public int ZeroBaseDays { get; init; }
    public int InactiveProfileDays { get; init; }
    public string Status { get; init; } = "no_comparison";
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public IReadOnlyList<string> NotificationBlockReasons { get; init; } = [];
    public long? ComparableMondaySeconds { get; init; }
    public long? ComparableVrSeconds { get; init; }
    public long? DeltaSeconds { get; init; }
    public long? AbsoluteDivergenceSeconds { get; init; }
    public bool AboveBalanceLimit => Exceeds("balance");
    public bool AboveDivergenceLimit => Exceeds("divergence");
    public bool IsNotificationEligible => NotificationBlockReasons.Count == 0;

    public static bool Includes(TimeAnalysisDay day, IReadOnlySet<DateOnly> activityDays) =>
        day.Day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && activityDays.Contains(day.Day);

    // A provider row is an observation, not proof of activity or absence.
    public static bool HasActivity(WorkforceTimeRecord row)
    {
        if (row.IsRemoved || row.State == "missing") return false;
        if (row.DurationSeconds is > 0 || row.StartedAt.HasValue || row.EndedAt.HasValue || row.State == "running") return true;
        if (row.DetailsJson is null) return row.DurationSeconds is null or < 0;
        try
        {
            using var json = JsonDocument.Parse(row.DetailsJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return true;
            return json.RootElement.TryGetProperty("timeCards", out var cards) &&
                (cards.ValueKind != JsonValueKind.Array || cards.GetArrayLength() > 0) || row.DurationSeconds is null or < 0;
        }
        catch (JsonException) { return true; }
    }

    public static HoursPercentage Calculate(IReadOnlyList<TimeAnalysisDay> days, IReadOnlySet<DateOnly> activityDays,
        IReadOnlySet<DateOnly>? observedDays = null, bool profilesActive = true, bool accountActive = true)
    {
        observedDays ??= activityDays;
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var comparable = new List<TimeAnalysisDay>();
        int incomplete = 0, progress = 0, noActivity = 0, unobserved = 0, zero = 0, inactive = 0;
        foreach (var day in days)
        {
            if (day.Day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) { reasons.Add("weekend"); continue; }
            if (day.Partial) { progress++; reasons.Add("in_progress"); continue; }
            if (!profilesActive) { inactive++; reasons.Add("inactive_profile"); }
            if (!activityDays.Contains(day.Day))
            {
                if (observedDays.Contains(day.Day)) { noActivity++; reasons.Add("no_activity"); }
                else { unobserved++; reasons.Add("unobserved"); }
                continue;
            }
            if (day.DeltaSeconds is null || day.MondaySeconds is null || day.VrSeconds is null)
            {
                incomplete++;
                if (day.MondaySeconds is null) reasons.Add("monday_missing");
                if (day.VrSeconds is null) reasons.Add("vr_missing");
                foreach (var issue in day.Issues.Where(x => x != "above_tolerance" && x != "incomplete")) reasons.Add(issue);
                reasons.Add("incomplete_activity");
                continue;
            }
            if (day.VrSeconds <= 0) { zero++; reasons.Add("zero_base"); }
            comparable.Add(day);
        }
        var totals = HoursTotals.Sum(comparable);
        var basis = totals.ComparableVrSeconds;
        var blockers = new List<string>();
        if (incomplete > 0) blockers.Add("incomplete_activity");
        if (!profilesActive) blockers.Add("inactive_profile");
        if (!accountActive) blockers.Add("inactive_account");
        if (comparable.Count == 0) blockers.Add("no_comparison");
        if (basis is <= 0) blockers.Add("zero_base");
        return new(basis, basis is > 0 ? 100m * totals.DeltaSeconds / basis : null,
            basis is > 0 ? 100m * totals.AbsoluteDivergenceSeconds / basis : null,
            days.Count - comparable.Count - incomplete, incomplete)
        {
            ComparableDays = comparable.Count, InProgressDays = progress, NoActivityDays = noActivity,
            UnobservedDays = unobserved, ZeroBaseDays = zero, InactiveProfileDays = inactive,
            Status = comparable.Count == 0 ? "no_comparison" : basis is <= 0 ? "zero_base" :
                incomplete + progress + noActivity + unobserved + zero + inactive > 0 ? "partial" : "complete",
            Reasons = reasons.Order(StringComparer.Ordinal).ToArray(), NotificationBlockReasons = blockers,
            ComparableMondaySeconds = totals.ComparableMondaySeconds, ComparableVrSeconds = totals.ComparableVrSeconds,
            DeltaSeconds = totals.DeltaSeconds, AbsoluteDivergenceSeconds = totals.AbsoluteDivergenceSeconds
        };
    }

    public bool Exceeds(string criterion) =>
        criterion == "balance" ? BalancePercent is { } balance && Math.Abs(balance) > Limit
            : DivergencePercent is { } divergence && divergence > Limit;
}
