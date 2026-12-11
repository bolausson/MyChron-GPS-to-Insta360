using MyChron2Insta360.Core;

namespace MyChron2Insta360.Tests;

/// <summary>
/// A moment the gyroscope did not sample carries no gyro reading (NaN). Every output must leave it out
/// rather than write NaN, a zero or a neighbour's reading.
/// </summary>
public class ImuOutputTests
{
    private static readonly DateTime T0 = new(2026, 10, 24, 14, 44, 11, 421, DateTimeKind.Utc);

    /// <summary>
    /// 25 samples at 50 Hz, as at the start and end of a MyChron 6 session: the first 10 without a gyro
    /// reading, the last 5 gyro readings without an accelerometer one.
    /// </summary>
    private static List<ImuSample> Stream() => Enumerable.Range(0, 25).Select(k => new ImuSample
    {
        ElapsedS = k * 0.020,
        Utc = T0.AddSeconds(k * 0.020),
        Ax = k < 20 ? 0.1 : double.NaN, Ay = k < 20 ? 0.2 : double.NaN, Az = k < 20 ? 1.0 : double.NaN,
        Gx = k < 10 ? double.NaN : k, Gy = k < 10 ? double.NaN : 0, Gz = k < 10 ? double.NaN : -k,
    }).ToList();

    private static string Temp(string extension) => Path.Combine(Path.GetTempPath(), $"imu-{Guid.NewGuid():N}{extension}");

    [Fact]
    public void The_imu_csv_leaves_a_reading_not_taken_empty()
    {
        string path = Temp(".csv");
        try
        {
            ImuCsvWriter.Write(path, Stream());
            var lines = File.ReadAllLines(path);
            Assert.EndsWith(",0.1,0.2,1,,,", lines[1]);
            Assert.EndsWith(",0.1,0.2,1,10,0,-10", lines[11]);
            Assert.EndsWith(",0.4,,,,20,0,-20", lines[21]);   // a gyro reading with no accelerometer one
            Assert.DoesNotContain(lines, l => l.Contains("NaN"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_fit_messages_carry_only_readings_taken()
    {
        string path = Temp(".fit");
        try
        {
            var track = new List<IReadOnlyList<TrackPoint>>
            {
                new List<TrackPoint> { new() { Utc = T0, Lat = 50.84, Lon = 13.44 }, new() { Utc = T0.AddSeconds(1), Lat = 50.8401, Lon = 13.44 } },
            };
            FitWriter.Write(path, track, "imu", new FitWriter.Extras { Imu = Stream() });

            var listener = new Dynastream.Fit.FitListener();
            var decode = new Dynastream.Fit.Decode();
            decode.MesgEvent += listener.OnMesg;
            using (var fs = File.OpenRead(path)) Assert.True(decode.Read(fs));

            var accel = listener.FitMessages.AccelerometerDataMesgs;
            var gyro = listener.FitMessages.GyroscopeDataMesgs;
            Assert.Equal(20, accel.Sum(m => m.GetNumSampleTimeOffset()));
            Assert.Equal(15, gyro.Sum(m => m.GetNumSampleTimeOffset()));
            var gx = gyro.SelectMany(m => Enumerable.Range(0, m.GetNumCalibratedGyroX()).Select(i => (double)m.GetCalibratedGyroX(i)!.Value)).ToList();
            Assert.Equal(Enumerable.Range(10, 15).Select(k => (double)k), gx);
            // The first gyro reading sits 200 ms into its message, where it was taken.
            Assert.Equal(200, (int)gyro[0].GetSampleTimeOffset(0)!.Value);
        }
        finally { File.Delete(path); }
    }

    private static ChannelSeries Channel(string name, string units, Func<int, double> value, int n = 20)
    {
        var c = new ChannelSeries { Name = name, Units = units };
        for (int k = 0; k < n; k++) { c.Times.Add(k * 0.020); c.Values.Add(value(k)); }
        return c;
    }

    private static AimCsv TelemetryOverlay(List<ChannelSeries> channels, out string text)
    {
        string path = Temp(".csv");
        try
        {
            TelemetryOverlayCsv.Write(path, null, Stream(), channels, new List<(int, double, double)>(),
                                      new TelemetryOverlayOptions { RateHz = 50, PadFirstRow = false });
            text = File.ReadAllText(path);
            return new AimCsv(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_channel_with_no_number_in_it_is_left_out()
    {
        // An unconnected thermocouple reads +Infinity throughout, which came out as columns of NaN.
        var csv = TelemetryOverlay(new List<ChannelSeries>
        {
            Channel("Temp TC 1", "C", _ => double.PositiveInfinity),
            Channel("Logger Temperature", "C", k => 20 + 0.1 * k),
        }, out string text);
        Assert.False(csv.Has("Temp TC 1"));
        Assert.True(csv.Has("Logger Temperature"));
        Assert.DoesNotContain("Infinity", text);
        Assert.DoesNotContain("NaN", text);
    }

    [Fact]
    public void The_real_battery_wins_the_battery_column_over_a_dead_input()
    {
        // A MyChron 5S logs a dead input as "Internal Batt", flat at 0.06 V, beside its real battery.
        // Telemetry Overlay's voltage gauge reads the "Battery" column, so the real one must have it.
        var csv = TelemetryOverlay(new List<ChannelSeries>
        {
            Channel("Internal Batt", "V", _ => 0.06),
            Channel("Internal Battery", "V", k => 3.96 + 0.001 * k),
        }, out _);
        Assert.InRange(csv.Column("Battery").Min(), 3.959, 3.981);
        Assert.Equal(0.06, csv.Column("Internal Batt").Max(), 9);
    }

    [Fact]
    public void The_telemetry_overlay_rates_interpolate_only_between_readings_taken()
    {
        string path = Temp(".csv");
        try
        {
            TelemetryOverlayCsv.Write(path, null, Stream(), new List<ChannelSeries>(), new List<(int, double, double)>(),
                                      new TelemetryOverlayOptions { RateHz = 50, PadFirstRow = false });
            var csv = new AimCsv(path);
            var roll = csv.Column("RollRate");
            Assert.All(roll, v => Assert.False(double.IsNaN(v)));
            Assert.All(csv.Column("InlineAcc"), v => Assert.Equal(-0.1, v, 9));   // gyro-only rows add no NaN
            // Before the first reading the column holds that first reading (-Gx), as every column does
            // before its first sample; after it, the readings themselves.
            Assert.Equal(-10, roll[0], 9);
            Assert.Equal(-15, roll[15], 9);
            Assert.DoesNotContain(File.ReadAllLines(path), l => l.Contains("NaN"));
        }
        finally { File.Delete(path); }
    }
}
