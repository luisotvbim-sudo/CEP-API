using CepApi.Domain;

namespace CepApi.Application;

public sealed record CreatePunchJustificationRequest(DateOnly Date, string Time);
public sealed record PunchJustificationResponse(Guid Id, DateOnly Date, string Time,
    string State, DateTimeOffset CreatedAt, DateTimeOffset ExpiraEm,
    DateTimeOffset? ResolvedAt);
