using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MyChron2Insta360.Core;

/// <summary>
/// Reads AiM .xrk / .xrz logger files directly, with no proprietary library involved.
///
/// The format is a stream of self-describing messages. Header messages are
/// "&lt;h" + token + length + version + "&gt;" + payload + "&lt;" + token + checksum + "&gt;", and carry the
/// channel definitions (CHS), GPS fixes, lap markers and session strings. Sample data arrives in "(S"
/// (one sample), "(G" (one sample for each channel of a group), "(M" (a burst) and "(c" (expansion
/// device) messages, whose length follows from the sample size their channel's CHS declares.
///
/// Some loggers also write data for channels they declare no CHS for: a MyChron 6 logs thirteen (the
/// thermocouple inputs, wheel speed, jackshaft, pitch and yaw angle and an orientation quaternion, as
/// another logger's CHS names the same ids). Their sample size is learned from the framing before the
/// main pass, so those messages are stepped over whole. Anything still unrecognised is skipped a byte at
/// a time until the stream re-syncs, and a data message found while re-syncing must also be plausible.
/// Stepping through the inside of an undefined message once found a false burst, made of timecode and
/// sample bytes, that swallowed 7 s of a race; nothing reported it.
///
/// Format knowledge comes from libxrk (https://github.com/m3rlin45/libxrk), MIT licensed, which builds
/// on TrackDataAnalysis by Scott Smith. See THIRD-PARTY-NOTICES.md. Nothing is copied or derived from
/// AiM's own library; this is an independent implementation of the same file format, checked against
/// AiM's library on a real session (identical sample times, values equal to float32 print precision) and
/// against RaceStudio's CSV export of nine more.
/// </summary>
public static class XrkBinary
{
    // Sample decoders, keyed by the channel's decoder_type byte.
    private enum Dec { I32, U16, I16, F32, U8, F16 }

    private static Dec Decoder(int type) => type switch
    {
        1 or 15 => Dec.U16,
        4 or 11 => Dec.I16,
        6 => Dec.F32,
        13 => Dec.U8,
        20 => Dec.F16,
        _ => Dec.I32,
    };

    /// <summary>Unit byte (low 7 bits) to unit string. The high bit marks a calibrated channel.</summary>
    private static readonly Dictionary<int, string> Units = new()
    {
        [1] = "%", [3] = "g", [4] = "deg", [5] = "deg/s", [6] = "", [9] = "Hz", [11] = "", [12] = "mm",
        [14] = "bar", [15] = "rpm", [16] = "km/h", [17] = "C", [18] = "ms", [19] = "Nm", [20] = "km/h",
        [21] = "mV", [22] = "l", [24] = "l/s", [26] = "time?", [27] = "A", [30] = "lambda",
        [31] = "gear", [33] = "%", [43] = "kg",
    };

    /// <summary>
    /// The longest span of time one "(M" burst may cover. Real bursts span a few hundred ms (20 samples
    /// at 50 Hz is 400 ms); the false one read from inside an undefined message claimed 1,049 s.
    /// </summary>
    private const int MaxBurstMs = 5000;

    /// <summary>The same limit as a sample count, for a channel whose period is zero or unknown.</summary>
    private const int MaxBurstSamples = 1024;

    /// <summary>
    /// While re-syncing, how far a data message's timecode may lie from the last accepted one. Real
    /// messages stay within about 1.3 s of each other; a false one carries whatever bytes it was cut from.
    /// </summary>
    private const long MaxResyncDriftMs = 60_000;

    /// <summary>Largest sample size tried when learning a channel that has no CHS.</summary>
    private const int MaxLearnedSize = 64;

    private sealed class Channel
    {
        public int Index;
        public string Name = "", ShortName = "", Unit = "";
        public int DecoderType, SampleSize, PeriodMs, SourceType;
        public double Scale = 1.0;
        public List<double> Times { get; } = new();
        public List<double> Values { get; } = new();
    }

    private sealed class State
    {
        public Dictionary<int, Channel> Channels = new();
        public Dictionary<int, int[]> Groups = new();
        public Dictionary<int, int> Undefined = new();    // learned sample size of ids that have no CHS
        public List<byte[]> Gps = new();
        public List<(int Number, long DurationMs, long EndMs)> Laps = new();
        public Dictionary<string, string> Strings = new(StringComparer.Ordinal);
        public long SkippedBytes;
        public long? LastTc;                               // timecode of the last accepted data message
        public long? LastGpsTc;                            // timecode of the last GPS record kept
        public int LastLapNumber = -1;                     // lap number of the last LAP record kept
    }

