using System.ComponentModel.DataAnnotations;
using CepApi.Domain;

namespace CepApi.Application;

public sealed record TimeSettingsResponse(int ToleranceMinutes, string TimeZoneId, bool AutomaticEnabled, Guid Version, DateTimeOffset UpdatedAt, Guid? UpdatedByUserId,
    int PjDailyHours, int PjDailyLimitMinutes, int PjWeeklyHours, int PjWeeklyLimitMinutes, decimal LimiteIndice);
public sealed record UpdateTimeSettingsRequest(Guid Version, [Range(0, 1440)] int ToleranceMinutes, bool AutomaticEnabled,
    [Range(1, 24)] int? PjDailyHours = null, [Range(0, 1440)] int? PjDailyLimitMinutes = null,
    [Range(1, 168)] int? PjWeeklyHours = null, [Range(0, 10080)] int? PjWeeklyLimitMinutes = null,
    [Range(0, 100)] decimal? LimiteIndice = null);
public sealed record TimeHolidayRequest(DateOnly Date, [Required, MaxLength(200)] string Name,
    [Required] string Type, bool CountsAsHoliday, Guid? Version = null);
public sealed record TimeHolidayResponse(Guid Id, DateOnly Date, string Name, string Type,
    bool CountsAsHoliday, Guid Version);
public sealed record TimeScheduleRequest(TimeOnly LocalTime, [Required, MaxLength(2000)] string Message, NotificationScheduleKind Kind, bool IsEnabled, Guid? Version = null);
public sealed record TimeScheduleResponse(Guid Id, TimeOnly LocalTime, string Message, NotificationScheduleKind Kind, bool IsEnabled, Guid Version);
public sealed record SendTimeNotificationRequest(Guid RequestId, Guid? UserId, [Required, MaxLength(2000)] string Message, AnalysisPeriod Period);
public sealed record ReceiveTimeNotificationsRequest([Required, MinLength(1), MaxLength(100)] Guid[] Ids);
public sealed record TimeDispatchResponse(Guid Id, NotificationDispatchStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, int RecipientCount, string? ErrorCode, AnalysisPeriod Period, string Message, Guid? UserId)
{
    public IReadOnlyList<TimeDispatchRecipientResponse> Recipients { get; init; } = [];
    public Guid? PanelPersonId { get; init; }
    public string? PanelCriterion { get; init; }
    public DateOnly? PanelFrom { get; init; }
    public DateOnly? PanelTo { get; init; }
}
public sealed record TimeDispatchRecipientResponse(Guid PersonId, Guid UserId, string Name,
    DateOnly From, DateOnly To, IReadOnlyList<DateOnly> Days, string Message,
    DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt, DateTimeOffset? ReadAt);
public sealed record TimeNotificationResponse(Guid Id, string Message, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt, DateTimeOffset? DeliveredAt, TimeAnalysisResponse Analysis)
{
    public IReadOnlyList<DateOnly> AffectedDates { get; init; } = [];
    public string Type { get; init; } = "hours";
}
public sealed record TimeReportResponse(Guid Id, Guid WorkforcePersonId, Guid UserId, string DisplayName, DateTimeOffset CreatedAt, TimeAnalysisResponse Analysis);
public sealed record TimeDispatchPreviewResponse(DateOnly From, DateOnly To, DateTimeOffset Cutoff, int RecipientCount);
public sealed record PanelNotificationRequest(Guid RequestId, EmploymentType Type, DateOnly From,
    DateOnly To, Guid? PersonId, string? Criterion, [MaxLength(200)] string? ExtraText);
public sealed record PanelNoticePreviewItem(Guid PersonId, Guid UserId, string Name,
    string Message, IReadOnlyList<DateOnly> Dates);
public sealed record PanelNoticeExcludedItem(Guid PersonId, string Name, string Reason);
public sealed record PanelNoticePreviewResponse(DateOnly From, DateOnly To, DateTimeOffset Cutoff,
    int RecipientCount, IReadOnlyList<PanelNoticePreviewItem> Recipients,
    int ExcludedCount, IReadOnlyList<PanelNoticeExcludedItem> Excluded);
public sealed record PanelNoticeSendResponse(Guid DispatchId, int RecipientCount, NotificationDispatchStatus Status,
    int ExcludedCount, IReadOnlyList<PanelNoticeExcludedItem> Excluded)
{
    public IReadOnlyList<string> RecipientNames { get; init; } = [];
    public string? Criterion { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
}
public sealed record TimeAnalysisSourceResponse(ExternalWorkforceSource Source, string Status, string? ErrorCode, DateTimeOffset ObservedAt);
public sealed record TimeAnalysisResponse(DateOnly From, DateOnly To, DateTimeOffset Cutoff, int ToleranceMinutes,
    IReadOnlyList<TimeAnalysisDay> Days, long? VrSeconds, long? MondaySeconds, long? DeltaSeconds, long? AbsoluteDivergenceSeconds, bool HasIssues,
    Guid SettingsVersion, IReadOnlyList<TimeAnalysisSourceResponse> Sources)
{
    public EmploymentType EmploymentType { get; init; } = EmploymentType.Clt;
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
