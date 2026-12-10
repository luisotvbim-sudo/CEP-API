namespace CepApi.Domain;

/// <summary>Turns an already calculated result into a short, dated notice.</summary>
public static class TimeNoticeMessage
{
    public static string? Create(TimeAnalysisResult result, EmploymentType type,
        NotificationScheduleKind? kind, TimeAnalysisRules rules)
    {
        if (result.Days.Count == 0) return null;
        var dates = result.From == result.To ? result.From.ToString("dd/MM") :
            $"{result.From:dd/MM} a {result.To:dd/MM}";
        if (type == EmploymentType.Pj)
        {
            if (kind == NotificationScheduleKind.PjPreviousWeek && result.Days.Count != 5) return null;
            if (result.MondaySeconds is not { } monday) return null;
            var target = (long)rules.PjWeeklyHours * 3600;
            if (kind is not null && Math.Abs(monday - target) <= (long)rules.PjWeeklyLimitMinutes * 60) return null;
            if (kind is null && Math.Abs(result.SaldoPercentual ?? 0) <= rules.LimiteIndice &&
                result.DivergenciaPercentual <= rules.LimiteIndice) return null;
            return kind == NotificationScheduleKind.PjPreviousWeek
                ? $"Semana passada ({dates}) você lançou {Duration(monday)} no Monday. A meta é {rules.PjWeeklyHours}h."
                : kind is null
                    ? $"De {dates}, você lançou {Duration(monday)} no Monday. A meta do período é {rules.PjWeeklyHours}h."
                : monday < target
                    ? $"Esta semana ({dates}) faltam {Duration(target - monday)} para as {rules.PjWeeklyHours}h."
                    : $"Esta semana ({dates}) há {Duration(monday - target)} a mais que as {rules.PjWeeklyHours}h.";
        }

        var problem = result.Days.FirstOrDefault(x => x.Issues.Contains("above_tolerance") && x.DeltaSeconds.HasValue)
            ?? result.Days.FirstOrDefault(x => x.Status == "sem_ponto" || x.Issues.Any(i => i is "odd_punches" or "running_timer"));
        if (problem is null)
            return kind is null && result.AbsoluteDivergenceSeconds is > 0 &&
                (Math.Abs(result.SaldoPercentual ?? 0) > rules.LimiteIndice ||
                 result.DivergenciaPercentual > rules.LimiteIndice)
                ? $"De {dates}, a divergência entre Monday e ponto foi {Duration(result.AbsoluteDivergenceSeconds.Value)}."
                : null;
        var label = kind switch
        {
            NotificationScheduleKind.PreviousDay => $"Ontem ({problem.Day:dd/MM})",
            NotificationScheduleKind.EndOfDay => $"Hoje até as 17h ({problem.Day:dd/MM})",
            _ => $"Em {problem.Day:dd/MM}"
        };
        if (problem.DeltaSeconds is { } delta && problem.Issues.Contains("above_tolerance"))
            return delta < 0
                ? $"{label} faltaram {Duration(-delta)} no Monday em relação ao ponto."
                : $"{label} há {Duration(delta)} a mais no Monday do que no ponto.";
        if (problem.Status == "sem_ponto") return $"{label} há horas no Monday sem ponto registrado.";
        if (problem.Issues.Contains("odd_punches")) return $"{label} há batidas de ponto sem par.";
        return $"{label} há um timer do Monday em andamento.";
    }

    private static string Duration(long seconds)
    {
        var minutes = (long)Math.Round(seconds / 60m, MidpointRounding.AwayFromZero);
        var hours = minutes / 60;
        var rest = minutes % 60;
        return hours == 0 ? $"{rest} min" : rest == 0 ? $"{hours}h" : $"{hours}h{rest:00}";
    }
}
