using Yawble.Core.Stats;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// The fixed-offset IANA zones Etc/GMT+N and Etc/GMT-N on a core that does not know IANA ids (Windows, no ICU): the table
/// has none of them, so <see cref="IanaZones.FromTable"/> (what such a core uses) makes each with its fixed offset, the
/// sign inverted as POSIX has it (Etc/GMT+5 is UTC-05:00), no DST, Id the IANA id asked. Exactly Etc/GMT+0..+12,
/// Etc/GMT-0..-14 and Etc/GMT0; any other spelling is refused, through Find as well, and Find gives the same offset as
/// the table path on every system.
/// </summary>
public class IanaZonesEtcTests
{
    public static TheoryData<string, int> Accepted()
    {
        var data = new TheoryData<string, int> { { "Etc/GMT0", 0 }, { "Etc/GMT+0", 0 }, { "Etc/GMT-0", 0 } };
        for (var n = 1; n <= 12; n++) data.Add($"Etc/GMT+{n}", -n);
        for (var n = 1; n <= 14; n++) data.Add($"Etc/GMT-{n}", n);
        return data;
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void TheTablePath_MakesTheFixedOffsetZone_SignInverted(string id, int hours)
    {
        Assert.Null(IanaZones.WindowsIdOf(id));
        var zone = IanaZones.FromTable(id);
        Assert.NotNull(zone);
        Assert.Equal(id, zone.Id);
        Assert.Equal(TimeSpan.FromHours(hours), zone.BaseUtcOffset);
        Assert.False(zone.SupportsDaylightSavingTime);
        foreach (var at in new[] { new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero) })
            Assert.Equal(TimeSpan.FromHours(hours), zone.GetUtcOffset(at));
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void Find_TakesIt_WithTheSameOffsetAsTheTablePath(string id, int hours)
    {
        var zone = IanaZones.Find(id);
        Assert.NotNull(zone);
        Assert.Equal(id, zone.Id);
        foreach (var at in new[] { new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero) })
            Assert.Equal(TimeSpan.FromHours(hours), zone.GetUtcOffset(at));
    }

    [Theory]
    [InlineData("Etc/GMT+13")]
    [InlineData("Etc/GMT-15")]
    [InlineData("Etc/GMT+99")]
    [InlineData("Etc/GMT+05")]
    [InlineData("Etc/GMT-05")]
    [InlineData("Etc/GMT+00")]
    [InlineData("Etc/GMT00")]
    [InlineData("Etc/GMT1")]
    [InlineData("Etc/GMT+5:30")]
    [InlineData("Etc/GMT+0530")]
    [InlineData("Etc/GMT+100")]
    [InlineData("etc/gmt+5")]
    [InlineData("Etc/gmt+5")]
    [InlineData("ETC/GMT+5")]
    [InlineData("Etc/GMT+")]
    [InlineData("Etc/GMT-")]
    [InlineData("Etc/GMT++5")]
    [InlineData("Etc/GMT+-5")]
    [InlineData("Etc/GMT 5")]
    [InlineData("Etc/GMT+ 5")]
    [InlineData("Etc/GMT+5 ")]
    [InlineData(" Etc/GMT+5")]
    [InlineData("Etc/GMT+5\t")]
    [InlineData("Etc/GMT+٥")] // an Arabic-Indic five: a digit, not an ASCII one
    [InlineData("Etc/GMT+５")] // a full-width five
    [InlineData("Etc/UTC+5")]
    [InlineData("Etc/GMT+5/x")]
    [InlineData("GMT+5")]
    [InlineData("Etc/GMT+5.0")]
    public void AnyOtherSpelling_IsRefused(string id)
    {
        Assert.Null(IanaZones.FromTable(id));
        Assert.Null(IanaZones.Find(id));
    }

    // A case-insensitive file system (APFS on macOS, NTFS) opens the zone file for any case, and the system then names
    // the zone as asked; so the spelling is checked against the canonical ids before the system is asked at all.
    [Theory]
    [InlineData("Etc/GMT+5", true)]
    [InlineData("Europe/London", true)]
    [InlineData("UTC", true)]
    [InlineData("etc/gmt+5", false)]
    [InlineData("Etc/gmt+5", false)]
    [InlineData("ETC/GMT+5", false)]
    [InlineData("europe/london", false)]
    [InlineData("Europe/LONDON", false)]
    [InlineData("utc", false)]
    [InlineData("Etc/Utc", false)]
    public void OnlyACanonicalSpelling_IsEverAskedOfTheSystem(string id, bool canonical)
    {
        Assert.Equal(canonical, IanaZones.IsCanonical(id));
        if (!canonical) Assert.Null(IanaZones.Find(id));
    }
}
