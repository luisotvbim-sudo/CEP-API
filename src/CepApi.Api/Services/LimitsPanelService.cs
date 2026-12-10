using System.Data;
using System.Text.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Services;

public sealed record PanelNoticeCandidate(Guid PersonId, Guid UserId, string Name,
    string Message, TimeAnalysisResponse Analysis);

public sealed class LimitsPanelService(AppDbContext db)
{
    private IQueryable<WorkforcePerson> ActivePeople(Guid organizationId) =>
        db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId && x.IsActive);

    public async Task<IReadOnlyList<PanelNoticeCandidate>> NoticeCandidatesAsync(Guid organizationId,
        EmploymentType type, DateOnly from, DateOnly to, DateTimeOffset now, Guid? personId,
        string? criterion, CancellationToken ct)
    {
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(ct);
        var holidays = await Holidays(from, to, ct);
        var people = (await ActivePeople(organizationId).Where(x => x.UserId != null &&
            (!personId.HasValue || x.Id == personId) &&
            db.Users.Any(u => u.Id == x.UserId && u.Status == UserStatus.Active && u.OrganizationId == organizationId))
            .ToListAsync(ct)).Where(x => EmploymentTypeResolver.Resolve(x) == type).ToArray();
        var records = await Records(organizationId, people, from, to, ct);
        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var result = new List<PanelNoticeCandidate>();
        foreach (var person in people)
        {
            var personRecords = byIdentity[person.MondayIdentityId].Concat(
                person.VrMaisIdentityId is { } vrId ? byIdentity[vrId] : []);
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
                personRecords, type, holidays, settings.Rules(), useStoredToday: true);
            var total = TimeAnalysisEngine.Aggregate(from, to, now, settings.Rules(), days);
            if (!personId.HasValue && !(criterion == "saldo" ? Math.Abs(total.SaldoPercentual ?? 0) > settings.LimiteIndice :
                total.AcimaDivergencia)) continue;
            var rules = type == EmploymentType.Pj ? settings.Rules() with
                { PjWeeklyHours = days.Count * settings.PjDailyHours } : settings.Rules();
            var message = TimeNoticeMessage.Create(total, type, null, rules);
            if (message is null) continue;
            result.Add(new PanelNoticeCandidate(person.Id, person.UserId!.Value, person.DisplayName,
                message, new TimeAnalysisResponse(from, to, now, settings.ToleranceMinutes, days,
                    total.VrSeconds, total.MondaySeconds, total.DeltaSeconds,
                    total.AbsoluteDivergenceSeconds, total.HasIssues, settings.Version, [])
                {
                    EmploymentType = type, BaseSeconds = total.BaseSeconds,
                    SaldoPercentual = total.SaldoPercentual, DivergenciaPercentual = total.DivergenciaPercentual,
                    LimiteIndice = total.LimiteIndice, AcimaSaldo = total.AcimaSaldo,
                    AcimaDivergencia = total.AcimaDivergencia, DiasContados = total.DiasContados,
                    Folgas = total.Folgas, SemPonto = total.SemPonto, DiasMortos = total.DiasMortos,
                    DiasForaDoLimite = total.DiasForaDoLimite, SemanasForaDoLimite = total.SemanasForaDoLimite
                }));
        }
        return result;
    }

    public async Task<LimitsPanelResponse> ReadAsync(Guid organizationId, EmploymentType type,
        DateOnly from, DateOnly to, DateTimeOffset now, string? sort, bool descending,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var holidays = await Holidays(from, to, cancellationToken);
        var people = (await ActivePeople(organizationId).ToListAsync(cancellationToken))
            .Where(x => EmploymentTypeResolver.Resolve(x) == type).ToArray();
        var records = await Records(organizationId, people, from, to, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var rows = people.Select(person =>
        {
            var personRecords = byIdentity[person.MondayIdentityId].Concat(
                person.VrMaisIdentityId is { } vrId ? byIdentity[vrId] : []);
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
                personRecords, type, holidays, settings.Rules(), useStoredToday: true);
            var total = TimeAnalysisEngine.Aggregate(from, to, now, settings.Rules(), days);
            return new LimitsPanelPersonResponse(person.Id, person.DisplayName, total.MondaySeconds,
                type == EmploymentType.Clt ? total.VrSeconds : null,
                type == EmploymentType.Pj ? total.BaseSeconds : null, total.DeltaSeconds,
                total.SaldoPercentual, total.DivergenciaPercentual, total.AcimaSaldo,
                total.AcimaDivergencia, total.DiasForaDoLimite, total.DiasContados,
                total.Folgas, total.SemPonto, total.DiasMortos, days.Count(x => x.Partial),
                type == EmploymentType.Pj ? total.SemanasForaDoLimite : 0);
        }).ToArray();
        var sorted = Sort(rows, sort, descending);
        return new(from, to, type, settings.LimiteIndice, rows.Length,
            rows.Count(x => x.AcimaSaldo), rows.Count(x => x.AcimaDivergencia),
            records.Count == 0 ? null : records.Max(x => x.LastSyncedAt), sorted);
    }

    public async Task<LimitsPanelDaysResponse?> ReadDaysAsync(Guid organizationId, Guid personId,
        DateOnly from, DateOnly to, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var person = await ActivePeople(organizationId).SingleOrDefaultAsync(x => x.Id == personId, cancellationToken);
        if (person is null) return null;
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(cancellationToken);
        var holidays = await Holidays(from, to, cancellationToken);
        var records = await Records(organizationId, [person], from, to, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var type = EmploymentTypeResolver.Resolve(person);
        var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
            records, type, holidays, settings.Rules(), useStoredToday: true);
        var byDay = records.ToLookup(x => x.WorkDate);
        return new(person.Id, person.DisplayName, type, from, to,
            records.Count == 0 ? null : records.Max(x => x.LastSyncedAt), days.Select(day =>
            {
                var dayRecords = byDay[day.Day];
                var tasks = dayRecords.Where(x => x.Source == ExternalWorkforceSource.Monday)
                    .OrderBy(x => x.StartedAt).Select(x => new LimitsPanelMondayTask(x.Title,
                        x.DurationSeconds, x.StartedAt, x.EndedAt, x.State == "running")).ToArray();
                var vr = type == EmploymentType.Clt ? dayRecords.FirstOrDefault(x => x.Source == ExternalWorkforceSource.VrMais) : null;
                return new LimitsPanelDayResponse(day.Day, day.Status, day.Partial, day.Counted,
                    day.MondaySeconds, day.VrSeconds, type == EmploymentType.Pj ? day.BaseSeconds : null,
                    day.DeltaSeconds, day.Issues, tasks,
                    vr is null ? null : new LimitsPanelVrPunches(Punches(vr.DetailsJson), vr.DurationSeconds));
            }).ToArray());
    }

    private Task<List<TimeHoliday>> Holidays(DateOnly from, DateOnly to, CancellationToken ct) =>
        db.Set<TimeControlHoliday>().AsNoTracking().Where(x => x.Date >= from && x.Date <= to)
            .Select(x => new TimeHoliday(x.Date, x.Name, x.Type, x.CountsAsHoliday)).ToListAsync(ct);

    private async Task<List<WorkforceTimeRecord>> Records(Guid organizationId, WorkforcePerson[] people,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var mondayIds = people.Select(x => x.MondayIdentityId).ToArray();
        var vrIds = people.Select(x => x.VrMaisIdentityId).ToArray();
        return await db.WorkforceTimeRecords.AsNoTracking().Where(x => x.OrganizationId == organizationId &&
            x.WorkDate >= from && x.WorkDate <= to && !x.IsRemoved &&
            (mondayIds.Contains(x.ExternalIdentityId) || vrIds.Contains(x.ExternalIdentityId)))
            .ToListAsync(ct);
    }

    private static IReadOnlyList<TimeOnly>? Punches(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("timeCards", out var values) || values.ValueKind != JsonValueKind.Array)
                return null;
            var result = new List<TimeOnly>();
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || !TimeOnly.TryParse(value.GetString(), out var time)) return null;
                result.Add(time);
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    private static IReadOnlyList<LimitsPanelPersonResponse> Sort(LimitsPanelPersonResponse[] rows,
        string? sort, bool descending)
    {
        Func<LimitsPanelPersonResponse, IComparable?> key = sort switch
        {
            "name" => x => x.Name,
            "mondaySeconds" => x => x.MondaySeconds,
            "vrSeconds" => x => x.VrSeconds,
            "metaSeconds" => x => x.MetaSeconds,
            "deltaSeconds" => x => x.DeltaSeconds,
            "saldoPercentual" => x => x.SaldoPercentual,
            "divergenciaPercentual" or null => x => x.DivergenciaPercentual,
            "acimaSaldo" => x => x.AcimaSaldo,
            "acimaDivergencia" => x => x.AcimaDivergencia,
            "diasForaDoLimite" => x => x.DiasForaDoLimite,
            "diasContados" => x => x.DiasContados,
            "folgas" => x => x.Folgas,
            "semPonto" => x => x.SemPonto,
            "diasMortos" => x => x.DiasMortos,
            "parciais" => x => x.Parciais,
            "semanasForaDoLimite" => x => x.SemanasForaDoLimite,
            _ => throw new ArgumentOutOfRangeException(nameof(sort))
        };
        var ordered = descending ? rows.OrderByDescending(key) : rows.OrderBy(key);
        return ordered.ThenBy(x => x.Name).ThenBy(x => x.Id).ToArray();
    }
}
