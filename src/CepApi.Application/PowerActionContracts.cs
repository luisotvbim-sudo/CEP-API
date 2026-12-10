using System.ComponentModel.DataAnnotations;

namespace CepApi.Application;

public sealed record PowerActionCheckRequest([Required] string Action);

// Kept only for the old MSI compatibility endpoints.
public sealed record PowerActionCheckResponse(string Action, string Decision, string Code, string Message,
    TimeAnalysisResponse? Analysis, bool Override, DateTimeOffset? UnlockedUntil);
