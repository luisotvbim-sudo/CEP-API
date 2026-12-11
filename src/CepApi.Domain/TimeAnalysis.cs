using System.Globalization;
using System.Text.Json;

namespace CepApi.Domain;

public enum AnalysisPeriod { Daily, Weekly, Sprint, PreviousDay, Custom }
public sealed record TimeAnalysisRules(int ToleranceMinutes = 30, int PjDailyHours = 8,
    int PjDailyLimitMinutes = 60, int PjWeeklyHours = 40, int PjWeeklyLimitMinutes = 300,
    decimal LimiteIndice = 7);
public sealed record TimeHoliday(DateOnly Date, string Name, string Type, bool CountsAsHoliday);
public sealed record TimePeriodIndex(long BaseSeconds, long MondaySeconds, long SaldoSeconds,
    long DivergenciaSeconds, decimal? SaldoPercentual, decimal? DivergenciaPercentual,
    bool AcimaSaldo, bool AcimaDivergencia);
public sealed record AnalysisWindow(DateOnly From, DateOnly To, DateTimeOffset Cutoff);
public sealed record TimeAnalysisDay(DateOnly Day, long? VrSeconds, long? MondaySeconds,
    long? DeltaSeconds, bool Partial, IReadOnlyList<string> Issues)
{
    public string Status { get; init; } = "contado";
    public bool Counted { get; init; }
    public long? BaseSeconds { get; init; }
}
public sealed record TimeAnalysisMondaySession(string? Title, int DurationSeconds,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt, bool Running, string? Url = null);
public sealed record TimeAnalysisResult(DateOnly From, DateOnly To, DateTimeOffset Cutoff,
    int ToleranceMinutes, IReadOnlyList<TimeAnalysisDay> Days, long? VrSeconds,
    long? MondaySeconds, long? DeltaSeconds, long? AbsoluteDivergenceSeconds, bool HasIssues)
{
    public long BaseSeconds { get; init; }
    public decimal? SaldoPercentual { get; init; }
    public decimal? DivergenciaPercentual { get; init; }
    public decimal LimiteIndice { get; init; } = 7;
    public bool AcimaSaldo { get; init; }
    public bool AcimaDivergencia { get; init; }
    public int DiasContados { get; init; }
    public int Folgas { get; init; }
    public int SemPonto { get; init; }
    public int DiasMortos { get; init; }
    public int DiasForaDoLimite { get; init; }
    public int SemanasForaDoLimite { get; init; }
}

/// <summary>One calculation path for reports, interactive queries and notifications.
/// The caller supplies records for exactly one person and verifies source coverage/freshness.</summary>
public static class TimeAnalysisEngine
{
    /// <summary>Projects the sessions contributing to a day's Monday total at the same cutoff.</summary>
    public static IReadOnlyList<TimeAnalysisMondaySession> MondaySessions(DateOnly day,
        DateTimeOffset cutoff, IEnumerable<WorkforceTimeRecord> records)
    {
        var start = StartOfDay(day);
        var end = StartOfDay(day.AddDays(1));
        if (end > cutoff) end = cutoff;
        return records.Where(x => x.Source == ExternalWorkforceSource.Monday)
            .GroupBy(x => (x.Source, x.ExternalIdentityId, x.ExternalKey))
            .Select(group => group.MaxBy(x => x.LastSyncedAt)!)
            .Where(x => !x.IsRemoved && x.StartedAt is not null &&
                (x.EndedAt is not null || x.State == "running"))
            .Select(x => new { Record = x, Started = x.StartedAt!.Value,
                Stopped = x.EndedAt ?? cutoff })
            .Where(x => x.Stopped >= x.Started && x.Started < end && x.Stopped > start)
            .OrderBy(x => x.Started)
            .Select(x => new TimeAnalysisMondaySession(x.Record.Title,
                (int)Math.Max(0, ((x.Stopped < end ? x.Stopped : end) -
                    (x.Started > start ? x.Started : start)).TotalSeconds),
                x.Record.StartedAt!.Value,
                x.Record.EndedAt is null ? null : x.Stopped < end ? x.Stopped : end,
                x.Record.EndedAt is null || x.Record.EndedAt > cutoff || x.Record.State == "running",
                HttpsUrl(x.Record.Url)))
            .ToArray();
    }