    /// <summary>
    /// A data message that frames: its kind letter, total length, timecode, channel or group index, the
    /// number of samples, where they start, and the channel's period (bursts only).
    /// </summary>
    private readonly record struct Data(byte Kind, int Length, int Tc, int Index, int Count, int Offset, int PeriodMs);

    public static XrkData Load(string path) => Load(File.ReadAllBytes(path), path);

    /// <summary>Parses a logger file already in memory; <paramref name="path"/> only names it.</summary>
    internal static XrkData Load(byte[] raw, string path)
    {
        byte[] bytes = Decompress(raw);
        var state = new State { Undefined = LearnUndefinedChannels(bytes) };
        Walk(bytes, state, 0);

        var data = new XrkData();
        data.Gps.Name = Path.GetFileNameWithoutExtension(path);
        data.Gps.SourceFile = Path.GetFullPath(path);

        // Times are logger timecodes in milliseconds; everything is reported from the session start,
        // which is the earliest timecode any channel or GPS fix carries.
        long origin = long.MaxValue;
        foreach (var c in state.Channels.Values)
            if (c.Times.Count > 0) origin = Math.Min(origin, (long)c.Times[0]);
        foreach (var g in state.Gps)
            if (g.Length >= 4) origin = Math.Min(origin, BinaryPrimitives.ReadInt32LittleEndian(g));
        if (origin == long.MaxValue) origin = 0;

        BuildChannels(state, data, origin);
        BuildGps(state, data, origin);
        BuildLaps(state, data, origin);
        ReadInfo(state, data);
        data.Info.UnreadBytes = state.SkippedBytes;
        data.Info.TotalBytes = bytes.Length;
        data.Info.UndefinedChannels = state.Undefined.Count;
        return data;
    }

    /// <summary>An .xrz is just a zlib-compressed .xrk.</summary>
    private static byte[] Decompress(byte[] raw)
    {
        if (raw.Length < 2 || raw[0] != 0x78) return raw;
        try
        {
            using var src = new MemoryStream(raw);
            using var z = new ZLibStream(src, CompressionMode.Decompress);
            using var outp = new MemoryStream(raw.Length * 4);
            z.CopyTo(outp);
            return outp.ToArray();
        }
        catch (InvalidDataException) { return raw; }
    }

    private static void Walk(ReadOnlySpan<byte> d, State s, int depth)
    {
        int i = 0;
        bool due = true;   // a message is due here: at the start, or right after the previous one
        while (i < d.Length - 1)
        {
            var rest = d[i..];
            int n = HeaderLength(rest);
            if (n > 0)
            {
                OnHeader(TokenName(BinaryPrimitives.ReadUInt32LittleEndian(rest[2..])), rest.Slice(12, n - 20), s, depth);
                i += n;
                due = true;
                continue;
            }
            if (rest[0] == 0x28 && FrameData(rest, s, out var m) && Plausible(rest, m, s, due))
            {
                OnData(rest, m, s);
                s.LastTc = m.Tc;
                i += m.Length;
                due = true;
                continue;
            }
            s.SkippedBytes++;
            i++;
            due = false;
        }
    }

    /// <summary>
    /// The length of the complete header message that starts at d[0], or 0. Complete means its closing
    /// '&lt;' token checksum '&gt;' sits where the length puts it, repeats the opening token, and carries the
    /// byte sum of the payload, which is what every reference reader requires.
    /// </summary>
    private static int HeaderLength(ReadOnlySpan<byte> d)
    {
        if (d.Length < 20 || d[0] != 0x3C || d[1] != 0x68 || d[11] != 0x3E) return 0;
        int len = BinaryPrimitives.ReadInt32LittleEndian(d[6..]);
        if (len < 0 || len > d.Length - 20) return 0;
        int end = 12 + len + 8;
        if (d[end - 8] != 0x3C || d[end - 1] != 0x3E || !d.Slice(2, 4).SequenceEqual(d.Slice(end - 7, 4))) return 0;
        uint sum = 0;
        foreach (byte b in d.Slice(12, len)) sum += b;
        return (ushort)sum == BinaryPrimitives.ReadUInt16LittleEndian(d[(end - 3)..]) ? end : 0;
    }

