using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Broiler.VM.Profile.JavaScript;
using Broiler.VM.Profile.JavaScript.Intl;

namespace Broiler.JSeal.Vm;

/// <summary>The time zone this process is in, as the VM takes one: what a page calls local time.</summary>
/// <remarks>
/// The VM asks no machine for its zone. It is told one by name, and reads that zone's rules from the time zone
/// database it carries; Broiler.JS reads the system's. The two differ where the releases of the database do.
/// </remarks>
internal static class VmLocalTimeZone
{
    // The last zone asked for, and its name where the VM knows one. Realms are made on any thread, and two that
    // meet here find the same.
    private static Tuple<string, string?>? _last;

    /// <summary>
    /// The name <paramref name="zone"/> has in the IANA database, or the offset it has at <paramref name="now"/>.
    /// </summary>
    /// <remarks>
    /// The offset is for a zone the VM knows no name of: one that is newer than its database, or that the system
    /// cannot name - Windows has names of its own, and .NET translates them only where it has ICU. Today's times are
    /// right then, and where the clocks change, those of the other half of the year are an hour off.
    /// </remarks>
    internal static string Of(TimeZoneInfo zone, DateTimeOffset now)
    {
        var last = Volatile.Read(ref _last);

        if (last is null || last.Item1 != zone.Id)
        {
            last = new(zone.Id, TryName(zone, out var name) && IsKnown(name) ? name : null);
            Volatile.Write(ref _last, last);
        }

        if (last.Item2 is { } known)
            return known;

        var offset = zone.GetUtcOffset(now);
        return (offset < TimeSpan.Zero ? '-' : '+') + offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }

    private static bool TryName(TimeZoneInfo zone, [NotNullWhen(true)] out string? name)
    {
        name = zone.Id;

        // One Windows zone is several of the database's, by country: Berlin's and Vienna's are one.
        return zone.HasIanaId ||
            TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, RegionInfo.CurrentRegion.TwoLetterISORegionName, out name);
    }

    /// <summary>Whether the VM's database has the name. The VM says so by refusing to compose a profile over one it lacks.</summary>
    private static bool IsKnown(string name)
    {
        try
        {
            _ = JavaScriptProfile.DescriptorComposing(new JsComposition { IntlData = JsCldrData.Instance, TimeZone = name });
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