    private static string? HttpsUrl(string? value) =>
        value is not null && value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? value : null;
    /// <summary>Summarizes stored history, without treating absent imports as zero or
    /// extending a stored running timer up to the time of the query. This is not a
    /// fresh source consultation and does not certify synchronization coverage.</summary>
    public static TimeAnalysisDay SummarizeImportedDay(DateOnly day, DateTimeOffset now,
        int toleranceMinutes, IEnumerable<WorkforceTimeRecord> records) =>
        SummarizeImportedDays([day], now, toleranceMinutes, records).Single();

    public static IReadOnlyList<TimeAnalysisDay> SummarizeImportedDays(DateOnly from, DateOnly to,
        DateTimeOffset now, int toleranceMinutes, IEnumerable<WorkforceTimeRecord> records,
        EmploymentType employmentType = EmploymentType.Clt, IEnumerable<TimeHoliday>? holidays = null,
        TimeAnalysisRules? rules = null, bool useStoredToday = false,
        Func<DateOnly, bool>? vrCovered = null)
    {
        var today = LocalDate(now);
        ValidateRange(from, to, today);
        return SummarizeImportedDays(DatesInRange(from, to), now, toleranceMinutes, records, today, employmentType, holidays, rules, useStoredToday, vrCovered);
    }

    public static IReadOnlyList<TimeAnalysisDay> SummarizeImportedDays(IEnumerable<DateOnly> dates,
        DateTimeOffset now, int toleranceMinutes, IEnumerable<WorkforceTimeRecord> records,
        EmploymentType employmentType = EmploymentType.Clt, IEnumerable<TimeHoliday>? holidays = null,
        TimeAnalysisRules? rules = null) =>
        SummarizeImportedDays(dates.Distinct().Order(), now, toleranceMinutes, records, LocalDate(now), employmentType, holidays, rules, false, null);

    private static IReadOnlyList<TimeAnalysisDay> SummarizeImportedDays(IEnumerable<DateOnly> dates,
        DateTimeOffset now, int toleranceMinutes, IEnumerable<WorkforceTimeRecord> records, DateOnly today,
        EmploymentType employmentType, IEnumerable<TimeHoliday>? holidays, TimeAnalysisRules? rules,
        bool useStoredToday, Func<DateOnly, bool>? vrCovered)
    {
        rules = (rules ?? new(toleranceMinutes)) with { ToleranceMinutes = toleranceMinutes };
        var selected = dates.Where(IsWeekday).Where(day =>
            !(holidays?.Any(h => h.Date == day && h.CountsAsHoliday) ?? false)).ToArray();
        var observed = selected.TakeWhile(day => day <= today).ToArray();
        // Legacy imported history can contain future-dated records. Keep those days visible as unknown.
        var future = selected.Skip(observed.Length)
            .Select(day => new TimeAnalysisDay(day, null, null, null, true, ["incomplete"]));
        if (observed.Length == 0) return future.ToArray();

        var input = records.Where(x => !x.IsRemoved).ToArray();
        var byDay = input.ToLookup(x => x.WorkDate);
        return AnalyzeDays(observed, now, today, rules, input, true, employmentType)
            .Select(day => AsImportedDay(day, byDay[day.Day], employmentType, rules, useStoredToday, vrCovered)).Concat(future).ToArray();
    }