    /// <summary>Tokens are a little-endian uint32 of 3 or 4 ASCII characters, 3 padded with a space or NUL.</summary>
    private static string TokenName(uint token)
    {
        Span<char> c = stackalloc char[4];
        for (int k = 0; k < 4; k++) c[k] = (char)((token >> (8 * k)) & 0xFF);
        return new string(c).TrimEnd(' ', '\0');
    }

    private static void OnHeader(string token, ReadOnlySpan<byte> p, State s, int depth)
    {
        switch (token)
        {
            case "CNF":
            case "ENF":
                if (depth < 8) Walk(p, s, depth + 1);   // configuration blocks nest
                break;

            case "CHS" when p.Length >= 112:
            {
                int idx = BinaryPrimitives.ReadUInt16LittleEndian(p);
                // The configuration is written more than once. A repeated CHS only renames its channel,
                // as in AiM's library and the reference readers, and what was collected for it stays.
                if (s.Channels.TryGetValue(idx, out var known))
                {
                    known.ShortName = NullTerm(p.Slice(24, 8));
                    known.Name = NullTerm(p.Slice(32, 24));
                    break;
                }
                int unitByte = p[12];
                string unit = Units.GetValueOrDefault(unitByte & 0x7F, "");
                // A calibrated millivolt channel is reported in volts, which is how the logger's own
                // battery channel comes out at 4.07 V rather than 4074.
                bool mvToV = (unitByte & 0x80) != 0 && unit == "mV";
                s.Channels[idx] = new Channel
                {
                    Index = idx,
                    SourceType = p[16],
                    DecoderType = p[20],
                    ShortName = NullTerm(p.Slice(24, 8)),
                    Name = NullTerm(p.Slice(32, 24)),
                    PeriodMs = (int)(BinaryPrimitives.ReadUInt32LittleEndian(p[64..]) / 1000),
                    SampleSize = p[72],
                    Unit = mvToV ? "V" : unit,
                    Scale = mvToV ? 0.001 : 1.0,
                };
                break;
            }

            case "GRP" when p.Length >= 4:
            {
                int gi = BinaryPrimitives.ReadUInt16LittleEndian(p);
                int n = BinaryPrimitives.ReadUInt16LittleEndian(p[2..]);
                if (4 + n * 2 > p.Length) break;
                var members = new int[n];
                for (int k = 0; k < n; k++) members[k] = BinaryPrimitives.ReadUInt16LittleEndian(p[(4 + k * 2)..]);
                s.Groups[gi] = members;
                break;
            }

            case "GPS":
            case "GPS1":
            {
                if (p.Length < 56) break;
                // A logger sometimes writes a block of the file twice. A record no later than the last
                // one kept is such a copy, and is left out so the track never steps back in time.
                long tc = BinaryPrimitives.ReadInt32LittleEndian(p);
                if (s.LastGpsTc is long last && tc <= last) break;
                s.LastGpsTc = tc;
                s.Gps.Add(p[..56].ToArray());
                break;
            }

            case "LAP" when p.Length >= 20:
            {
                // Only segment 0 is a lap; other segments are split times inside it. A lap number
                // repeated straight after itself is the same lap written again. Both rules are AiM's
                // library's and the reference readers'.
                int number = BinaryPrimitives.ReadUInt16LittleEndian(p[2..]);
                if (p[1] != 0 || number == s.LastLapNumber) break;
                s.LastLapNumber = number;
                // The 32-byte form (version 2) keeps the lap's end time at +28; its +16 only tracks the
                // duration.
                s.Laps.Add((s.Laps.Count + 1,
                            BinaryPrimitives.ReadUInt32LittleEndian(p[4..]),
                            BinaryPrimitives.ReadUInt32LittleEndian(p.Length >= 32 ? p[28..] : p[16..])));
                break;
            }

            // Session strings. Keep the first non-empty one: the file repeats some of these empty.
            case "RCR": case "VEH": case "CMP": case "VTY": case "NDV":
            {
                string v = NullTerm(p);
                if (v.Length > 0 && !s.Strings.ContainsKey(token)) s.Strings[token] = v;
                break;
            }

            // The track, though, is the last one named: the first is whatever the logger had loaded when
            // it was switched on, often the previous outing's track, and a later record replaces it once
            // the logger has found where it is.
            case "TRK":
            {
                string v = NullTerm(p);
                if (v.Length > 0) s.Strings[token] = v;
                break;
            }
        }
    }

