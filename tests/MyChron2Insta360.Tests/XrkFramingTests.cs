using System.Text;
using MyChron2Insta360.Core;

namespace MyChron2Insta360.Tests;

/// <summary>
/// How the xrk reader frames messages, on synthetic logger streams. The first test rebuilds, byte for
/// byte, the trap a real MyChron 6 race file set: a burst read from inside a message of a channel with
/// no definition, which swallowed 7 s of data without a word. The others each isolate one defence.
/// </summary>
public class XrkFramingTests
{
    private const int MasterClk = 0, Rpm = 28, Wheel = 30, Pitch = 34, Accel = 20, Expansion = 5;

    /// <summary>A stream with the channels the tests use: Master Clk (computed, 100 ms), RPM and an accelerometer axis.</summary>
    private static XrkWriter Configured(int masterClkPeriodMs = 100) => new XrkWriter()
        .Chs(MasterClk, "Master Clk", sampleSize: 4, periodMs: masterClkPeriodMs, decoder: 3, sourceType: 4)
        .Chs(Rpm, "RPM", sampleSize: 2, periodMs: 50, decoder: 1)
        .Chs(Accel, "AccelerometerX", sampleSize: 2, periodMs: 20, decoder: 4);

    /// <summary>
    /// The real case. Channel 30 logs data but has no CHS. One of its messages has a timecode whose
    /// middle bytes are 28 4D, "(M": read from there, they make a burst for Master Clk of 10,496 samples
    /// whose closing byte lands, 41,994 bytes on, on the ')' of a real message.
    /// </summary>
    [Theory]
    [InlineData(10)]   // channel 30 seen often enough to learn its size: stepped over whole
    [InlineData(0)]    // seen once, so not learned: stepped through, and the burst must be refused
    public void A_burst_read_from_inside_an_undefined_message_swallows_nothing(int wheelMessagesBefore)
    {
        var w = Configured();
        int tc = 5056000, gpsWritten = 0, rpmWritten = 0;
        uint itow = 574481000;
        for (int k = 0; k < wheelMessagesBefore; k++)
        {
            // Channels 30 and 34 have no CHS, as on a MyChron 6: a single sample and a burst of 10.
            w.S(tc, Rpm, 0x10, 0x27).S(tc, Wheel, 0, 0, 0, 0).M(tc, Pitch, 10, new byte[20]);
            rpmWritten++; tc += 50;
        }
        w.Gps(tc, itow); gpsWritten++;

        int trap = w.Position;
        w.S(0x004D2810, Wheel, 0, 0, 0, 0);   // 28 53 10 28 4D 00 1E 00 00 00 00 00 29
        int bogus = trap + 3, bogusEnd = bogus + 11 + 4 * 0x2900;

        tc = 5056560;
        while (bogusEnd - w.Position >= 31 + 87)
        {
            itow += 40; tc += 40;
            w.Gps(tc, itow).S(tc, Rpm, 0x20, 0x27);
            gpsWritten++; rpmWritten++;
        }
        w.Header("PAD", new byte[bogusEnd - w.Position - 31]);
        w.S(tc + 20, Rpm, 0x30, 0x27); rpmWritten++;
        w.Gps(tc + 40, itow + 40); gpsWritten++;

        byte[] bytes = w.ToArray();
        // The trap is armed exactly as in the race file.
        Assert.Equal(new byte[] { 0x28, 0x4D, 0x00, 0x1E, 0x00, 0x00, 0x00, 0x00, 0x00, 0x29 }, bytes[bogus..(bogus + 10)]);
        Assert.Equal(0x29, bytes[bogusEnd - 1]);
        Assert.Equal((byte)'<', bytes[bogusEnd]);

        var data = XrkBinary.Load(bytes, "trap.xrk");
        Assert.Equal(gpsWritten, data.Gps.Samples.Count);
        Assert.Equal(rpmWritten, data.Channels.Single(c => c.Name == "RPM").Values.Count);
        if (wheelMessagesBefore > 0)
        {
            Assert.Equal(2, data.Info.UndefinedChannels);
            Assert.Equal(0, data.Info.UnreadBytes);
        }
        else
        {
            Assert.Equal(0, data.Info.UndefinedChannels);
            Assert.Equal(13, data.Info.UnreadBytes);   // the undefined message, stepped through byte by byte
        }
    }

