using MyChron2Insta360.Core;

namespace MyChron2Insta360.Tests;

/// <summary>
/// The parts of the xrk path that hold without AiM's library present, so they run everywhere. The
/// numbers come from a real MyChron 6 session cross-checked against its RaceStudio CSV export.
/// </summary>
public class XrkMathTests
{
    [Fact]
    public void Gps_week_and_time_of_week_give_exact_utc()
    {
        // Week 2430 began on Sunday 2 August 2026; 58938920 ms into it is 16:22:18.920 GPS time,
        // which is 18 leap seconds ahead of UTC.
        var utc = ItowTime.FromWeek(2430, 58938920);
        Assert.Equal(new DateTime(2026, 8, 2, 16, 22, 0, 920, DateTimeKind.Utc), utc);
    }

    [Fact]
    public void Week_number_and_date_hint_agree()
    {
        // The hint-based path is what a CSV export uses; both must land on the same instant.
        var fromWeek = ItowTime.FromWeek(2430, 58938920);
        var fromHint = ItowTime.ToUtc(58938920, new DateTime(2026, 8, 2, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(fromHint, fromWeek);
    }

    [Fact]
    public void Ecef_converts_to_the_position_the_csv_export_reports()
    {
        // First fix of the reference session. _GPS_o.csv gives 50.83924070, 13.44424159, 559.78624908.
        var (lat, lon, alt) = XrkReader.EcefToGeodetic(3925659.53, 938427.89, 4922704.45);
        Assert.Equal(50.83924070, lat, 7);
        Assert.Equal(13.44424159, lon, 7);
        Assert.Equal(559.786, alt, 2);
    }

    [Fact]
    public void Gyro_is_joined_to_the_nearest_accelerometer_sample()
    {
        // The logger writes the two about 1 ms apart, so an exact match would find nothing.
        var accel = new List<ImuBuilder.Triax>
        {
            new(0.000, 1, 2, 3), new(0.020, 4, 5, 6), new(0.040, 7, 8, 9),
        };
        var gyro = new List<ImuBuilder.Triax>
        {
            new(0.001, 10, 11, 12), new(0.021, 13, 14, 15), new(0.041, 16, 17, 18),
        };
        var imu = ImuBuilder.Join(accel, gyro);

        Assert.Equal(3, imu.Count);
        Assert.Equal(new[] { 10.0, 13.0, 16.0 }, imu.Select(s => s.Gx));
        Assert.Equal(new[] { 1.0, 4.0, 7.0 }, imu.Select(s => s.Ax));
    }

    [Fact]
    public void Missing_gyro_still_yields_accelerometer_samples()
    {
        var imu = ImuBuilder.Join(new List<ImuBuilder.Triax> { new(0, 1, 2, 3) }, new List<ImuBuilder.Triax>());
        Assert.Single(imu);
        Assert.False(imu[0].HasGyro);   // no reading is made up
        Assert.Equal(1, imu[0].Ax);
    }

    [Fact]
    public void A_gyro_reading_is_never_borrowed_from_another_moment()
    {
        // As on a MyChron 6: the gyro starts 200 ms after the accelerometer, and later skips a sample.
        // Those moments took the nearest reading, 20 to 200 ms away; now they have none.
        var accel = Enumerable.Range(0, 30).Select(k => new ImuBuilder.Triax(k * 0.020, 0, 0, 1)).ToList();
        var gyro = Enumerable.Range(10, 20).Where(k => k != 20)
                             .Select(k => new ImuBuilder.Triax(k * 0.020 + 0.001, k, 0, 0)).ToList();
        var imu = ImuBuilder.Join(accel, gyro);

        Assert.Equal(30, imu.Count);
        Assert.All(imu.Take(10), s => Assert.False(s.HasGyro));
        Assert.False(imu[20].HasGyro);
        Assert.Equal(gyro.Select(g => g.X), imu.Where(s => s.HasGyro).Select(s => s.Gx));
    }

    [Fact]
    public void A_gyro_grid_half_a_period_off_still_pairs_every_row()
    {
        // Stretches of a MyChron 6 file put the gyro 10 ms off the accelerometer's 20 ms grid: every
        // reading is then equally near two rows, and rounding decides which. Each row still gets one.
        var accel = Enumerable.Range(0, 100).Select(k => new ImuBuilder.Triax(k * 0.020, 0, 0, 1)).ToList();
        var gyro = Enumerable.Range(0, 100).Select(k => new ImuBuilder.Triax(k * 0.020 + 0.010, k, 0, 0)).ToList();
        var imu = ImuBuilder.Join(accel, gyro);
        Assert.All(imu, s => Assert.True(s.HasGyro));
        Assert.Equal(100, imu.Select(s => s.Gx).Distinct().Count());
    }

    [Fact]
    public void A_gyro_reading_goes_to_the_nearer_row()
    {
        // The reading at 34 ms is 14 ms from the row at 20 ms but 6 ms from the one at 40 ms.
        var accel = new List<ImuBuilder.Triax> { new(0.000, 0, 0, 1), new(0.020, 0, 0, 1), new(0.040, 0, 0, 1) };
        var gyro = new List<ImuBuilder.Triax> { new(0.001, 1, 0, 0), new(0.034, 2, 0, 0) };
        var imu = ImuBuilder.Join(accel, gyro);
        Assert.False(imu[1].HasGyro);
        Assert.Equal(2, imu[2].Gx);
    }

    [Fact]
    public void Tilt_is_found_in_a_stream_without_a_gyro()
    {
        // An accelerometer logged alone: its steady moments must still be found, not the session mean.
        double tilt = 13 * Math.PI / 180;
        var accel = Enumerable.Range(0, 2500)
            .Select(k => new ImuBuilder.Triax(k * 0.020, Math.Sin(tilt) + (k % 7 - 3) * 0.002, 0, Math.Cos(tilt)))
            .ToList();
        var est = TiltCorrection.Detect(ImuBuilder.Join(accel, new List<ImuBuilder.Triax>()), out string? why);
        Assert.NotNull(est);
        Assert.True(est!.FromStatic, why ?? "fell back to the session mean");
        Assert.Equal(13, est.AngleDeg, 0);
    }

    [Fact]
    public void Only_a_gps_clock_counts_as_an_exact_start()
    {
        // Without a time of week the start is the date's midnight: fine to order sessions by, but not
        // a time to state to the millisecond.
        var opt = new ConversionOptions();
        var dated = new GpsSession { DateHint = new DateTime(2026, 8, 1) };
        dated.Samples.Add(new GpsSample { TimeRel = 0, ItowMs = double.NaN, Lat = 51, Lon = 11 });
        Assert.NotNull(TrackBuilder.SessionStartUtc(dated, opt));
        Assert.Null(TrackBuilder.ExactSessionStartUtc(dated, opt));

        var timed = new GpsSession { GpsWeek = 2441 };
        timed.Samples.Add(new GpsSample { TimeRel = 0.059, ItowMs = 574491480, Lat = 51, Lon = 11 });
        Assert.Equal(TrackBuilder.SessionStartUtc(timed, opt), TrackBuilder.ExactSessionStartUtc(timed, opt));
    }

    [Fact]
    public void A_gyro_reading_no_row_takes_gets_a_row_of_its_own()
    {
        // On a MyChron 6 the gyro runs 200 ms past the accelerometer, and either can skip samples. A
        // reading no accelerometer row takes is kept, on its own row with no accelerometer reading.
        var accel = new List<ImuBuilder.Triax>
        {
            new(0.000, 0, 0, 1), new(0.020, 0, 0, 1), new(0.100, 0, 0, 1), new(0.120, 0, 0, 1),
        };
        var gyro = new List<ImuBuilder.Triax>
        {
            new(0.001, 1, 0, 0), new(0.021, 2, 0, 0), new(0.061, 3, 0, 0), new(0.101, 4, 0, 0),
            new(0.121, 5, 0, 0), new(0.141, 6, 0, 0), new(0.161, 7, 0, 0),
        };
        var imu = ImuBuilder.Join(accel, gyro);

        Assert.Equal(new[] { 0.000, 0.020, 0.061, 0.100, 0.120, 0.141, 0.161 }, imu.Select(s => s.ElapsedS));
        Assert.Equal(new[] { true, true, false, true, true, false, false }, imu.Select(s => s.HasAccel));
        Assert.Equal(gyro.Select(g => g.X), imu.Select(s => s.Gx));   // every reading, once, in order
    }

    [Fact]
    public void Gyro_readings_on_their_own_rows_leave_the_tilt_alone()
    {
        double tilt = 13 * Math.PI / 180;
        var accel = Enumerable.Range(0, 2500)
            .Select(k => new ImuBuilder.Triax(k * 0.020, Math.Sin(tilt) + (k % 7 - 3) * 0.002, 0, Math.Cos(tilt)))
            .ToList();
        var gyro = Enumerable.Range(0, 2510).Select(k => new ImuBuilder.Triax(k * 0.020 + 0.001, 0.1, 0, 0)).ToList();
        var imu = ImuBuilder.Join(accel, gyro);
        Assert.Equal(10, imu.Count(s => !s.HasAccel));

        var est = TiltCorrection.Detect(imu, out string? why);
        Assert.NotNull(est);
        Assert.True(est!.FromStatic, why ?? "fell back to the session mean");
        Assert.Equal(13, est.AngleDeg, 0);
    }

    [Fact]
    public void A_gyro_reading_is_used_once()
    {
        // Two accelerometer samples 4 ms apart, both within reach of one gyro sample: only one gets it.
        var accel = new List<ImuBuilder.Triax>
        {
            new(0.000, 0, 0, 1), new(0.020, 0, 0, 1), new(0.024, 0, 0, 1), new(0.040, 0, 0, 1), new(0.060, 0, 0, 1),
        };
        var gyro = new List<ImuBuilder.Triax> { new(0.001, 1, 0, 0), new(0.022, 2, 0, 0), new(0.041, 3, 0, 0), new(0.061, 4, 0, 0) };
        var imu = ImuBuilder.Join(accel, gyro);

        Assert.Equal(new[] { 1.0, 2.0, 3.0, 4.0 }, imu.Where(s => s.HasGyro).Select(s => s.Gx));
        Assert.False(imu[2].HasGyro);
    }

    [Theory]
    [InlineData("session.xrk", true)]
    [InlineData("session.XRZ", true)]
    [InlineData("session.csv", false)]
    [InlineData("VID_0001.insv", false)]
    public void Logger_files_are_recognised(string name, bool expected) =>
        Assert.Equal(expected, XrkReader.IsXrkFile(name));
}

/// <summary>
/// End to end against a real .xrk with our own parser. Logger files are large and not in the repo, so
/// these run only when MYCHRON2INSTA360_TEST_XRK points at one. No AiM library is needed.
/// </summary>
public class XrkFileTests
{
    private static string? SampleFile
    {
        get
        {
            string? f = Environment.GetEnvironmentVariable("MYCHRON2INSTA360_TEST_XRK");
            return !string.IsNullOrWhiteSpace(f) && File.Exists(f) ? f : null;
        }
    }

    [Fact]
    public void Our_parser_agrees_with_aims_library()
    {
        // Only meaningful when AiM's library is present as a second opinion.
        if (SampleFile is not string file || !XrkReader.DllAvailable) return;

        var mine = XrkReader.Load(file);
        var theirs = XrkReader.LoadViaDll(file);

        Assert.Equal(theirs.Gps.Samples.Count, mine.Gps.Samples.Count);
        Assert.Equal(theirs.Imu.Count, mine.Imu.Count);
        Assert.Equal(theirs.Laps.Count, mine.Laps.Count);
        Assert.Equal(theirs.Info.GpsWeek, mine.Info.GpsWeek);

        for (int i = 0; i < mine.Imu.Count; i += 97)
        {
            Assert.Equal(theirs.Imu[i].ElapsedS, mine.Imu[i].ElapsedS, 9);
            Assert.Equal(theirs.Imu[i].Ax, mine.Imu[i].Ax, 6);
            Assert.Equal(theirs.Imu[i].Gz, mine.Imu[i].Gz, 6);
        }
        for (int i = 0; i < mine.Gps.Samples.Count; i += 89)
        {
            Assert.Equal(theirs.Gps.Samples[i].TimeRel, mine.Gps.Samples[i].TimeRel, 9);
            Assert.Equal(theirs.Gps.Samples[i].Lat, mine.Gps.Samples[i].Lat, 9);
            Assert.Equal(theirs.Gps.Samples[i].Lon, mine.Gps.Samples[i].Lon, 9);
            Assert.Equal(theirs.Gps.Samples[i].ItowMs, mine.Gps.Samples[i].ItowMs, 3);
        }
        // Every channel AiM exposes must be present here and identical.
        foreach (var t in theirs.Channels)
        {
            var m = mine.Channels.FirstOrDefault(c => c.Name == t.Name);
            Assert.True(m is not null, $"channel '{t.Name}' is missing from our parser");
            Assert.Equal(t.Values.Count, m!.Values.Count);
            for (int i = 0; i < m.Values.Count; i += 53) Assert.Equal(t.Values[i], m.Values[i], 5);
        }
    }

    [Fact]
    public void Xrz_reads_the_same_as_xrk()
    {
        if (SampleFile is not string file) return;
        string xrz = Path.ChangeExtension(file, ".xrz");
        if (!File.Exists(xrz)) return;

        var a = XrkReader.Load(file);
        var b = XrkReader.Load(xrz);   // zlib compressed form of the same session
        Assert.Equal(a.Gps.Samples.Count, b.Gps.Samples.Count);
        Assert.Equal(a.Imu.Count, b.Imu.Count);
        Assert.Equal(a.Laps.Count, b.Laps.Count);
        for (int i = 0; i < a.Imu.Count; i += 401) Assert.Equal(a.Imu[i].Ax, b.Imu[i].Ax, 9);
    }

    [Fact]
    public void Computed_channels_are_left_out()
    {
        if (SampleFile is not string file) return;
        var data = XrkReader.Load(file);
        // The logger's own derived set would otherwise become gauges: master clock, lap and predictive
        // times, best-lap differences, alarm thresholds.
        foreach (var junk in new[] { "Master Clk", "Lap Time", "Predictive Time", "Best Run Diff", "Alarm_1_max" })
            Assert.DoesNotContain(data.Channels, c => c.Name == junk);
    }

    [Fact]
    public void Reads_channels_gps_and_laps()
    {
        if (SampleFile is not string file) return;   // library or sample not available here

        var data = XrkReader.Load(file);
        Assert.NotEmpty(data.Imu);
        Assert.NotEmpty(data.Gps.Samples);
        Assert.NotEmpty(data.Laps);

        // Every GPS fix carries a real time of week, and the week number pins it to a date.
        Assert.True(data.Info.GpsWeek > 1024, "the GPS week number should be the full, unwrapped value");
        Assert.All(data.Gps.Samples, s => Assert.True(s.ItowMs > 0));
        Assert.Equal(data.Info.GpsWeek, data.Gps.GpsWeek);

        // Positions must be sane, which also proves the ECEF conversion ran.
        Assert.All(data.Gps.Samples, s =>
        {
            Assert.InRange(s.Lat, -90, 90);
            Assert.InRange(s.Lon, -180, 180);
        });

        // Accelerometer and gyro become the IMU stream, never ordinary channels.
        Assert.DoesNotContain(data.Channels, c => RaceStudioChannelScan.IsImuChannel(c.Name));
        Assert.Contains(data.Imu, s => s.Az != 0);
    }

    [Fact]
    public void Every_complete_gps_record_in_the_file_is_decoded()
    {
        // A check that needs no second reader: count the GPS records whose frame is complete (closing
        // token and payload checksum), and every one of them must come out, except a copy of an earlier
        // one (a block some loggers write twice). A false message swallowed 172 of them in a real race
        // file, with no other sign.
        if (SampleFile is not string file) return;
        byte[] bytes = File.ReadAllBytes(file);
        if (bytes.Length > 1 && bytes[0] == 0x78)
        {
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress);
            using var outp = new MemoryStream();
            z.CopyTo(outp);
            bytes = outp.ToArray();
        }
        int records = 0;
        long lastTc = long.MinValue;
        for (int at = bytes.AsSpan().IndexOf("<hGPS"u8); at >= 0;)
        {
            if (IsCompleteGpsRecord(bytes, at) && BitConverter.ToInt32(bytes, at + 12) is int tc && tc > lastTc)
            {
                records++;
                lastTc = tc;
            }
            int next = bytes.AsSpan(at + 1).IndexOf("<hGPS"u8);
            at = next < 0 ? -1 : at + 1 + next;
        }

        var data = XrkReader.Load(file);
        Assert.Equal(records, data.Gps.Samples.Count);
        Assert.True(data.Info.UnreadBytes * 100 <= data.Info.TotalBytes,
                    $"stepped over {data.Info.UnreadBytes} of {data.Info.TotalBytes} bytes");
    }

    private static bool IsCompleteGpsRecord(byte[] b, int at)
    {
        const int len = 56, end = 12 + len + 8;
        if (at + end > b.Length || BitConverter.ToInt32(b, at + 6) != len || b[at + 11] != '>') return false;
        if (b[at + end - 8] != '<' || b[at + end - 1] != '>' || !b.AsSpan(at + 2, 4).SequenceEqual(b.AsSpan(at + end - 7, 4))) return false;
        int sum = 0;
        for (int k = 0; k < len; k++) sum += b[at + 12 + k];
        return (sum & 0xFFFF) == BitConverter.ToUInt16(b, at + end - 3);
    }

    [Fact]
    public void Gravity_shows_up_in_the_accelerometer()
    {
        if (SampleFile is not string file) return;

        var data = XrkReader.Load(file);
        // Whatever the mount angle, the vector magnitude must average about 1 g.
        double mean = data.Imu.Where(s => s.HasAccel).Average(s => Math.Sqrt(s.Ax * s.Ax + s.Ay * s.Ay + s.Az * s.Az));
        Assert.InRange(mean, 0.8, 1.3);
    }
}
