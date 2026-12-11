using System.Text.RegularExpressions;
using MyChron2Insta360.App;
using MyChron2Insta360.Core;

namespace MyChron2Insta360.Tests;

/// <summary>
/// Telemetry Overlay times every sample from the preamble's Date and Time lines and the sample rate,
/// read with JavaScript's Date parser. Written to the minute ("4:44 PM"), every timestamp came out up to
/// 59 s early; written without a UTC offset, it shifts with the zone of the computer that opens it.
/// </summary>
public class TelemetryOverlayClockTests
{
    private static readonly DateTime Start = new(2026, 10, 24, 14, 44, 11, DateTimeKind.Utc);

    private static AimCsv Written(TelemetryOverlayOptions opt)
    {
        string path = Path.Combine(Path.GetTempPath(), $"to-{Guid.NewGuid():N}.csv");
        try
        {
            var imu = Enumerable.Range(0, 50).Select(k => new ImuSample { ElapsedS = k * 0.02, Az = 1, Gx = 0, Gy = 0, Gz = 0 }).ToList();
            TelemetryOverlayCsv.Write(path, null, imu, new List<ChannelSeries>(), new List<(int, double, double)>(), opt);
            return new AimCsv(path);
        }
        finally { File.Delete(path); }
    }

    /// <summary>A preamble value read whole: the Date line holds commas inside its quotes.</summary>
    private static string Line(AimCsv csv, string key) =>
        csv.Lines.First(l => l.StartsWith($"\"{key}\",")).Substring(key.Length + 3).Trim('"');

    private static TimeZoneInfo Fixed(double hours) =>
        TimeZoneInfo.CreateCustomTimeZone($"test{hours}", TimeSpan.FromHours(hours), "test", "test");

    [Theory]
    [InlineData(2.0, "Saturday, October 24, 2026", "4:44:11.421 PM GMT+0200")]
    [InlineData(-5.0, "Saturday, October 24, 2026", "9:44:11.421 AM GMT-0500")]
    [InlineData(5.5, "Saturday, October 24, 2026", "8:14:11.421 PM GMT+0530")]
    [InlineData(10.0, "Sunday, October 25, 2026", "12:44:11.421 AM GMT+1000")]
    public void The_start_is_written_to_the_millisecond_with_its_utc_offset(double zone, string date, string time)
    {
        // 421.4 ms rounds to 421; the date follows the zone across midnight.
        var csv = Written(new TelemetryOverlayOptions { StartUtc = Start.AddTicks(4_214_000), TimeZone = Fixed(zone), PadFirstRow = false });
        Assert.Equal(date, Line(csv, "Date"));
        Assert.Equal(time, Line(csv, "Time"));
    }

    [Theory]
    [InlineData(1, "3:44:11.421 PM GMT+0100")]   // winter: CET
    [InlineData(7, "4:44:11.421 PM GMT+0200")]   // summer: CEST
    public void The_offset_is_the_one_in_force_at_the_start(int month, string time)
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");
        var utc = new DateTime(2026, month, 24, 14, 44, 11, 421, DateTimeKind.Utc);
        Assert.Equal(time, Line(Written(new TelemetryOverlayOptions { StartUtc = utc, TimeZone = berlin, PadFirstRow = false }), "Time"));
    }

    [Fact]
    public void Without_gps_time_the_loggers_own_clock_is_written_without_a_zone()
    {
        var csv = Written(new TelemetryOverlayOptions { StartLocal = new DateTime(2026, 10, 24, 16, 44, 14), PadFirstRow = false });
        Assert.Equal("Saturday, October 24, 2026", Line(csv, "Date"));
        Assert.Equal("4:44:14.000 PM", Line(csv, "Time"));
    }

    [Theory]
    [InlineData(true, "4:44:11.401 PM GMT+0200", "0.000")]
    [InlineData(false, "4:44:11.421 PM GMT+0200", "0.000")]
    public void A_lead_in_row_is_written_for_telemetry_overlay_to_skip(bool pad, string time, string firstRowTime)
    {
        // Telemetry Overlay skips the first data row and times the rest from the start line. With the
        // lead-in row one sample before the start, and the start moved back one sample to match, it
        // keeps every real row and times each one exactly.
        var csv = Written(new TelemetryOverlayOptions { StartUtc = Start.AddMilliseconds(421), TimeZone = Fixed(2), PadFirstRow = pad });
        Assert.Equal(time, Line(csv, "Time"));
        Assert.Equal(firstRowTime, csv.Rows[0][0]);
        Assert.Equal(pad ? 51 : 50, csv.Rows.Count);
        if (pad) Assert.Equal(csv.Rows[1].Skip(1), csv.Rows[0].Skip(1));   // the lead-in repeats row 0
    }

    [Fact]
    public void An_unknown_start_is_written_as_unknown_not_left_empty()
    {
        // An empty Date line makes Telemetry Overlay reject the whole file.
        var csv = Written(new TelemetryOverlayOptions());
        Assert.Equal("Unknown", Line(csv, "Date"));
        Assert.Equal("Unknown", Line(csv, "Time"));
    }

    [Fact]
    public void A_converted_session_carries_its_exact_start()
    {
        using var export = new SyntheticExport();
        Assert.Equal(0, Cli.Run(new[] { export.Folder, "--format", "telemetry-overlay", "--out-dir", export.OutDir, "--no-ini" }));
        string time = Line(new AimCsv(export.ExpectedCsv), "Time");
        Assert.Matches(new Regex(@"^\d{1,2}:\d{2}:\d{2}\.\d{3} (AM|PM) GMT[+-]\d{4}$"), time);
    }
}
