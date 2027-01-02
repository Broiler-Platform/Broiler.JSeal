#if BROILER_VM_JS
using Broiler.JSeal.Vm;

namespace Broiler.JSeal.Tests;

/// <summary>Which zone the Broiler.VM provider tells the VM its realms are in, which asks no machine for it.</summary>
/// <remarks>
/// That a realm is in the process's zone is the shared cases' to show, and CI takes a zone for that which is not UTC.
/// Here are others, and processes whose zone has no name the VM knows.
/// </remarks>
public class VmLocalTimeZoneTests
{
    private static readonly DateTimeOffset January = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset July = new(2027, 7, 15, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A realm is in the zone by its name, so it has both halves of the year, and Intl and Temporal agree.</summary>
    [Theory]
    [InlineData("Europe/Berlin", "2027-01-15T11:00:00.000Z 2027-07-15T10:00:00.000Z Europe/Berlin Europe/Berlin")]
    [InlineData("America/New_York", "2027-01-15T17:00:00.000Z 2027-07-15T16:00:00.000Z America/New_York America/New_York")]
    [InlineData("UTC", "2027-01-15T12:00:00.000Z 2027-07-15T12:00:00.000Z UTC UTC")]
    public void ARealmIsInTheZoneByItsName(string id, string expected)
    {
        foreach (var form in new[] { VmForm.Interpreted, VmForm.MachineCode! })
        {
            using var realm = new VmEngineProvider(form) { TimeZone = TimeZoneInfo.FindSystemTimeZoneById(id) }.CreateRealm(JsRealmOptions.Default);

            Assert.Equal(expected, realm.EvaluateHostScript(
                "[new Date(2027, 0, 15, 12).toISOString(), new Date(2027, 6, 15, 12).toISOString()," +
                " Intl.DateTimeFormat().resolvedOptions().timeZone, Temporal.Now.timeZoneId()].join(' ')",
                "test:zone").AsString);
        }
    }

    /// <summary>
    /// The process's own zone reaches a realm by a name, on Windows too, where zones have other names: by its offset it
    /// would be right only until the clocks change.
    /// </summary>
    [Fact]
    public void TheZoneOfTheProcessIsKnownByName()
    {
        using var realm = new VmEngineProvider().CreateRealm(JsRealmOptions.Default);
        var zone = realm.EvaluateHostScript("Intl.DateTimeFormat().resolvedOptions().timeZone", "test:zone").AsString;

        Assert.False(zone[0] is '+' or '-', $"a process in {TimeZoneInfo.Local.Id} made a realm in {zone}");
    }

    /// <summary>A name of Windows is translated, for the country the process is set to, where .NET can.</summary>
    [Fact]
    public void AWindowsNameIsTranslated()
    {
        var zone = Zone("W. Europe Standard Time", 60);
        var translated = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var name);

        Assert.Equal(translated ? name : "+01:00", VmLocalTimeZone.Of(zone, January));
    }

    /// <summary>
    /// A zone the VM has no name for - newer than its database, or a machine's own - is the offset it has now, and a
    /// realm is made rather than refused.
    /// </summary>
    [Fact]
    public void AZoneTheVmDoesNotKnowIsItsOffset()
    {
        Assert.Equal("+05:45", VmLocalTimeZone.Of(Zone("Nowhere/Land", 345), January));
        Assert.Equal("-03:30", VmLocalTimeZone.Of(Zone("Nowhere/Coast", -210), July));
        Assert.Equal("+00:00", VmLocalTimeZone.Of(Zone("Nowhere/Meridian", 0), July));

        using var realm = new VmEngineProvider { TimeZone = Zone("Nowhere/Land", 345) }.CreateRealm(JsRealmOptions.Default);
        Assert.Equal(-345, realm.EvaluateHostScript("new Date().getTimezoneOffset()", "test:zone").AsNumber);
    }

    /// <summary>The offset is asked for each time: a process that runs over the change of its clocks goes with them.</summary>
    [Fact]
    public void AnOffsetIsTheOneOfTheMoment()
    {
        var summer = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday));
        var zone = TimeZoneInfo.CreateCustomTimeZone("Nowhere/Summer", TimeSpan.FromHours(1), "x", "x", "y", [summer]);

        Assert.Equal("+01:00", VmLocalTimeZone.Of(zone, January));
        Assert.Equal("+02:00", VmLocalTimeZone.Of(zone, July));
    }

    private static TimeZoneInfo Zone(string id, int minutes) =>
        TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromMinutes(minutes), id, id);
}
#endif
