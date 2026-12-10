using System.Globalization;
using System.Text.Json;

namespace CepApi.Domain;

public enum PunchJustificationState { Pendente, Ajustada, NaoAjustada }

public sealed class PunchJustification
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid WorkforcePersonId { get; set; }
    public Guid UserId { get; set; }
    public DateOnly Date { get; set; }
    public TimeOnly Time { get; set; }
    public PunchJustificationState State { get; set; } = PunchJustificationState.Pendente;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public bool NoticeCreated { get; set; }
}

public static class PunchJustificationRules
{
    public static bool Counts(PunchJustification item, DateTimeOffset now) =>
        item.State == PunchJustificationState.Pendente && now < item.ExpiresAt;

    public static bool MatchesVr(PunchJustification item, IEnumerable<TimeOnly> punches) =>
        punches.Any(punch => Math.Abs((punch.ToTimeSpan() - item.Time.ToTimeSpan()).TotalMinutes) <= 30);

    public static IReadOnlyList<TimeOnly>? ParseVrPunches(string? json)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("timeCards", out var values) || values.ValueKind != JsonValueKind.Array)
                return null;
            var result = new List<TimeOnly>();
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || !TimeOnly.TryParseExact(value.GetString(),
                        ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    return null;
                result.Add(time);
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    public static IReadOnlyList<WorkforceTimeRecord> Apply(IEnumerable<WorkforceTimeRecord> records,
        IEnumerable<PunchJustification> justifications, Guid organizationId, Guid vrIdentityId,
        DateTimeOffset now)
    {
        var result = records.ToList();
        foreach (var group in justifications.Where(x => Counts(x, now)).GroupBy(x => x.Date))
        {
            var existing = result.SingleOrDefault(x => x.Source == ExternalWorkforceSource.VrMais && x.WorkDate == group.Key);
            var official = ParseVrPunches(existing?.DetailsJson);
            if (existing is not null && official is null) continue;
            var punches = (official ?? []).Concat(group.Select(x => x.Time)).Order().ToArray();
            if (punches.Distinct().Count() != punches.Length) continue;
            long? seconds = punches.Length % 2 == 0 ? 0 : null;
            if (seconds is not null)
                for (var index = 0; index < punches.Length; index += 2)
                    seconds += (long)(punches[index + 1] - punches[index]).TotalSeconds;
            var json = JsonSerializer.Serialize(new { timeCards = punches.Select(x => x.ToString("HH:mm:ss")).ToArray() });
            var replacement = new WorkforceTimeRecord
            {
                OrganizationId = organizationId, ExternalIdentityId = vrIdentityId,
                Source = ExternalWorkforceSource.VrMais, ExternalKey = $"justified:{group.Key:yyyyMMdd}",
                WorkDate = group.Key, State = "justified", DetailsJson = json,
                DurationSeconds = seconds is null ? null : (int)seconds,
                LastSyncedAt = existing?.LastSyncedAt ?? now
            };
            if (existing is not null) result.Remove(existing);
            result.Add(replacement);
        }
        return result;
    }
}
