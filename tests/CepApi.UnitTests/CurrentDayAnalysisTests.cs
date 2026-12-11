using CepApi.Application;
using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class CurrentDayAnalysisTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-12-11T00:44:00-03:00");

    [Theory]
    [InlineData("reported", 0)]
    [InlineData("partial", 0)]
    [InlineData("partial", null)]
    [InlineData("missing", null)]
    public void Empty_vr_snapshot_does_not_turn_today_into_a_comparison(string state, int? seconds)
    {
        WorkforceTimeRecord[] rows = [new()
        {
            Source = ExternalWorkforceSource.VrMais, ExternalKey = "vr:today", WorkDate = Today,
            State = state, DurationSeconds = seconds, DetailsJson = "{\"timeCards\":[]}"
        }];
        var live = TimeAnalysisEngine.Analyze(Today, Today, Cutoff, 30, rows, true);
        AssertAwaitingData(Assert.Single(live.Days));
        Assert.Null(live.DeltaSeconds);
        Assert.Null(live.MondaySeconds);
        Assert.Equal(0, live.DiasContados);
        var imported = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(Today, Today,
            Cutoff, 30, rows, useStoredToday: true, vrCovered: _ => true));
        AssertAwaitingData(imported);
        Assert.Equal(0, imported.MondaySeconds);

        var response = new TimeAnalysisResponse(Today, Today, Cutoff, 30, live.Days,
            live.VrSeconds, live.MondaySeconds, live.DeltaSeconds, live.AbsoluteDivergenceSeconds,
            live.HasIssues, Guid.NewGuid(),
            [new(ExternalWorkforceSource.Monday, "complete", null, Cutoff),
             new(ExternalWorkforceSource.VrMais, "complete", null, Cutoff)]);
        var overview = PersonalOverviewProjection.FromAnalysis(AnalysisPeriod.Daily, response, []);
        Assert.Equal(PersonalOverviewStatus.Incomplete, overview.Status);
        Assert.Equal(PersonalOverviewStatus.Incomplete, Assert.Single(overview.AttentionDays).Status);
    }

    [Theory]
    [InlineData(EmploymentType.Clt)]
    [InlineData(EmploymentType.Pj)]
    public void No_records_today_is_incomplete_even_with_complete_sources(EmploymentType type)
    {
        AssertAwaitingData(Assert.Single(TimeAnalysisEngine.Analyze(Today, Today, Cutoff,
            30, [], true, type).Days));
        AssertAwaitingData(Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(Today, Today,
            Cutoff, 30, [], type, useStoredToday: true, vrCovered: _ => true)));
    }

    [Fact]
    public void First_punch_at_cutoff_is_activity_even_before_elapsed_work()
    {
        var result = TimeAnalysisEngine.Analyze(Today, Today, Cutoff, 30,
            [new()
            {
                Source = ExternalWorkforceSource.VrMais, ExternalKey = "vr:first", WorkDate = Today,
                State = "partial", DetailsJson = "{\"timeCards\":[\"00:44\"]}"
            }], true);
        var day = Assert.Single(result.Days);
        Assert.True(day.Counted);
        Assert.Equal(0, day.DeltaSeconds);
        Assert.Empty(day.Issues);
    }

    [Theory]
    [InlineData("2026-12-11T00:44:00-03:00")]
    [InlineData("2026-12-11T03:44:00Z")]
    public void Previous_business_day_stays_closed_when_refresh_covers_it_and_empty_today(string cutoffText)
    {
        var cutoff = DateTimeOffset.Parse(cutoffText);
        var today = TimeAnalysisEngine.LocalDate(cutoff);
        var period = WorkforceHistoryPolicy.IncludePreviousBusinessDay((today, today), []);
        WorkforceTimeRecord[] rows = [new()
        {
            Source = ExternalWorkforceSource.VrMais, ExternalKey = "vr:closed", WorkDate = period.From,
            State = "missing", DurationSeconds = null, DetailsJson = "{\"timeCards\":[]}"
        }];

        var days = TimeAnalysisEngine.SummarizeImportedDays(period.From, period.To, cutoff, 30,
            rows, useStoredToday: true, vrCovered: day => day >= period.From && day <= period.To);
        var closed = Assert.Single(days, day => day.Day == period.From);
        Assert.Equal(new DateOnly(2026, 12, 10), closed.Day);
        Assert.Equal("folga", closed.Status);
        Assert.False(closed.Partial);
        Assert.False(closed.Counted);
        Assert.Equal(0, closed.VrSeconds);
        Assert.Null(closed.DeltaSeconds);
        Assert.Empty(closed.Issues);
        AssertAwaitingData(Assert.Single(days, day => day.Day == today));

        var uncovered = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(period.From, period.From,
            cutoff, 30, rows, useStoredToday: true, vrCovered: day => day == today));
        Assert.Equal("incomplete", uncovered.Status);
        Assert.False(uncovered.Partial);
        Assert.Null(uncovered.VrSeconds);
        Assert.False(uncovered.Counted);
    }

    [Fact]
    public void Closed_partial_snapshot_with_valid_pairs_keeps_its_known_duration()
    {
        var yesterday = Today.AddDays(-1);
        var day = Assert.Single(TimeAnalysisEngine.SummarizeImportedDays(yesterday, yesterday,
            Cutoff, 30, [new()
            {
                Source = ExternalWorkforceSource.VrMais, ExternalKey = "vr:yesterday", WorkDate = yesterday,
                State = "partial", DurationSeconds = 30180,
                DetailsJson = "{\"timeCards\":[\"08:45\",\"12:33\",\"13:39\",\"18:14\"]}"
            }]));
        Assert.False(day.Partial);
        Assert.True(day.Counted);
        Assert.Equal(30180, day.VrSeconds);
        Assert.Equal(-30180, day.DeltaSeconds);
        Assert.DoesNotContain("incomplete", day.Issues);
    }

    private static void AssertAwaitingData(TimeAnalysisDay day)
    {
        Assert.True(day.Partial);
        Assert.Equal("incomplete", day.Status);
        Assert.False(day.Counted);
        Assert.Null(day.BaseSeconds);
        Assert.Null(day.DeltaSeconds);
        Assert.Contains("incomplete", day.Issues);
        Assert.DoesNotContain("above_tolerance", day.Issues);
    }
}
