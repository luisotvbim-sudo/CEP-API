using System.Net;
using System.Text.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace CepApi.UnitTests;

public sealed class VrMaisCurrentDayTests
{
    private static readonly DateOnly Today = new(2026, 10, 6);
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-10-06T11:00:00-03:00");

    [Theory]
    [InlineData("08:00,09:00", 3600, 3600)]
    [InlineData("08:00,09:00,10:00", 7200, null)]
    public async Task Current_punches_are_read_from_time_cards_and_calculated_at_cutoff(
        string times, long expectedSeconds, int? persistedSeconds)
    {
        var seen = new List<string>();
        using var client = new HttpClient(new ReportHandler(async request =>
        {
            seen.Add(request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var report = body.RootElement.GetProperty("report");
            Assert.Equal(42, report.GetProperty("employee_id").GetInt64());
            if (request.RequestUri.AbsolutePath.EndsWith("/time_cards"))
            {
                Assert.Equal("2026-10-06", report.GetProperty("start_date").GetString());
                Assert.Equal("2026-10-06", report.GetProperty("end_date").GetString());
                return TimeCards(times.Split(','));
            }
            return """{"data":[{"data":[]}]}""";
        }));
        var snapshot = await Source(client).FetchAsync(Today, Today, ["42"], TestContext.Current.CancellationToken);

        Assert.Equal(2, seen.Count);
        Assert.Contains(seen, path => path.EndsWith("/work_days"));
        Assert.Contains(seen, path => path.EndsWith("/time_cards"));
        var record = Assert.Single(snapshot.Records);
        Assert.Equal("partial", record.State);
        Assert.Equal(persistedSeconds, record.DurationSeconds);
        Assert.Equal(expectedSeconds, Analyze(record).VrSeconds);
    }

    [Fact]
    public async Task Closed_day_preserves_official_total_and_current_day_uses_raw_punches()
    {
        using var client = new HttpClient(new ReportHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/time_cards")
                ? TimeCards(["08:00", "09:00"])
                : """{"data":[{"data":[{"date":"2026-10-05","total_time":"07:30","time_cards":[{"csv_value":"08:00"},{"csv_value":"17:00"}]}]}]}""")));
        var snapshot = await Source(client).FetchAsync(Today.AddDays(-1), Today, ["42"], TestContext.Current.CancellationToken);