    private static TimeAnalysisDay AsImportedDay(TimeAnalysisDay result, IEnumerable<WorkforceTimeRecord> records,
        EmploymentType employmentType, TimeAnalysisRules rules, bool useStoredToday,
        Func<DateOnly, bool>? vrCovered)
    {
        var mondayRows = records.Where(x => x.Source == ExternalWorkforceSource.Monday).ToArray();
        var vrRows = records.Where(x => x.Source == ExternalWorkforceSource.VrMais).ToArray();
        var monday = mondayRows.Length == 0 ? 0 : mondayRows.Any(x =>
            x.StartedAt is null || x.DurationSeconds is < 0 ||
            (x.DurationSeconds is null && !(result.Partial && x.State == "running" && x.EndedAt is null)) ||
            !result.Partial && (x.EndedAt is null || x.State == "running"))
            ? null : result.MondaySeconds;
        var missingWithoutPunches = vrRows.Length == 1 && IsMissingWithoutPunches(vrRows[0]);
        var hasVr = vrRows.Length > 0 && !missingWithoutPunches;
        var covered = vrCovered?.Invoke(result.Day) == true;
        // Today's punches are a stored snapshot: never infer work after their last import.
        var vr = employmentType == EmploymentType.Pj ? null : !hasVr
            ? covered ? 0 : (long?)null : result.Partial
            ? useStoredToday && vrRows.Length == 1
                ? result.VrSeconds ?? (vrRows[0].DurationSeconds is >= 0 ? vrRows[0].DurationSeconds : null) : null
            : result.VrSeconds;
        if (hasVr && !result.Partial && vrRows.Any(x => x.DurationSeconds is null or < 0)) vr = null;
        var issues = result.Issues.Where(x => x is not ("above_tolerance" or "incomplete")).ToHashSet();
        if (employmentType == EmploymentType.Clt && !hasVr && !covered)
            issues.Add("incomplete");
        if (monday is null || employmentType == EmploymentType.Clt && hasVr && vr is null) issues.Add("incomplete");
        return Classify(result.Day, vr, monday, result.Partial, issues, employmentType, rules,
            mondayRows.Length > 0, hasVr, HasVrActivity(vrRows));
    }

