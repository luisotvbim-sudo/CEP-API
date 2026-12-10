using CepApi.Infrastructure.Services;

namespace CepApi.UnitTests;

public sealed class WorkforceSyncScheduleTests
{
    [Theory]
    [InlineData("2026-12-07T10:00:20Z", true)]  // Monday, 07:00 in São Paulo
    [InlineData("2026-12-07T10:30:20Z", true)]
    [InlineData("2026-12-07T10:15:20Z", false)]
    [InlineData("2026-12-07T09:30:20Z", false)]
    [InlineData("2026-12-07T23:30:20Z", false)]
    [InlineData("2026-12-12T10:00:20Z", false)]
    [InlineData("2026-12-13T10:00:20Z", false)]
    public void Only_current_business_slots_are_due(string instant, bool expected)
    {
        var slot = WorkforceSyncSchedule.CurrentSlot(DateTimeOffset.Parse(instant), new());
        Assert.Equal(expected, slot is not null);
    }
}