    [Fact]
    public void A_burst_for_a_channel_with_no_period_is_refused_past_1024_samples()
    {
        // Same trap, with Master Clk declaring no period: 10,496 samples is still absurd.
        var w = Configured(masterClkPeriodMs: 0);
        w.S(1000, Rpm, 1, 0).Gps(1000, 1000);
        int bogus = w.Position + 3;
        w.S(0x004D2810, Wheel, 0, 0, 0, 0);
        int bogusEnd = bogus + 11 + 4 * 0x2900;
        int gps = 1, t = 1040;
        while (bogusEnd - w.Position >= 31 + 87) { w.Gps(t, (uint)t).S(t, Rpm, 2, 0); gps++; t += 40; }
        w.Header("PAD", new byte[bogusEnd - w.Position - 31]).S(t, Rpm, 3, 0);
        byte[] bytes = w.ToArray();
        Assert.Equal(0x29, bytes[bogusEnd - 1]);

        var data = XrkBinary.Load(bytes, "trap.xrk");
        Assert.Equal(gps, data.Gps.Samples.Count);
    }

    [Fact]
    public void A_believable_burst_that_would_swallow_a_header_is_refused_while_resyncing()
    {
        // Count and timecode pass, and a message start follows: only the GPS record inside the span
        // gives it away. 43 accelerometer samples at 20 ms is 860 ms, a believable burst.
        var w = Configured().S(1000, Rpm, 1, 0).Gps(1000, 1000);
        w.Raw(0xFF, 0xFF);                                    // unrecognised bytes: the reader re-syncs
        w.Raw(0x28, 0x4D).Int32(1010).UInt16(Accel).UInt16(43);
        int spanStart = w.Position - 10;
        w.Gps(1040, 1040).S(1040, Rpm, 2, 0);                 // 76 + 11 bytes: the burst would end on this ')'
        Assert.Equal(spanStart + 11 + 2 * 43, w.Position);
        w.S(1090, Rpm, 3, 0);

        var data = XrkBinary.Load(w.ToArray(), "burst.xrk");
        Assert.Equal(2, data.Gps.Samples.Count);
        Assert.Equal(3, data.Channels.Single(c => c.Name == "RPM").Values.Count);
        Assert.Empty(data.Imu);
        Assert.Equal(12, data.Info.UnreadBytes);
    }

    [Fact]
    public void A_message_found_while_resyncing_needs_a_timecode_near_the_last_one()
    {
        // A false "(S" for RPM: framed, followed by a real message, but timed 250 h away.
        var w = Configured().S(1000, Rpm, 1, 0).S(1050, Rpm, 2, 0);
        w.Raw(0xFF, 0xFF);
        w.Raw(0x28, 0x53).Int32(900_000_000).UInt16(Rpm).Raw(0x34, 0x12, 0x29);
        w.S(1100, Rpm, 3, 0);

        var data = XrkBinary.Load(w.ToArray(), "drift.xrk");
        var rpm = data.Channels.Single(c => c.Name == "RPM");
        Assert.Equal(new double[] { 1, 2, 3 }, rpm.Values);
        Assert.Equal(2 + 11, data.Info.UnreadBytes);
    }

    [Fact]
    public void After_a_real_jump_in_the_clock_the_data_is_read_again()
    {
        // Unreadable bytes, then the logger's clock 200 s on. The first message after them is far from
        // the last accepted one, but the data that follows agrees with it: a real jump, not a false
        // message, so nothing after it may be refused.
        var w = Configured().S(1000, Rpm, 1, 0).S(1050, Rpm, 2, 0);
        w.Raw(0xFF, 0xFF);
        for (int k = 0; k < 5; k++) w.S(201_000 + 50 * k, Rpm, (byte)(3 + k), 0);

        var data = XrkBinary.Load(w.ToArray(), "jump.xrk");
        Assert.Equal(new double[] { 1, 2, 3, 4, 5, 6, 7 }, data.Channels.Single(c => c.Name == "RPM").Values);
        Assert.Equal(2, data.Info.UnreadBytes);
    }