    /// <summary>The sample size of a channel: from its CHS, else learned, else 0 (unknown).</summary>
    private static int SampleSize(State s, int idx) =>
        s.Channels.TryGetValue(idx, out var ch) && ch.SampleSize > 0 ? ch.SampleSize : s.Undefined.GetValueOrDefault(idx);

    /// <summary>The sample size a channel's CHS declares, or 0 without one.</summary>
    private static int DefinedSize(State s, int idx) => s.Channels.TryGetValue(idx, out var ch) ? ch.SampleSize : 0;

    /// <summary>
    /// Whether a data message frames at d[0]: its channel's (or group's) sample sizes are known, a burst
    /// is of a believable length, and the closing ')' sits exactly where the sizes put it.
    /// </summary>
    private static bool FrameData(ReadOnlySpan<byte> d, State s, out Data m)
    {
        m = default;
        if (d.Length < 10) return false;   // the shortest message: "(S" + tc + channel + 1 byte + ")"
        switch (d[1])
        {
            case 0x53:   // '(S' one sample
            {
                int idx = BinaryPrimitives.ReadUInt16LittleEndian(d[6..]);
                int size = SampleSize(s, idx);
                int total = 9 + size;
                if (size == 0 || total > d.Length || d[total - 1] != 0x29) return false;
                m = new Data(0x53, total, BinaryPrimitives.ReadInt32LittleEndian(d[2..]), idx, 1, 8, 0);
                return true;
            }

            case 0x47:   // '(G' one sample for each channel of a group
            {
                // Members without a CHS add no bytes, as in the reference readers, learned size or not.
                int gi = BinaryPrimitives.ReadUInt16LittleEndian(d[6..]);
                if (!s.Groups.TryGetValue(gi, out var members)) return false;
                long width = 0;
                foreach (int member in members) width += DefinedSize(s, member);
                long total = 9 + width;
                if (width == 0 || total > d.Length || d[(int)total - 1] != 0x29) return false;
                m = new Data(0x47, (int)total, BinaryPrimitives.ReadInt32LittleEndian(d[2..]), gi, 1, 8, 0);
                return true;
            }

            case 0x4D:   // '(M' a burst, one sample per period
            {
                if (d.Length < 12) return false;
                int idx = BinaryPrimitives.ReadUInt16LittleEndian(d[6..]);
                int count = BinaryPrimitives.ReadUInt16LittleEndian(d[8..]);
                int size = SampleSize(s, idx);
                int period = s.Channels.TryGetValue(idx, out var ch) ? ch.PeriodMs : 0;
                if (size == 0 || count == 0) return false;
                if (period > 0 ? (long)count * period > MaxBurstMs : count > MaxBurstSamples) return false;
                long total = 11 + (long)size * count;
                if (total > d.Length || d[(int)total - 1] != 0x29) return false;
                m = new Data(0x4D, (int)total, BinaryPrimitives.ReadInt32LittleEndian(d[2..]), idx, count, 10, period);
                return true;
            }

            case 0x63:   // '(c' expansion device, the form with tc at +7 and one CHS-sized sample at +11
            {
                if (d.Length < 13 || d[2] != 0x00 || d[5] != 0x84 || d[6] != 0x06) return false;
                int field = BinaryPrimitives.ReadUInt16LittleEndian(d[3..]);
                if ((field & 7) != 4) return false;
                int idx = field >> 3;
                int size = SampleSize(s, idx);
                int total = 12 + size;
                if (size == 0 || total > d.Length || d[total - 1] != 0x29) return false;
                m = new Data(0x63, total, BinaryPrimitives.ReadInt32LittleEndian(d[7..]), idx, 1, 11, 0);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// What a framed data message must also pass. Where no message is due (while re-syncing) it must be
    /// followed by the start of another message or the end, and carry a timecode near the last accepted
    /// one, unless the data after it agrees with its own timecode (the logger's clock really jumped).
    /// And one longer than a short burst must not contain a complete header: a real message never does,
    /// and a false one long enough to do damage nearly always swallows a GPS record.
    /// </summary>
    private static bool Plausible(ReadOnlySpan<byte> d, in Data m, State s, bool due)
    {
        if (!due)
        {
            var after = d[m.Length..];
            if (!(after.Length == 0 || IsDataStart(after) || HeaderLength(after) > 0)) return false;
            if (s.LastTc is long last)
            {
                long lastSample = m.Tc + (long)(m.Count - 1) * m.PeriodMs;
                bool near = Math.Abs(m.Tc - last) <= MaxResyncDriftMs && Math.Abs(lastSample - last) <= MaxResyncDriftMs;
                if (!near && !FollowedByAgreeingData(after, s, m.Tc)) return false;
            }
        }
        return m.Length <= 64 || !ContainsHeader(d.Slice(1, m.Length - 1));
    }

    /// <summary>
    /// Whether two more data messages follow, back to back (complete headers in between are stepped
    /// over), with timecodes near <paramref name="tc"/>. After a real jump in the logger's clock the data
    /// that follows agrees with the first message; after a false one, cut from unrelated bytes, it does not.
    /// </summary>
    private static bool FollowedByAgreeingData(ReadOnlySpan<byte> d, State s, int tc)
    {
        int found = 0;
        for (int step = 0; step < 16 && found < 2; step++)
        {
            int n = HeaderLength(d);
            if (n > 0) { d = d[n..]; continue; }
            if (d.Length == 0 || d[0] != 0x28 || !FrameData(d, s, out var next) ||
                Math.Abs((long)next.Tc - tc) > MaxResyncDriftMs) return false;
            found++;
            d = d[next.Length..];
        }
        return found == 2;
    }

    private static bool ContainsHeader(ReadOnlySpan<byte> d)
    {
        for (int at = d.IndexOf("<h"u8); at >= 0; at = Next(d, at, "<h"u8))
            if (HeaderLength(d[at..]) > 0) return true;
        return false;
    }

    private static bool IsDataStart(ReadOnlySpan<byte> d) =>
        d.Length >= 2 && d[0] == 0x28 && d[1] is 0x53 or 0x47 or 0x4D or 0x63;

    private static int Next(ReadOnlySpan<byte> d, int at, ReadOnlySpan<byte> what)
    {
        int k = d[(at + 1)..].IndexOf(what);
        return k < 0 ? -1 : at + 1 + k;
    }

    /// <summary>
    /// Learns the sample size of each channel id that carries "(S" or "(M" data but has no CHS anywhere
    /// in the file. A candidate is such a message where a message can begin: at the start of the buffer,
    /// or right after the ')' or '&gt;' that ends another. A size fits a candidate when it puts the closing
    /// ')' where one is and the start of another message (or the end) right after it. The smallest size
    /// that fits at least 90% of an id's candidates wins, since a size plus the following message's
    /// length fits as well. On every real MyChron 6 file this gives the sizes another logger's CHS
    /// declares for the same ids, and gives none to any other id.
    /// </summary>
    private static Dictionary<int, int> LearnUndefinedChannels(ReadOnlySpan<byte> d)
    {
        var defined = new HashSet<int>();
        for (int at = d.IndexOf("<hCHS"u8); at >= 0; at = Next(d, at, "<hCHS"u8))
            if (HeaderLength(d[at..]) >= 20 + 112) defined.Add(BinaryPrimitives.ReadUInt16LittleEndian(d[(at + 12)..]));

        var seen = new Dictionary<int, int>();
        var fits = new Dictionary<int, int[]>();
        for (int at = d.IndexOf("("u8); at >= 0; at = Next(d, at, "("u8))
        {
            if (at + 11 > d.Length || (d[at + 1] != 0x53 && d[at + 1] != 0x4D)) continue;
            if (at > 0 && d[at - 1] != 0x29 && d[at - 1] != 0x3E) continue;
            int idx = BinaryPrimitives.ReadUInt16LittleEndian(d[(at + 6)..]);
            if (defined.Contains(idx)) continue;
            bool burst = d[at + 1] == 0x4D;
            int count = burst ? BinaryPrimitives.ReadUInt16LittleEndian(d[(at + 8)..]) : 1;
            if (count == 0 || count > MaxBurstSamples) continue;

            seen[idx] = seen.GetValueOrDefault(idx) + 1;
            if (!fits.TryGetValue(idx, out var votes)) fits[idx] = votes = new int[MaxLearnedSize + 1];
            for (int size = 1; size <= MaxLearnedSize; size++)
            {
                long end = at + (burst ? 11 + (long)size * count : 9 + size);
                if (end > d.Length) break;   // a larger size only reaches further
                var after = d[(int)end..];
                if (d[(int)end - 1] == 0x29 &&
                    (after.Length == 0 || IsDataStart(after) || (after.Length >= 2 && after[0] == 0x3C && after[1] == 0x68)))
                    votes[size]++;
            }
        }

        var learned = new Dictionary<int, int>();
        foreach (var (idx, n) in seen)
        {
            if (n < 3) continue;
            for (int size = 1; size <= MaxLearnedSize; size++)
                if (fits[idx][size] * 10 >= n * 9) { learned[idx] = size; break; }
        }
        return learned;
    }

    /// <summary>Stores the samples of an accepted data message. Channels without a CHS are only stepped over.</summary>
    private static void OnData(ReadOnlySpan<byte> d, in Data m, State s)
    {
        switch (m.Kind)
        {
            case 0x47:
            {
                int at = m.Offset;
                foreach (int member in s.Groups[m.Index])
                {
                    if (!s.Channels.TryGetValue(member, out var c) || c.SampleSize == 0) continue;
                    Add(c, m.Tc, d.Slice(at, c.SampleSize));
                    at += c.SampleSize;
                }
                break;
            }

            case 0x4D:
                if (s.Channels.TryGetValue(m.Index, out var ch) && ch.SampleSize > 0)
                    for (int k = 0; k < m.Count; k++)
                        Add(ch, m.Tc + (long)k * m.PeriodMs, d.Slice(m.Offset + k * ch.SampleSize, ch.SampleSize));
                break;

            default:   // '(S' and '(c' carry one sample
                if (s.Channels.TryGetValue(m.Index, out var one) && one.SampleSize > 0)
                    Add(one, m.Tc, d.Slice(m.Offset, one.SampleSize));
                break;
        }
    }

    private static void Add(Channel ch, long timecodeMs, ReadOnlySpan<byte> raw)
    {
        // A sample no later than the channel's last one is a copy, from a block of the file written
        // twice; AiM's library keeps only samples later than the last, so a channel never steps back.
        if (ch.Times.Count > 0 && timecodeMs <= ch.Times[^1]) return;
        double v = Decoder(ch.DecoderType) switch
        {
            Dec.F16 => (double)BitConverter.ToHalf(raw),
            Dec.U16 => BinaryPrimitives.ReadUInt16LittleEndian(raw),
            Dec.I16 => BinaryPrimitives.ReadInt16LittleEndian(raw),
            Dec.F32 => BinaryPrimitives.ReadSingleLittleEndian(raw),
            Dec.U8 => raw[0],
            _ => raw.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(raw) : 0,
        };
        ch.Times.Add(timecodeMs);
        ch.Values.Add(v * ch.Scale);
    }

    private static void BuildChannels(State s, XrkData data, long origin)
    {
        var accel = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);
        var gyro = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);

        foreach (var ch in s.Channels.Values.OrderBy(c => c.Index))
        {
            if (ch.Values.Count == 0) continue;
            // Source type 4 is the logger's own computed set (master clock, lap and predictive times,
            // best-lap differences, alarm thresholds, CAN containers) and 5 is the GPS container, which
            // is read from the GPS messages instead. Everything else is a real logged channel, so a
            // logger with CAN or expansion probes keeps those. One kind of computed channel is a real
            // measurement too: a voltage, which is how a MyChron 5S logs its battery.
            if (ch.SourceType == 5 || (ch.SourceType == 4 && ch.Unit != "V")) continue;
            if (ch.Name.StartsWith("Accelerometer", StringComparison.OrdinalIgnoreCase)) { accel[ch.Name] = ch; continue; }
            if (ch.Name.StartsWith("Gyro", StringComparison.OrdinalIgnoreCase)) { gyro[ch.Name] = ch; continue; }

            var series = new ChannelSeries { Name = ch.Name, Units = ch.Unit, SourceFile = data.Gps.SourceFile };
            for (int i = 0; i < ch.Values.Count; i++)
            {
                series.Times.Add((ch.Times[i] - origin) / 1000.0);
                series.Values.Add(ch.Values[i]);
            }
            data.Channels.Add(series);
        }

        data.Imu.AddRange(ImuBuilder.Join(Triax(accel, "AccelerometerX", "AccelerometerY", "AccelerometerZ", origin),
                                          Triax(gyro, "GyroX", "GyroY", "GyroZ", origin)));
    }

    private static List<ImuBuilder.Triax> Triax(Dictionary<string, Channel> src, string x, string y, string z, long origin)
    {
        var list = new List<ImuBuilder.Triax>();
        if (!src.TryGetValue(x, out var cx) || !src.TryGetValue(y, out var cy) || !src.TryGetValue(z, out var cz))
            return list;
        int n = Math.Min(cx.Values.Count, Math.Min(cy.Values.Count, cz.Values.Count));
        for (int i = 0; i < n; i++)
            list.Add(new ImuBuilder.Triax((cx.Times[i] - origin) / 1000.0, cx.Values[i], cy.Values[i], cz.Values[i]));
        return list;
    }

    /// <summary>GPS fixes are a 4 byte logger timecode followed by a u-blox NAV-SOL record.</summary>
    private static void BuildGps(State s, XrkData data, long origin)
    {
        foreach (var g in s.Gps)
        {
            var p = (ReadOnlySpan<byte>)g;
            int tc = BinaryPrimitives.ReadInt32LittleEndian(p);
            uint itow = BinaryPrimitives.ReadUInt32LittleEndian(p[4..]);
            int week = BinaryPrimitives.ReadUInt16LittleEndian(p[12..]);
            double ex = BinaryPrimitives.ReadInt32LittleEndian(p[16..]) / 100.0;   // cm
            double ey = BinaryPrimitives.ReadInt32LittleEndian(p[20..]) / 100.0;
            double ez = BinaryPrimitives.ReadInt32LittleEndian(p[24..]) / 100.0;
            double pAcc = BinaryPrimitives.ReadUInt32LittleEndian(p[28..]) / 100.0;
            double vx = BinaryPrimitives.ReadInt32LittleEndian(p[32..]) / 100.0;   // cm/s
            double vy = BinaryPrimitives.ReadInt32LittleEndian(p[36..]) / 100.0;
            double vz = BinaryPrimitives.ReadInt32LittleEndian(p[40..]) / 100.0;

            var (lat, lon, alt) = XrkReader.EcefToGeodetic(ex, ey, ez);
            if (week > 0 && data.Info.GpsWeek == 0) { data.Info.GpsWeek = week; data.Gps.GpsWeek = week; }
            data.Gps.Samples.Add(new GpsSample
            {
                TimeRel = (tc - origin) / 1000.0,
                ItowMs = itow,
                Lat = lat,
                Lon = lon,
                Alt = alt,
                SpeedMs = Math.Sqrt(vx * vx + vy * vy + vz * vz),
                AccuracyM = pAcc,
            });
        }

        if (data.Gps.Samples.Count > 1)
        {
            double span = data.Gps.Samples[^1].TimeRel - data.Gps.Samples[0].TimeRel;
            if (span > 0) data.Gps.NativeHz = (data.Gps.Samples.Count - 1) / span;
        }
    }

    private static void BuildLaps(State s, XrkData data, long origin)
    {
        foreach (var (number, durationMs, endMs) in s.Laps)
        {
            double duration = durationMs / 1000.0;
            double start = (endMs - origin) / 1000.0 - duration;
            data.Laps.Add((number, Math.Max(0, start), duration));
        }
    }

    private static void ReadInfo(State s, XrkData data)
    {
        data.Info.Racer = s.Strings.GetValueOrDefault("RCR", "");
        data.Info.Vehicle = s.Strings.GetValueOrDefault("VEH", "");
        data.Info.Championship = s.Strings.GetValueOrDefault("CMP", "");
        // AUTO_TRACK is the logger's name for a track it detected but has no name for.
        string track = s.Strings.GetValueOrDefault("TRK", "");
        data.Info.Track = track.Equals("AUTO_TRACK", StringComparison.OrdinalIgnoreCase) ? "" : track;
        data.Info.SessionType = s.Strings.GetValueOrDefault("VTY", "");
        if (data.Gps.Samples.Count > 0 && data.Info.GpsWeek > 0)
            data.Info.StartLocal = ItowTime.FromWeek(data.Info.GpsWeek, data.Gps.Samples[0].ItowMs).ToLocalTime();
        if (data.Imu.Count > 0) data.Info.DurationS = data.Imu[^1].ElapsedS;
    }

    private static string NullTerm(ReadOnlySpan<byte> b)
    {
        int z = b.IndexOf((byte)0);
        if (z >= 0) b = b[..z];
        return Encoding.ASCII.GetString(b).Trim();
    }
}