        var past = Assert.Single(snapshot.Records, x => x.WorkDate == Today.AddDays(-1));
        Assert.Equal(27000, past.DurationSeconds);
        Assert.Equal("reported", past.State);
        var current = Assert.Single(snapshot.Records, x => x.WorkDate == Today);
        Assert.Equal("partial", current.State);
        Assert.Equal(3600, current.DurationSeconds);
        Assert.Equal(3600, Analyze(current).VrSeconds);
    }

    [Fact]
    public async Task Valid_paired_fallback_persists_duration_for_the_next_days_history()
    {
        var day = new DateOnly(2026, 12, 10);
        var cutoff = DateTimeOffset.Parse("2026-12-10T22:18:00-03:00");
        using var client = new HttpClient(new ReportHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/time_cards")
                ? TimeCards(["08:45", "12:33", "13:39", "18:14"], day: day)
                : """{"data":[{"data":[]}]}""")));

        var snapshot = await Source(client, cutoff).FetchAsync(day, day, ["42"], TestContext.Current.CancellationToken);
        var record = Assert.Single(snapshot.Records);
        Assert.True(snapshot.Complete);
        Assert.Equal("partial", record.State);
        Assert.Equal(30180, record.DurationSeconds);
        var stored = new WorkforceTimeRecord
        {
            Source = ExternalWorkforceSource.VrMais, ExternalKey = record.ExternalKey, WorkDate = day,
            State = record.State, DurationSeconds = record.DurationSeconds, DetailsJson = record.DetailsJson
        };
        var result = TimeAnalysisEngine.SummarizeImportedDay(day, cutoff.AddDays(1), 30, [stored]);
        Assert.Equal(30180, result.VrSeconds);
        Assert.True(result.Counted);
    }

    [Theory]
    [InlineData(false, "partial")]
    [InlineData(true, "reported")]
    public async Task Work_day_without_official_total_uses_valid_pairs(bool closed, string expectedState)
    {
        var day = new DateOnly(2026, 12, 10);
        var cutoff = DateTimeOffset.Parse("2026-12-10T22:18:00-03:00").AddDays(closed ? 1 : 0);
        using var client = new HttpClient(new ReportHandler(_ => Task.FromResult("""
            {"data":[{"data":[{"date":"2026-12-10","total_time":null,"time_cards":[
                {"csv_value":"08:45"},{"csv_value":"12:33"},{"csv_value":"13:39"},{"csv_value":"18:14"}]}]}]}
            """)));
        var snapshot = await Source(client, cutoff).FetchAsync(day, day, ["42"], TestContext.Current.CancellationToken);

        var record = Assert.Single(snapshot.Records);
        Assert.Equal(expectedState, record.State);
        Assert.Equal(30180, record.DurationSeconds);
    }

    [Theory]
    [InlineData("08:00,invalid")]
    [InlineData("09:00,08:00")]
    [InlineData("08:00,08:00")]
    [InlineData("08:00,,09:00")]
    public async Task Invalid_work_day_punches_do_not_become_a_paired_duration(string times)
    {
        var rows = times.Split(',').Select(time => new { csv_value = time });
        var json = JsonSerializer.Serialize(new
        {
            data = new[] { new { data = new[] { new { date = "2026-10-06", total_time = (string?)null, time_cards = rows } } } }
        });
        using var client = new HttpClient(new ReportHandler(_ => Task.FromResult(json)));
        var snapshot = await Source(client).FetchAsync(Today, Today, ["42"], TestContext.Current.CancellationToken);

        var record = Assert.Single(snapshot.Records);
        Assert.Equal("unrecognized", record.State);
        Assert.Null(record.DurationSeconds);
        Assert.Null(Analyze(record).VrSeconds);
    }

    [Fact]
    public async Task Empty_time_card_report_keeps_current_day_unknown()
    {
        using var client = new HttpClient(new ReportHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/time_cards")
                ? """{"data":[]}"""
                : """{"data":[{"data":[]}]}""")));
        var snapshot = await Source(client).FetchAsync(Today, Today, ["42"], TestContext.Current.CancellationToken);
        var record = Assert.Single(snapshot.Records);
        Assert.Equal("missing", record.State);
        Assert.Null(Analyze(record).VrSeconds);
    }

    [Fact]
    public async Task Existing_current_work_day_is_preserved_without_fallback_request()
    {
        var calls = 0;
        using var client = new HttpClient(new ReportHandler(_ =>
        {
            calls++;
            return Task.FromResult("""{"data":[{"data":[{"date":"2026-10-06","total_time":"08:00","time_cards":[{"csv_value":"08:00"},{"csv_value":"09:00"}]}]}]}""");
        }));
        var snapshot = await Source(client).FetchAsync(Today, Today, ["42"], TestContext.Current.CancellationToken);

        Assert.Equal(1, calls);
        var record = Assert.Single(snapshot.Records);
        Assert.Equal("reported", record.State);
        Assert.Equal(28800, record.DurationSeconds);
        Assert.Equal(3600, Analyze(record).VrSeconds);
    }

    [Fact]
    public async Task Failed_current_fallback_preserves_past_records_and_marks_snapshot_incomplete()
    {
        using var client = new HttpClient(new ReportHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/time_cards")
                ? Task.FromException<string>(new HttpRequestException("fixture failure"))
                : Task.FromResult("""{"data":[{"data":[{"date":"2026-10-05","total_time":"07:30","time_cards":[{"csv_value":"08:00"},{"csv_value":"17:00"}]}]}]}""")));
        var snapshot = await Source(client).FetchAsync(Today.AddDays(-1), Today, ["42"], TestContext.Current.CancellationToken);

        Assert.False(snapshot.Complete);
        Assert.Equal(27000, Assert.Single(snapshot.Records, x => x.WorkDate == Today.AddDays(-1)).DurationSeconds);
        Assert.DoesNotContain(snapshot.Records, x => x.WorkDate == Today);
    }

    [Theory]
    [InlineData("Saída,Entrada")]
    [InlineData("Entrada,Entrada")]
    [InlineData("Indefinida,Saída")]
    [InlineData("2ª Entrada,1ª Saída")]
    public async Task Invalid_or_unknown_direction_is_not_inferred(string directions)
    {
        using var client = new HttpClient(new ReportHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/time_cards")
                ? TimeCards(["08:00", "09:00"], directions.Split(','))
                : """{"data":[{"data":[]}]}""")));
        var snapshot = await Source(client).FetchAsync(Today, Today, ["42"], TestContext.Current.CancellationToken);
        Assert.False(snapshot.Complete);
        Assert.Empty(snapshot.Records);
    }

    private static IExternalWorkforceTimeSource Source(HttpClient client, DateTimeOffset? cutoff = null) => new VrMaisDirectorySource(client,
        Options.Create(new WorkforceIntegrationOptions { VrMais = new() { Enabled = true, Token = "fixture-token" } }),
        new FixedClock(cutoff ?? Cutoff));

    private static TimeAnalysisDay Analyze(ExternalWorkforceTimeRecordSnapshot record)
    {
        var row = new WorkforceTimeRecord
        {
            Source = ExternalWorkforceSource.VrMais,
            ExternalKey = record.ExternalKey,
            WorkDate = record.WorkDate,
            State = record.State,
            DurationSeconds = record.DurationSeconds,
            DetailsJson = record.DetailsJson
        };
        return Assert.Single(TimeAnalysisEngine.Analyze(Today, Today, Cutoff, 30, [row], true).Days);
    }

    private static string TimeCards(string[] times, string[]? directions = null, DateOnly? day = null)
    {
        directions ??= times.Select((_, i) => $"{i / 2 + 1}ª {(i % 2 == 0 ? "Entrada" : "Saída")}").ToArray();
        var rows = times.Select((time, i) => new { date = (day ?? Today).ToString("yyyy-MM-dd"), time, time_card_index = directions[i] });
        return JsonSerializer.Serialize(new { data = new object[] { new object[] { new { data = rows } } } });
    }

    private sealed class FixedClock(DateTimeOffset cutoff) : IClock
    {
        public DateTimeOffset UtcNow => cutoff;
    }

    private sealed class ReportHandler(Func<HttpRequestMessage, Task<string>> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => new(HttpStatusCode.OK) { Content = new StringContent(await response(request)) };
    }
}