    [Fact]
    public void A_group_member_without_a_definition_adds_no_bytes_even_with_a_learned_size()
    {
        // Channel 41 has no CHS but logs single samples, so its size is learned. In a group message it
        // still counts for nothing, as in the reference readers.
        var w = Configured().Header("GRP", [1, 0, 2, 0, Rpm, 0, 41, 0]);
        for (int k = 0; k < 4; k++) w.S(1000 + 50 * k, 41, 0, 0);
        w.Raw(0x28, 0x47).Int32(1200).UInt16(1).Raw(0x34, 0x12, 0x29);
        w.Raw(0x28, 0x47).Int32(1250).UInt16(1).Raw(0x35, 0x12, 0x29);

        var data = XrkBinary.Load(w.ToArray(), "group.xrk");
        Assert.Equal(new double[] { 0x1234, 0x1235 }, data.Channels.Single(c => c.Name == "RPM").Values);
        Assert.Equal(1, data.Info.UndefinedChannels);
        Assert.Equal(0, data.Info.UnreadBytes);
    }

    [Fact]
    public void Split_records_and_a_repeated_lap_are_not_laps()
    {
        // As in AiM's own sample file: each lap is preceded by split records (segments 1 and 2), and a
        // record written twice must not count twice.
        var w = Configured().S(1000, Rpm, 1, 0);
        w.Lap(30_000, 31_000, version2: true, segment: 1, number: 0)
         .Lap(50_000, 51_000, version2: true, segment: 2, number: 0)
         .Lap(60_000, 61_000, version2: true, segment: 0, number: 1)
         .Lap(60_000, 61_000, version2: true, segment: 0, number: 1)
         .Lap(60_000, 121_000, version2: true, segment: 0, number: 2);

        var data = XrkBinary.Load(w.ToArray(), "splits.xrk");
        Assert.Equal(new[] { (1, 0.0, 60.0), (2, 60.0, 60.0) }, data.Laps);
    }

    [Fact]
    public void A_block_written_twice_is_read_once()
    {
        // Some loggers write a block of the file a second time. Its samples and GPS records repeat
        // earlier ones, and keeping them made the track step back in time.
        var w = Configured();
        for (int k = 0; k < 10; k++) w.S(1000 + 50 * k, Rpm, (byte)k, 0).Gps(1000 + 50 * k, (uint)(1000 + 50 * k));
        for (int k = 5; k < 10; k++) w.S(1000 + 50 * k, Rpm, (byte)k, 0).Gps(1000 + 50 * k, (uint)(1000 + 50 * k));
        for (int k = 10; k < 15; k++) w.S(1000 + 50 * k, Rpm, (byte)k, 0).Gps(1000 + 50 * k, (uint)(1000 + 50 * k));

        var data = XrkBinary.Load(w.ToArray(), "replay.xrk");
        Assert.Equal(Enumerable.Range(0, 15).Select(k => (double)k), data.Channels.Single(c => c.Name == "RPM").Values);
        Assert.Equal(Enumerable.Range(0, 15).Select(k => 1000.0 + 50 * k), data.Gps.Samples.Select(s => s.ItowMs));
    }

    [Theory]
    [InlineData("Casteluccio", "Casteluccio")]
    [InlineData("AUTO_TRACK", "")]   // a track the logger found but has no name for
    public void The_track_is_the_last_one_named(string later, string expected)
    {
        // The first record is the track the logger had loaded when switched on, here the previous outing's.
        var w = Configured().Header("TRK", Encoding.ASCII.GetBytes("Bigulia short\0")).S(1000, Rpm, 1, 0)
                            .Header("TRK", Encoding.ASCII.GetBytes(later + "\0"));
        Assert.Equal(expected, XrkBinary.Load(w.ToArray(), "track.xrk").Info.Track);
    }

    [Fact]
    public void A_computed_voltage_is_a_channel_and_other_computed_channels_are_not()
    {
        // A MyChron 5S logs its battery as a computed channel, in calibrated millivolts.
        var w = Configured()
            .Chs(31, "Internal Battery", sampleSize: 2, periodMs: 1000, decoder: 20, sourceType: 4, unit: 0x95)
            .Chs(12, "Predictive Time", sampleSize: 4, periodMs: 100, decoder: 12, sourceType: 4, unit: 0x92)
            .S(1000, 31, BitConverter.GetBytes((Half)3968)).S(1000, 12, 0, 0, 0, 0).S(1000, Rpm, 1, 0);

        var data = XrkBinary.Load(w.ToArray(), "battery.xrk");
        var battery = data.Channels.Single(c => c.Name == "Internal Battery");
        Assert.Equal("V", battery.Units);
        Assert.Equal(3.968, battery.Values[0], 6);
        Assert.DoesNotContain(data.Channels, c => c.Name == "Predictive Time");
    }

