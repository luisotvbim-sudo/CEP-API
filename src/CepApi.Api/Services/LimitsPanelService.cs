using System.Data;
using System.Text.Json;
using CepApi.Application;
using CepApi.Domain;
using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CepApi.Api.Services;

public sealed record PanelNoticeCandidate(Guid PersonId, Guid UserId, string Name,
    string Message, TimeAnalysisResponse Analysis);
public sealed record PanelNoticeSelection(IReadOnlyList<PanelNoticeCandidate> Recipients,
    IReadOnlyList<PanelNoticeExcludedItem> Excluded);

public sealed class LimitsPanelService(AppDbContext db)
{
    private IQueryable<WorkforcePerson> ActivePeople(Guid organizationId) =>
        db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId && x.IsActive);

    public async Task<PanelNoticeSelection> NoticeCandidatesAsync(Guid organizationId,
        EmploymentType type, DateOnly from, DateOnly to, DateTimeOffset now, Guid? personId,
        string? criterion, CancellationToken ct)
    {
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(ct);
        var holidays = await Holidays(from, to, ct);
        var people = (await db.WorkforcePeople.AsNoTracking().Where(x => x.OrganizationId == organizationId &&
            (!personId.HasValue ? x.IsActive : x.Id == personId))
            .ToListAsync(ct)).Where(x => EmploymentTypeResolver.Resolve(x) == type)
            .OrderBy(x => x.DisplayName).ThenBy(x => x.Id).ToArray();
        var userIds = people.Where(x => x.UserId.HasValue).Select(x => x.UserId!.Value).ToArray();
        var activeUsers = (await db.Users.AsNoTracking().Where(x => userIds.Contains(x.Id) &&
            x.OrganizationId == organizationId && x.Status == UserStatus.Active)
            .Select(x => x.Id).ToListAsync(ct)).ToHashSet();
        var personIds = people.Select(x => x.Id).ToArray();
        var pendingInvitations = (await db.Set<Invitation>().AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.WorkforcePersonId.HasValue &&
                personIds.Contains(x.WorkforcePersonId.Value) && x.AcceptedAt == null && x.RevokedAt == null)
            .Select(x => x.WorkforcePersonId!.Value).ToListAsync(ct)).ToHashSet();
        var records = await Records(organizationId, people, from, to, ct);
        var coverage = await VrCoverage(organizationId, people, from, to, ct);
        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var result = new List<PanelNoticeCandidate>();
        var excluded = new List<PanelNoticeExcludedItem>();
        foreach (var person in people)
        {
            var reason = !person.IsActive ? "removido" :
                person.UserId is { } userId && activeUsers.Contains(userId) ? null :
                pendingInvitations.Contains(person.Id) ? "convite_pendente" : "sem_conta";
            var personRecords = byIdentity[person.MondayIdentityId].Concat(
                person.VrMaisIdentityId is { } vrId ? byIdentity[vrId] : []);
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
                personRecords, type, holidays, settings.Rules(), useStoredToday: true,
                vrCovered: Covered(coverage, person.Id));
            var total = TimeAnalysisEngine.Aggregate(from, to, now, settings.Rules(), days);
            if (reason is not null && personId.HasValue)
            {
                excluded.Add(new PanelNoticeExcludedItem(person.Id, person.DisplayName, reason));
                continue;
            }
            var withinIndex = !(criterion switch
            {
                "saldo" => Math.Abs(total.SaldoPercentual ?? 0) > settings.LimiteIndice,
                "faltou_lancar" => total.DeltaSeconds < 0 && total.DiasForaDoLimite > 0,
                _ => total.AcimaDivergencia
            });
            if (personId.HasValue && withinIndex)
            {
                excluded.Add(new PanelNoticeExcludedItem(person.Id, person.DisplayName,
                    total.BaseSeconds > 0 ? "dentro_do_indice" : "sem_problema"));
                continue;
            }
            if (!personId.HasValue && withinIndex) continue;
            var rules = type == EmploymentType.Pj ? settings.Rules() with
                { PjWeeklyHours = days.Count * settings.PjDailyHours } : settings.Rules();
            var message = TimeNoticeMessage.Create(total, type, null, rules);
            if (message is null)
            {
                if (personId.HasValue) excluded.Add(new PanelNoticeExcludedItem(person.Id, person.DisplayName, "sem_problema"));
                continue;
            }
            if (reason is not null)
            {
                excluded.Add(new PanelNoticeExcludedItem(person.Id, person.DisplayName, reason));
                continue;
            }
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
        return new(result, excluded);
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
        var coverage = await VrCoverage(organizationId, people, from, to, cancellationToken);
        var justifications = await Justifications(people, from, to, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var byIdentity = records.ToLookup(x => x.ExternalIdentityId);
        var personDays = new List<TimeAnalysisDay>();
        var rows = people.Select(person =>
        {
            var personRecords = EffectiveRecords(person,
                byIdentity[person.MondayIdentityId].Concat(
                    person.VrMaisIdentityId is { } vrId ? byIdentity[vrId] : []),
                justifications.Where(x => x.WorkforcePersonId == person.Id), now);
            var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
                personRecords, type, holidays, settings.Rules(), useStoredToday: true,
                vrCovered: Covered(coverage, person.Id));
            personDays.AddRange(days);
            var total = TimeAnalysisEngine.Aggregate(from, to, now, settings.Rules(), days);
            return new LimitsPanelPersonResponse(person.Id, person.DisplayName, total.MondaySeconds,
                type == EmploymentType.Clt ? total.VrSeconds : null,
                type == EmploymentType.Pj ? total.BaseSeconds : null, total.DeltaSeconds,
                total.SaldoPercentual, total.DivergenciaPercentual, total.AcimaSaldo,
                total.AcimaDivergencia, total.DiasForaDoLimite, total.DiasContados,
                total.Folgas, total.SemPonto, total.DiasMortos, days.Count(x => x.Partial),
                type == EmploymentType.Pj ? total.SemanasForaDoLimite : 0,
                justifications.Count(x => x.WorkforcePersonId == person.Id && x.State == PunchJustificationState.NaoAjustada));
        }).ToArray();
        var sorted = Sort(rows, sort, descending);
        return new(from, to, type, settings.LimiteIndice, rows.Length,
            rows.Count(x => x.AcimaSaldo), rows.Count(x => x.AcimaDivergencia),
            records.Count == 0 ? null : records.Max(x => x.LastSyncedAt), sorted,
            LimitsPanelSummaryResponse.From(TimeAnalysisEngine.SummarizeSelection(personDays, type)),
            rows.Sum(x => x.NaoAjustadas));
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
        var coverage = await VrCoverage(organizationId, [person], from, to, cancellationToken);
        var justifications = await Justifications([person], from, to, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var type = EmploymentTypeResolver.Resolve(person);
        var effective = EffectiveRecords(person, records, justifications, now);
        var days = TimeAnalysisEngine.SummarizeImportedDays(from, to, now, settings.ToleranceMinutes,
            effective, type, holidays, settings.Rules(), useStoredToday: true,
            vrCovered: Covered(coverage, person.Id));
        var byDay = records.ToLookup(x => x.WorkDate);
        return new(person.Id, person.DisplayName, type, from, to,
            records.Count == 0 ? null : records.Max(x => x.LastSyncedAt), days.Select(day =>
            {
                var dayRecords = byDay[day.Day];
                var tasks = TimeAnalysisEngine.MondaySessions(day.Day, now, dayRecords)
                    .Select(x => new LimitsPanelMondayTask(x.Title, x.DurationSeconds,
                        x.StartedAt, x.EndedAt, x.Running, x.Url)).ToArray();
                return new LimitsPanelDayResponse(day.Day, day.Status, day.Partial, day.Counted,
                    day.MondaySeconds, day.VrSeconds, type == EmploymentType.Pj ? day.BaseSeconds : null,
                    day.DeltaSeconds, day.Issues, tasks,
                    type != EmploymentType.Clt ? null : new LimitsPanelVrPunches(
                        Punches(effective.FirstOrDefault(x => x.WorkDate == day.Day && x.Source == ExternalWorkforceSource.VrMais)?.DetailsJson),
                        day.VrSeconds,
                        Punches(effective.FirstOrDefault(x => x.WorkDate == day.Day && x.Source == ExternalWorkforceSource.VrMais)?.DetailsJson)?
                            .Select(time => new LimitsPanelPunch(time, justifications.Any(x => x.Date == day.Day &&
                                x.Time == time && PunchJustificationRules.Counts(x, now)))).ToArray()),
                    settings.ToleranceMinutes * 60);
            }).ToArray());
    }

    public async Task<PersonalTimeDaysResponse?> ReadPersonalDaysAsync(Guid organizationId, Guid userId,
        DateOnly from, DateOnly to, DateTimeOffset now, CancellationToken ct)
    {
        var person = await ActivePeople(organizationId).SingleOrDefaultAsync(x => x.UserId == userId, ct);
        if (person is null) return null;
        var weekFrom = TimeAnalysisEngine.ResolvePeriod(AnalysisPeriod.Weekly, now).From;
        var detail = await ReadDaysAsync(organizationId, person.Id, from, to, now, ct);
        if (detail is null) return null;
        var weekTo = TimeAnalysisEngine.LocalDate(now);
        var settings = await db.Set<TimeControlSettings>().AsNoTracking().SingleAsync(ct);
        var records = await Records(organizationId, [person], weekFrom, weekTo, ct);
        var coverage = await VrCoverage(organizationId, [person], weekFrom, weekTo, ct);
        var justifications = await Justifications([person], weekFrom, weekTo, ct);
        var holidays = await Holidays(weekFrom, weekTo, ct);
        var effective = EffectiveRecords(person, records, justifications, now);
        var days = TimeAnalysisEngine.SummarizeImportedDays(weekFrom, weekTo, now,
            settings.ToleranceMinutes, effective, EmploymentTypeResolver.Resolve(person), holidays,
            settings.Rules(), useStoredToday: true, vrCovered: Covered(coverage, person.Id));
        var week = TimeAnalysisEngine.Aggregate(weekFrom, weekTo, now, settings.Rules(), days);
        var type = EmploymentTypeResolver.Resolve(person);
        return new(person.Id, detail.Type, from, to, detail.AtualizadoEm,
            new PersonalWeekResponse(weekFrom, weekTo, weekTo.DayOfWeek is not
                (DayOfWeek.Friday or DayOfWeek.Saturday or DayOfWeek.Sunday) ||
                days.Any(x => x.Partial), week.MondaySeconds,
                type == EmploymentType.Clt ? week.VrSeconds : null,
                type == EmploymentType.Pj ? (long)settings.PjWeeklyHours * 3600 : null,
                type == EmploymentType.Clt ? week.DeltaSeconds : null,
                days.Any(x => x.Day == weekTo && x.Counted)),
            detail.Days.Where(x => x.Day >= from && x.Day <= to).ToArray());
    }

    private static IReadOnlyList<WorkforceTimeRecord> EffectiveRecords(WorkforcePerson person,
        IEnumerable<WorkforceTimeRecord> records, IEnumerable<PunchJustification> justifications, DateTimeOffset now)
    {
        var input = records.ToArray();
        return EmploymentTypeResolver.Resolve(person) == EmploymentType.Clt && person.VrMaisIdentityId is { } id
            ? PunchJustificationRules.Apply(input, justifications, person.OrganizationId, id, now) : input;
    }

    private async Task<List<PunchJustification>> Justifications(WorkforcePerson[] people,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var ids = people.Select(x => x.Id).ToArray();
        return await db.PunchJustifications.AsNoTracking().Where(x => ids.Contains(x.WorkforcePersonId) &&
            x.Date >= from && x.Date <= to).ToListAsync(ct);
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

    private Task<List<WorkforceSyncPersonCoverage>> VrCoverage(Guid organizationId, WorkforcePerson[] people,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var ids = people.Select(x => x.Id).ToArray();
        return db.WorkforceSyncPersonCoverages.AsNoTracking().Where(x => x.OrganizationId == organizationId &&
            ids.Contains(x.WorkforcePersonId) && x.Source == ExternalWorkforceSource.VrMais &&
            x.CoverageFrom <= to && x.CoverageTo >= from).ToListAsync(ct);
    }

    private static Func<DateOnly, bool> Covered(IReadOnlyList<WorkforceSyncPersonCoverage> coverage, Guid personId) =>
        day => coverage.Any(x => x.WorkforcePersonId == personId && x.CoverageFrom <= day && x.CoverageTo >= day);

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
