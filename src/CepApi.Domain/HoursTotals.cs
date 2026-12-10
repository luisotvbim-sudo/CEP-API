namespace CepApi.Domain;

public sealed record HoursTotals(long? MondaySeconds, long? VrSeconds, long? DeltaSeconds,
    long? AbsoluteDivergenceSeconds, int PersonDays, int MondayDays, int VrDays,
    int ComparableDays, int AboveToleranceDays)
{
    public long BaseSeconds { get; init; }
    public decimal? SaldoPercentual { get; init; }
    public decimal? DivergenciaPercentual { get; init; }
    public bool AcimaSaldo { get; init; }
    public bool AcimaDivergencia { get; init; }
    public int DiasContados { get; init; }
    public int Folgas { get; init; }
    public int SemPonto { get; init; }
    public int DiasMortos { get; init; }
    public int DiasForaDoLimite { get; init; }

    public static HoursTotals Sum(IEnumerable<TimeAnalysisDay> days, decimal limiteIndice = 7)
    {
        var selected = days.ToArray();
        var index = TimeAnalysisEngine.CalculateIndex(selected, limiteIndice);
        long vr = 0;
        int count = 0, mondayDays = 0, vrDays = 0, comparable = 0, above = 0;
        int folgas = 0, semPonto = 0, diasMortos = 0;
        foreach (var day in selected)
        {
            count++;
            if (day.Status == "folga") folgas++;
            if (day.Status == "sem_ponto") semPonto++;
            if (day.Status == "dia_morto") diasMortos++;
            if (!day.Counted) continue;
            if (day.MondaySeconds.HasValue) mondayDays++;
            if (day.VrSeconds is { } v) { vr += v; vrDays++; }
            if (day.DeltaSeconds is null) continue;
            comparable++;
            if (day.Issues.Contains("above_tolerance")) above++;
        }
        return new(mondayDays == 0 ? null : index.MondaySeconds, vrDays == 0 ? null : vr,
            comparable == 0 ? null : index.SaldoSeconds, comparable == 0 ? null : index.DivergenciaSeconds,
            count, mondayDays, vrDays, comparable, above)
        {
            BaseSeconds = index.BaseSeconds, SaldoPercentual = index.SaldoPercentual,
            DivergenciaPercentual = index.DivergenciaPercentual,
            AcimaSaldo = index.AcimaSaldo,
            AcimaDivergencia = index.AcimaDivergencia, DiasContados = comparable,
            Folgas = folgas, SemPonto = semPonto, DiasMortos = diasMortos, DiasForaDoLimite = above
        };
    }
}