    [Fact]
    public void A_header_needs_its_closing_token_and_checksum()
    {
        var w = Configured().Gps(1000, 1000);
        int corrupt = w.Position;
        w.Gps(1040, 1040).Gps(1080, 1080);
        byte[] bytes = w.ToArray();
        bytes[corrupt + 12 + 20] ^= 0x01;                     // one payload bit: the checksum no longer holds

        var data = XrkBinary.Load(bytes, "checksum.xrk");
        Assert.Equal(new double[] { 1000, 1080 }, data.Gps.Samples.Select(s => s.ItowMs));
    }

    [Fact]
    public void A_record_cut_short_does_not_take_the_next_header_with_it()
    {
        // As at the end of a real .xrk: the logger's stream stops 45 bytes into a GPS payload, and
        // RaceStudio's session strings follow. The cut record is dropped, the strings are read.
        var w = Configured().Gps(1000, 1000);
        byte[] whole = new XrkWriter().Gps(1040, 1040).ToArray();
        w.Raw(whole[..(12 + 45)]);
        w.Header("VTY", Encoding.ASCII.GetBytes("Generic testing\0"));

        var data = XrkBinary.Load(w.ToArray(), "tail.xrk");
        Assert.Single(data.Gps.Samples);
        Assert.Equal("Generic testing", data.Info.SessionType);
    }

    [Fact]
    public void A_repeated_definition_renames_the_channel_and_keeps_its_samples()
    {
        var w = Configured().S(1000, Rpm, 1, 0).S(1050, Rpm, 2, 0);
        w.Chs(Rpm, "Engine RPM", sampleSize: 2, periodMs: 50, decoder: 1);
        w.S(1100, Rpm, 3, 0);

        var data = XrkBinary.Load(w.ToArray(), "repeat.xrk");
        var rpm = Assert.Single(data.Channels);
        Assert.Equal("Engine RPM", rpm.Name);
        Assert.Equal(new double[] { 1, 2, 3 }, rpm.Values);
    }

    [Fact]
    public void An_expansion_message_carries_its_sample_at_offset_11()
    {
        var w = Configured().Chs(Expansion, "Exp Temp", sampleSize: 2, periodMs: 100, decoder: 1);
        w.S(1000, Rpm, 1, 0).C(1010, Expansion, 0x02, 0x01).S(1050, Rpm, 2, 0);

        var data = XrkBinary.Load(w.ToArray(), "expansion.xrk");
        var exp = data.Channels.Single(c => c.Name == "Exp Temp");
        Assert.Equal(new double[] { 258 }, exp.Values);
        Assert.Equal(0.010, exp.Times[0], 9);
        Assert.Equal(0, data.Info.UnreadBytes);
    }

    [Theory]
    [InlineData(false, 5.0)]    // 20-byte record: the end time at +16
    [InlineData(true, 5.0)]     // 32-byte record (version 2): the end time at +28
    public void A_lap_ends_where_its_record_says(bool version2, double expectedStartS)
    {
        var w = Configured().S(1000, Rpm, 1, 0).Lap(durationMs: 60_000, endMs: 66_000, version2);
        var data = XrkBinary.Load(w.ToArray(), "lap.xrk");
        var (_, start, duration) = Assert.Single(data.Laps);
        Assert.Equal(60.0, duration, 9);
        Assert.Equal(expectedStartS, start, 9);
    }

    [Fact]
    public void Truncated_or_absurd_messages_do_not_throw()
    {
        byte[] start = Configured().S(1000, Rpm, 1, 0).ToArray();
        byte[] absurdHeader = new XrkWriter().Raw(0x3C, 0x68, (byte)'B', (byte)'A', (byte)'D', 0)
                                             .Int32(int.MaxValue - 4).Raw(1, 0x3E).ToArray();
        byte[][] cases =
        [
            [.. start, 0x28, 0x4D, 0, 0, 0, 0, 0x1C, 0, 0],            // a burst cut off inside its count
            [.. start, 0x28, 0x4D, 0, 0, 0, 0, 0x1C, 0, 0, 0],
            [.. start, .. absurdHeader, .. new byte[16]],               // a length that would overflow
        ];
        foreach (var bytes in cases)
        {
            var data = XrkBinary.Load(bytes, "truncated.xrk");
            Assert.Single(data.Channels.Single(c => c.Name == "RPM").Values);
        }
    }
}

