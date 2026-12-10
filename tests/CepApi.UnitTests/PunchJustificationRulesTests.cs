using CepApi.Domain;

namespace CepApi.UnitTests;

public sealed class PunchJustificationRulesTests
{
    private static readonly DateOnly Day = new(2026, 12, 9);
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-12-09T12:00:00Z");

    [Fact]
    public void Pending_punch_counts_before_48_hours_and_expires_at_boundary()
    {
        var first = Justification("08:00");
        var second = Justification("17:00");
        var records = PunchJustificationRules.Apply([Monday()], [first, second], Guid.NewGuid(),
            Guid.NewGuid(), Created.AddHours(47));
        var day = TimeAnalysisEngine.SummarizeImportedDays(Day, Day, Created.AddHours(47), 30,
            records, useStoredToday: true).Single();
        Assert.Equal(9 * 3600, day.VrSeconds);
        Assert.Equal(-3600, day.DeltaSeconds);
        Assert.True(day.Counted);
        Assert.DoesNotContain(records, x => x.Source == ExternalWorkforceSource.VrMais &&
            x.ExternalKey != "justified:20261209");
        Assert.False(PunchJustificationRules.Counts(first, Created.AddHours(48)));
        var expired = PunchJustificationRules.Apply([Monday()], [first, second], Guid.NewGuid(),
            Guid.NewGuid(), Created.AddHours(48));
        Assert.DoesNotContain(expired, x => x.Source == ExternalWorkforceSource.VrMais);
    }

    [Theory]
    [InlineData("08:30", true)]
    [InlineData("07:30", true)]
    [InlineData("08:31", false)]
    [InlineData("07:29", false)]
    public void Vr_match_uses_inclusive_thirty_minutes(string vrTime, bool expected)
    {
        Assert.Equal(expected, PunchJustificationRules.MatchesVr(Justification("08:00"),
            [TimeOnly.Parse(vrTime)]));
    }

    [Theory]
    [InlineData(PunchJustificationState.Ajustada)]
    [InlineData(PunchJustificationState.NaoAjustada)]
    public void Resolved_justifications_never_count(PunchJustificationState state)
    {
        var item = Justification("08:00");
        item.State = state;
        Assert.False(PunchJustificationRules.Counts(item, Created.AddHours(1)));
    }

    private static PunchJustification Justification(string time) => new()
    {
        Date = Day, Time = TimeOnly.Parse(time), CreatedAt = Created,
        ExpiresAt = Created.AddHours(48)
    };

    private static WorkforceTimeRecord Monday() => new()
    {
        Source = ExternalWorkforceSource.Monday, ExternalKey = "m", WorkDate = Day,
        State = "closed", DurationSeconds = 8 * 3600,
        StartedAt = DateTimeOffset.Parse("2026-12-09T08:00:00-03:00"),
        EndedAt = DateTimeOffset.Parse("2026-12-09T16:00:00-03:00")
    };
}
