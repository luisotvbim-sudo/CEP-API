namespace CepApi.Domain;

public sealed record HoursPercentage(long? BaseSeconds, decimal? BalancePercent,
    decimal? DivergencePercent, int ExcludedDays, int IncompleteDays)
{
    public const decimal Limit = 7m;

    public static bool Includes(TimeAnalysisDay day, IReadOnlySet<DateOnly> recordedDays) =>
        day.Day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && recordedDays.Contains(day.Day);

    public static HoursPercentage Calculate(IReadOnlyList<TimeAnalysisDay> days, IReadOnlySet<DateOnly> recordedDays)
    {
        var included = days.Where(day => Includes(day, recordedDays)).ToArray();
        var incomplete = included.Count(day => day.DeltaSeconds is null || day.Partial);
        if (incomplete > 0 || included.Length == 0)
            return new(null, null, null, days.Count - included.Length, incomplete);
        var basis = included.Sum(day => day.VrSeconds ?? 0);
        if (basis <= 0) return new(basis, null, null, days.Count - included.Length, 0);
        return new(basis, 100m * included.Sum(day => day.DeltaSeconds!.Value) / basis,
            100m * included.Sum(day => Math.Abs(day.DeltaSeconds!.Value)) / basis,
            days.Count - included.Length, 0);
    }

    public bool Exceeds(string criterion) =>
        criterion == "balance" ? BalancePercent is { } balance && Math.Abs(balance) > Limit
            : DivergencePercent is { } divergence && divergence > Limit;
}