    private static bool HasVrActivity(IEnumerable<WorkforceTimeRecord> rows) => rows.Any(row =>
    {
        if (row.DurationSeconds is > 0) return true;
        if (row.DetailsJson is null) return false;
        try
        {
            using var document = JsonDocument.Parse(row.DetailsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("timeCards", out var cards) &&
                cards.ValueKind == JsonValueKind.Array && cards.GetArrayLength() > 0;
        }
        catch (JsonException) { return false; }
    });

    private static bool IsMissingWithoutPunches(WorkforceTimeRecord row)
    {
        if (row.State != "missing" || row.DurationSeconds is not null || row.DetailsJson is null) return false;
        try
        {
            using var document = JsonDocument.Parse(row.DetailsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("timeCards", out var cards) &&
                cards.ValueKind == JsonValueKind.Array && cards.GetArrayLength() == 0;
        }
        catch (JsonException) { return false; }
    }

    public static TimeZoneInfo SaoPaulo { get; } = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    public static DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, SaoPaulo).DateTime);
    public static DateTimeOffset StartOfDay(DateOnly day) => AtTime(day, TimeOnly.MinValue);
    private static DateTimeOffset AtTime(DateOnly day, TimeOnly time)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, SaoPaulo));
    }

    public static AnalysisWindow ResolvePeriod(AnalysisPeriod period, DateTimeOffset cutoff)
    {
        var today = LocalDate(cutoff);
        return period switch
        {
            AnalysisPeriod.Daily => new(today, today, cutoff),
            AnalysisPeriod.Weekly => new(today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), today, cutoff),
            AnalysisPeriod.Sprint => new(new DateOnly(today.Year, today.Month, today.Day < 15 ? 1 : 15), today, cutoff),
            AnalysisPeriod.PreviousDay => new(PreviousWeekday(today), PreviousWeekday(today), cutoff),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
    }

    public static TimeAnalysisResult Analyze(DateOnly from, DateOnly to, DateTimeOffset cutoff,
        int toleranceMinutes, IEnumerable<WorkforceTimeRecord> records, bool sourcesComplete,
        EmploymentType employmentType = EmploymentType.Clt, IEnumerable<TimeHoliday>? holidays = null,
        TimeAnalysisRules? rules = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var today = LocalDate(cutoff);
        ValidateRange(from, to, today);
        rules = (rules ?? new(toleranceMinutes)) with { ToleranceMinutes = toleranceMinutes };
        var dates = DatesInRange(from, to).Where(IsWeekday).Where(day =>
            !(holidays?.Any(h => h.Date == day && h.CountsAsHoliday) ?? false));
        var days = AnalyzeDays(dates, cutoff, today, rules, records, sourcesComplete, employmentType);
        return Aggregate(from, to, cutoff, rules, days);
    }

    public static TimeAnalysisResult Aggregate(DateOnly from, DateOnly to, DateTimeOffset cutoff,
        TimeAnalysisRules rules, IReadOnlyList<TimeAnalysisDay> days)
    {
        var counted = days.Where(x => x.Counted).ToArray();
        var index = CalculateIndex(counted, rules.LimiteIndice);
        var weeklyOut = days.Where(x => x.Counted).GroupBy(x => x.Day.AddDays(-(((int)x.Day.DayOfWeek + 6) % 7)))
            .Count(g => g.Count() == 5 && g.All(x => !x.Partial) && g.Max(x => x.Day) <= LocalDate(cutoff) &&
                Math.Abs(g.Sum(x => x.MondaySeconds ?? 0) - (long)rules.PjWeeklyHours * 3600) >
                (long)rules.PjWeeklyLimitMinutes * 60 && g.All(x => x.VrSeconds is null));
        return new(from, to, cutoff, rules.ToleranceMinutes, days,
            counted.Length == 0 || counted.All(x => x.VrSeconds is null) ? null : index.BaseSeconds,
            counted.Length == 0 ? null : index.MondaySeconds, counted.Length == 0 ? null : index.SaldoSeconds,
            counted.Length == 0 ? null : index.DivergenciaSeconds,
            days.Any(x => x.Issues.Count > 0 || x.Status is "sem_ponto" or "dia_morto"))
        {
            BaseSeconds = index.BaseSeconds, SaldoPercentual = index.SaldoPercentual,
            DivergenciaPercentual = index.DivergenciaPercentual,
            LimiteIndice = rules.LimiteIndice, AcimaSaldo = index.AcimaSaldo,
            AcimaDivergencia = index.AcimaDivergencia, DiasContados = counted.Length,
            Folgas = days.Count(x => x.Status == "folga"), SemPonto = days.Count(x => x.Status == "sem_ponto"),
            DiasMortos = days.Count(x => x.Status == "dia_morto"), DiasForaDoLimite = days.Count(x => x.Issues.Contains("above_tolerance")),
            SemanasForaDoLimite = weeklyOut
        };
    }

    public static TimePeriodIndex CalculateIndex(IEnumerable<TimeAnalysisDay> days, decimal limiteIndice)
    {
        var counted = days.Where(x => x.Counted).ToArray();
        long basis = counted.Sum(x => x.BaseSeconds ?? 0);
        long monday = counted.Sum(x => x.MondaySeconds ?? 0);
        long divergence = counted.Sum(x => Math.Abs(x.DeltaSeconds ?? 0));
        var saldo = monday - basis;
        var saldoPercent = basis > 0 ? 100m * saldo / basis : (decimal?)null;
        var divergencePercent = basis > 0 ? 100m * divergence / basis : (decimal?)null;
        return new(basis, monday, saldo, divergence, saldoPercent, divergencePercent,
            saldoPercent > limiteIndice, divergencePercent > limiteIndice);
    }

    /// <summary>Uses the same effective days as the panel, retaining known source hours even
    /// when the other source is unavailable. Rest days and calendar exclusions do not count.</summary>
    public static TimeSelectionSummary SummarizeSelection(IEnumerable<TimeAnalysisDay> personDays,
        EmploymentType employmentType)
    {
        var days = personDays.Where(x => x.Status != "folga").ToArray();
        var monday = days.Where(x => x.MondaySeconds.HasValue).ToArray();
        var vr = employmentType == EmploymentType.Clt
            ? days.Where(x => x.VrSeconds.HasValue).ToArray() : [];
        var meta = employmentType == EmploymentType.Pj
            ? days.Where(x => x.BaseSeconds.HasValue).ToArray() : [];
        var comparable = days.Where(x => x.Counted && x.DeltaSeconds.HasValue).ToArray();
        return new(monday.Length == 0 ? null : monday.Sum(x => x.MondaySeconds!.Value),
            vr.Length == 0 ? null : vr.Sum(x => x.VrSeconds!.Value),
            meta.Length == 0 ? null : meta.Sum(x => x.BaseSeconds!.Value),
            comparable.Length == 0 ? null : comparable.Sum(x => x.DeltaSeconds!.Value),
            comparable.Length == 0 ? null : comparable.Sum(x => Math.Abs(x.DeltaSeconds!.Value)),
            days.Length, monday.Length, vr.Length, meta.Length, comparable.Length,
            days.Length - comparable.Length, comparable.Count(x => x.Issues.Contains("above_tolerance")));
    }

    private static bool IsWeekday(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    private static DateOnly PreviousWeekday(DateOnly today)
    {
        var day = today.AddDays(-1);
        while (!IsWeekday(day)) day = day.AddDays(-1);
        return day;
    }

    private static void ValidateRange(DateOnly from, DateOnly to, DateOnly today)
    {
        if (from > to || to > today || to.DayNumber - from.DayNumber > 365)
            throw new ArgumentOutOfRangeException(nameof(to));
    }

    private static IEnumerable<DateOnly> DatesInRange(DateOnly from, DateOnly to) =>
        Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays);

    private static List<TimeAnalysisDay> AnalyzeDays(IEnumerable<DateOnly> dates, DateTimeOffset cutoff,
        DateOnly today, TimeAnalysisRules rules, IEnumerable<WorkforceTimeRecord> records,
        bool sourcesComplete, EmploymentType employmentType)
    {
        if (rules.ToleranceMinutes < 0) throw new ArgumentOutOfRangeException(nameof(rules));
        // Snapshot retries must never count the same source session/day twice.
        var input = records.GroupBy(x => (x.Source, x.ExternalIdentityId, x.ExternalKey))
            .Select(group => group.MaxBy(x => x.LastSyncedAt)!)
            .Where(x => !x.IsRemoved).ToArray();
        var vrByDay = input.Where(x => x.Source == ExternalWorkforceSource.VrMais).ToLookup(x => x.WorkDate);
        var mondayRows = input.Where(x => x.Source == ExternalWorkforceSource.Monday).ToArray();
        var days = new List<TimeAnalysisDay>();
        foreach (var day in dates)
        {
            var issues = new HashSet<string>(StringComparer.Ordinal);
            var partial = day == today;
            var start = StartOfDay(day);
            var end = StartOfDay(day.AddDays(1));
            if (end > cutoff) end = cutoff;
            var vrRows = vrByDay[day].ToArray();
            long? vr = employmentType == EmploymentType.Pj ? null : vrRows.Length == 1 ? VrSeconds(vrRows[0], day, end, partial, issues) : null;
            long? monday = 0;
            foreach (var row in mondayRows)
            {
                if (row.StartedAt is not { } began)
                {
                    if (row.WorkDate == day) { issues.Add("incomplete"); monday = null; }
                    continue;
                }
                var stopped = row.EndedAt ?? cutoff;
                if (stopped < began)
                {
                    if (row.WorkDate == day) { issues.Add("incomplete"); monday = null; }
                    continue;
                }
                if (began >= end || stopped <= start) continue;
                if (row.EndedAt is null && row.State != "running")
                { issues.Add("incomplete"); monday = null; continue; }
                // Overnight work is disallowed. A session closed later still crossed the day's boundary.
                if (began < start || !partial && (row.EndedAt is null || stopped > end)) issues.Add("running_timer");
                var clippedStart = began > start ? began : start;
                var clippedEnd = stopped < end ? stopped : end;
                if (monday.HasValue) monday += Math.Max(0, (long)(clippedEnd - clippedStart).TotalSeconds);
            }
            if (!sourcesComplete) { vr = null; monday = null; issues.Add("incomplete"); }
            days.Add(Classify(day, vr, monday, partial, issues, employmentType, rules,
                mondayRows.Any(x => x.WorkDate == day), vrRows.Length > 0, HasVrActivity(vrRows)));
        }
        return days;
    }

    private static TimeAnalysisDay Classify(DateOnly day, long? vr, long? monday, bool partial,
        HashSet<string> issues, EmploymentType employmentType, TimeAnalysisRules rules,
        bool hasMonday, bool hasVr, bool hasVrActivity)
    {
        // An empty current day is still awaiting activity, even when a complete source read
        // explicitly reports zero. Neither CLT comparison nor the PJ daily target is settled.
        if (partial && !hasMonday && (employmentType == EmploymentType.Pj || !hasVrActivity))
            issues.Add("incomplete");
        var invalid = issues.Contains("odd_punches") || issues.Contains("running_timer") || issues.Contains("incomplete");
        string status;
        long? basis = null;
        long? delta = null;
        if (invalid || monday is null || employmentType == EmploymentType.Clt && hasVr && vr is null)
        {
            issues.Add("incomplete");
            status = issues.Contains("odd_punches") ? "odd_punches" : issues.Contains("running_timer") ? "running_timer" : "incomplete";
        }
        else if (employmentType == EmploymentType.Clt && !hasMonday && !hasVr) status = "folga";
        else if (employmentType == EmploymentType.Clt && !hasVr) status = "sem_ponto";
        else
        {
            basis = employmentType == EmploymentType.Pj ? (long)rules.PjDailyHours * 3600 : vr;
            delta = monday - basis;
            var limit = employmentType == EmploymentType.Pj ? rules.PjDailyLimitMinutes : rules.ToleranceMinutes;
            var outside = Math.Abs(delta.GetValueOrDefault()) > (long)limit * 60;
            status = employmentType == EmploymentType.Pj && !hasMonday ? "dia_morto" :
                outside ? "fora_do_limite" : "contado";
            if (outside) issues.Add("above_tolerance");
        }
        return new(day, vr, monday, delta, partial, issues.Order(StringComparer.Ordinal).ToArray())
        { Status = status, Counted = basis.HasValue, BaseSeconds = basis };
    }

    private static long? VrSeconds(WorkforceTimeRecord row, DateOnly day, DateTimeOffset cutoff,
        bool partial, HashSet<string> issues)
    {
        if (row.State == "missing") return null;
        if (row.DetailsJson is null) return partial ? null : row.DurationSeconds;
        try
        {
            using var document = JsonDocument.Parse(row.DetailsJson);
            if (!document.RootElement.TryGetProperty("timeCards", out var values) || values.ValueKind != JsonValueKind.Array)
                return partial ? null : row.DurationSeconds;
            var punches = new List<DateTimeOffset>();
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || !TimeOnly.TryParseExact(value.GetString(),
                    ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
                var instant = AtTime(day, time);
                if (punches.Count > 0 && instant <= punches[^1]) return null;
                punches.Add(instant);
            }
            if (!partial && punches.Count % 2 != 0) { issues.Add("odd_punches"); return null; }
            // A closed day's official VR total includes approved adjustments; punches validate its integrity.
            if (!partial) return row.DurationSeconds is >= 0 ? row.DurationSeconds : null;
            if (punches.Count == 0 && row.DurationSeconds != 0) return null;
            long seconds = 0;
            for (var index = 0; index < punches.Count; index += 2)
            {
                if (punches[index] >= cutoff) break;
                var finish = index + 1 < punches.Count ? punches[index + 1] : cutoff;
                if (finish > cutoff) finish = cutoff;
                seconds += (long)(finish - punches[index]).TotalSeconds;
            }
            return seconds;
        }
        catch (JsonException) { return null; }
    }
}