/// <summary>Writes a synthetic AiM logger stream, message by message.</summary>
internal sealed class XrkWriter
{
    private readonly List<byte> _b = new();

    public int Position => _b.Count;

    public byte[] ToArray() => _b.ToArray();

    public XrkWriter Raw(params byte[] bytes) { _b.AddRange(bytes); return this; }
    public XrkWriter Int32(int v) => Raw(BitConverter.GetBytes(v));
    public XrkWriter UInt16(int v) => Raw(BitConverter.GetBytes((ushort)v));

    /// <summary>'&lt;h' token length version '&gt;' payload '&lt;' token checksum '&gt;', the checksum being the payload's byte sum.</summary>
    public XrkWriter Header(string token, byte[] payload, byte version = 1)
    {
        var tok = new byte[4];
        Encoding.ASCII.GetBytes(token).CopyTo(tok, 0);   // a 3-letter token is padded with NUL
        int sum = 0;
        foreach (byte b in payload) sum += b;
        return Raw(0x3C, 0x68).Raw(tok).Int32(payload.Length).Raw(version, 0x3E)
              .Raw(payload)
              .Raw(0x3C).Raw(tok).UInt16(sum & 0xFFFF).Raw(0x3E);
    }

    public XrkWriter Chs(int index, string name, int sampleSize, int periodMs, int decoder, int sourceType = 1, int unit = 0)
    {
        var p = new byte[112];
        BitConverter.GetBytes((ushort)index).CopyTo(p, 0);
        p[12] = (byte)unit;
        p[16] = (byte)sourceType;
        p[20] = (byte)decoder;
        Encoding.ASCII.GetBytes(name.Length > 8 ? name[..8] : name).CopyTo(p, 24);
        Encoding.ASCII.GetBytes(name).CopyTo(p, 32);
        BitConverter.GetBytes((uint)(periodMs * 1000)).CopyTo(p, 64);
        p[72] = (byte)sampleSize;
        return Header("CHS", p);
    }

    /// <summary>A GPS record: the logger timecode and a u-blox NAV-SOL fix (a point at Lichtenberg).</summary>
    public XrkWriter Gps(int tc, uint itowMs)
    {
        var p = new byte[56];
        BitConverter.GetBytes(tc).CopyTo(p, 0);
        BitConverter.GetBytes(itowMs).CopyTo(p, 4);
        BitConverter.GetBytes((ushort)2441).CopyTo(p, 12);
        BitConverter.GetBytes(392565953).CopyTo(p, 16);
        BitConverter.GetBytes(93842789).CopyTo(p, 20);
        BitConverter.GetBytes(492270445).CopyTo(p, 24);
        BitConverter.GetBytes(150u).CopyTo(p, 28);
        BitConverter.GetBytes(1000).CopyTo(p, 32);
        return Header("GPS", p);
    }

    public XrkWriter Lap(int durationMs, int endMs, bool version2, int segment = 0, int number = 0)
    {
        var p = new byte[version2 ? 32 : 20];
        p[1] = (byte)segment;
        BitConverter.GetBytes((ushort)number).CopyTo(p, 2);
        BitConverter.GetBytes(durationMs).CopyTo(p, 4);
        if (version2)
        {
            BitConverter.GetBytes(durationMs - 3).CopyTo(p, 16);   // only tracks the duration in this form
            BitConverter.GetBytes(endMs).CopyTo(p, 28);
        }
        else BitConverter.GetBytes(endMs).CopyTo(p, 16);
        return Header("LAP", p, version: (byte)(version2 ? 2 : 3));
    }

    public XrkWriter S(int tc, int channel, params byte[] sample) =>
        Raw(0x28, 0x53).Int32(tc).UInt16(channel).Raw(sample).Raw(0x29);

    public XrkWriter M(int tc, int channel, int count, byte[] samples) =>
        Raw(0x28, 0x4D).Int32(tc).UInt16(channel).UInt16(count).Raw(samples).Raw(0x29);

    /// <summary>An expansion message: the channel shifted left by 3 with 4 in the low bits, the timecode at +7.</summary>
    public XrkWriter C(int tc, int channel, params byte[] sample) =>
        Raw(0x28, 0x63, 0x00).UInt16(channel << 3 | 4).Raw(0x84, 0x06).Int32(tc).Raw(sample).Raw(0x29);
}
