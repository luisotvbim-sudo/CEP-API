namespace CepApi.Domain;

/// <summary>Known source totals and comparison coverage over the panel's analyzed person-days.</summary>
public sealed record TimeSelectionSummary(long? MondaySeconds, long? VrSeconds, long? MetaSeconds,
    long? DeltaSeconds, long? AbsoluteDivergenceSeconds, int PersonDays, int MondayDays,
    int VrDays, int MetaDays, int ComparableDays, int NonComparableDays, int AboveToleranceDays);
