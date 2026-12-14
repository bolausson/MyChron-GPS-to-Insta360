# AiM XRK and XRZ files: format notes and reader rules

**Status:** verified December 2026 against real MyChron 6 and MyChron 5S sessions, AiM's own
reading library, RaceStudio 3's CSV export and the libxrk test corpus. Matches MyChron2Insta360
1.4.3, whose reader is [`src/MyChron2Insta360.Core/XrkBinary.cs`](../src/MyChron2Insta360.Core/XrkBinary.cs).

## Who this is for

This page describes AiM's `.xrk` and `.xrz` logger files well enough to write a reader from
scratch. It also lists every rule our reader follows and why. It is written for a developer, or an
LLM that a developer points at it. Where a detail was learned the hard way, the page gives the
bytes, so the claim can be checked instead of trusted.

You do not need any code from this repository to use it: everything here describes the file
format. The other public reference is [libxrk](https://github.com/m3rlin45/libxrk) (MIT licensed),
cited below where it covers more loggers than we have.

**Conventions**

- All integers are little-endian.
- Offsets inside a message count from the first byte of its payload, unless stated otherwise.
- **tc** is a logger timecode: a signed 32-bit count of milliseconds on the logger's own clock.
  Every channel sample and every GPS fix carries one, so they share one time base.
- **a_0242** is the session used for every worked example:
  `Bjoern_72_Lichtenberg_Race_35004726_a_0242.xrz_SN35004726.xrk`.
  - MyChron 6, 24 October 2026, 69 minutes, 58 laps, 25,174,723 bytes.
  - Its RaceStudio 3 export in "RaceStudio 2 CSV" format is
    `Bjoern_72_Lichtenberg_Race_35004726_a_0242.xrz_SN35004726.xrk.000000033.csv`.
  - Both files are available from the repository owner on request; they are not in this repository.

## The rules in short

If you read nothing else, read these. The numbers point to the sections that explain them.

1. An `.xrz` is a zlib-compressed `.xrk`. Inflate it, then parse the result (section 1).
2. The file is an unbroken sequence of messages, header messages `<h...>` and data messages
   `(...)`. A correct reader accounts for every byte (section 2).
3. Accept a header message only when it is complete. The closing tag must sit where the length
   puts it, repeat the token, and carry a checksum equal to the byte sum of the payload (section 3).
4. A data message's length follows from the sample size in its channel's definition (CHS). The
   definitions come first in the file (sections 4 and 5).
5. A MyChron 6 logs 13 channels that have no CHS. Learn their sample size from the framing before
   the main pass and step over their messages whole. Never walk through them byte by byte
   (section 6).
6. When you do have to skip bytes to find the next message, distrust what you find. A false data
   message can frame perfectly and swallow seconds of real data (sections 7 and 8).
7. Drop a sample whose tc is not later than its channel's last kept sample, and a GPS fix whose tc is
   not later than the last kept fix: loggers sometimes write a block twice (section 5).
8. Absolute time comes from GPS: UTC = 1980-01-06 00:00:00 + week x 604,800 s + iTOW - 18 s,
   summed in integer milliseconds (section 9).
9. Only segment-0 LAP records are laps. A lap number repeated right after itself is the same lap
   written again (section 10).
10. RaceStudio's CSV export is not ground truth where it draws straight lines: it has the same blind
    spot. Count the checksum-valid GPS records instead (sections 8 and 13).

## 1. Files

- **`.xrk`**: the raw logger file.
- **`.xrz`**: the same bytes compressed with zlib. The first byte is 0x78, the second 0x01, 0x9C
  or 0xDA. In Node, `zlib.inflateSync`. libxrk notes that some `.xrz` files are truncated, so keep
  what inflates.
- In our files an `.xrz` inflates to a byte-exact prefix of the matching `.xrk`.
  - RaceStudio appends a few header messages to the `.xrk` when it downloads a session:
    RCR (racer), VEH (vehicle), CMP (championship), VTY (session type) and NTE (note). That adds 44
    to 132 bytes in our files.
  - On a_0242 the logger's own copies of RCR, VEH, CMP and VTY are empty. Only RaceStudio's
    appended copies (version byte 0) carry the values.
- Read the whole file into memory: a 69-minute session is 25 MB.

## 2. The message stream

There are two kinds of message:

```
Header:  '<' 'h' token:u32 len:i32 version:u8 '>'  payload[len]  '<' token:u32 checksum:u16 '>'
Data:    '(' kind:u8 ...fields and samples... ')'
```

In a healthy file the messages follow each other with no gap.

- a_0242 tiles completely, with zero bytes left over:

  | Top-level messages | Count |
  |---|---|
  | Header | 105,456 |
  | `(S` | 766,523 |
  | `(M` | 237,682 |
  | Total | 1,109,661 |

  - These counts are top level only; the CNF payloads hold more headers.
  - a_0242 has no `(G` or `(c` messages.
- libxrk's survey of 812 files (its `spec/docs/companion.md`, section 10) found small leftover
  fragments in two places, plus rarely mid-file:
  - after the ODO record at the start of the data;
  - before RaceStudio's appended records at the end;
  - mid-file, where one message was written over another.
- Each fragment costs one sample. A skip of thousands of bytes is never normal.

**The parsing loop**, at position i:

1. If a complete header message starts here (section 3), handle it and jump past it.
2. Otherwise, if a data message frames here (section 5), handle it and jump past it. If bytes were
   skipped just before i, it must also pass the re-sync checks of section 7.
3. Otherwise skip one byte and count it.

Keep the count of skipped bytes and show it somewhere. It is the best single health signal, and
it is zero or a few dozen bytes on a good file.

## 3. Header messages

| Offset from `<` | Size | Field |
|---|---|---|
| 0 | 2 | `<h` |
| 2 | 4 | token: 3 or 4 ASCII characters. 3-letter tokens are padded with a NUL byte: `CHS\0`, `GPS\0` |
| 6 | 4 | len: payload length, i32 |
| 10 | 1 | version |
| 11 | 1 | `>` |
| 12 | len | payload |
| 12 + len | 1 | `<` |
| 13 + len | 4 | the token again |
| 17 + len | 2 | checksum: the sum of the payload bytes, modulo 65,536 |
| 19 + len | 1 | `>` |

The total length is 20 + len. Accept a header only when all of these hold:

- byte 11 is `>`;
- len is not negative and the message fits in the file;
- the closing `<` and `>` are where len puts them;
- the closing token repeats the opening token;
- the checksum matches.

The checksum held for all 573,779 header messages in our 20 files. Without it, a run of sample
bytes that happens to contain `<h` and a `>` in the right places can pass as a header.

The token padding was a NUL byte in every file we have; trimming spaces as well costs nothing.

**CNF and ENF** payloads contain more header messages, including the CHS definitions. Parse them
recursively with the same loop.

### Tokens in a_0242

| Token | Payload bytes (version) | Count | Holds | We use it |
|---|---|---|---|---|
| CNF | 158, 7,124 | 2 | Configuration blocks: CHS, CDE, FT1 and more inside | Parse recursively |
| CHS | 112 | 27 | Channel definition (section 4) | Yes |
| GRP | | 0 here | Channel group for `(G` messages (section 5) | Yes |
| GPS | 56 | 103,275 | One GPS fix, 25 Hz (section 9) | Yes |
| GSAT | 132 | 2,064 | Satellite status, about every 2 s | No |
| LAP | 20 (v3) | 58 | Lap marker (section 10) | Yes |
| ODO | 384 | 32 | Odometers | No |
| TRK | 96 (v2) | 1 | Track; the name is the NUL-terminated text at offset 0: `Lichtenberg` | Name only |
| TMD, TMT | 11, 9 | 1 each | The logger's local date and time as text: `10/24/2026`, `16:44:14` | See section 11 |
| RCR, VEH, CMP, VTY | 1 (logger, empty) and 6, 2, 16, 4 (RaceStudio) | 2 each | `Bjoern`, `72`, `55 Runden Rennen`, `Race` | Yes |
| NTE | 4 | 1 | Note from RaceStudio: `Rain` | No |
| NDV | 1 | 1 | Empty | No |
| HWNF | 53 | 1 | Hardware description, text (below) | No |
| CDE | 6 | 27 | One per channel | No |
| FT1, GPSR, SRC, SSP, BUCN, RACM, VET, PDLT, +DM, +LM, +TP | various | 1 to 18 | Logger setup | No |

The HWNF text of a_0242 is `WiFi=ESP32|Reg=eu|LSM6DSV16X|Led=PI33TB|MYC68B|M101|`. LSM6DSV16X is
the IMU chip.

## 4. Channel definitions (CHS)

A CHS payload is 112 bytes:

| Offset | Type | Field |
|---|---|---|
| 0 | u16 | Channel index, which data messages refer to |
| 12 | u8 | Unit: the low 7 bits are a unit code, the high bit marks a calibrated channel |
| 16 | u8 | Source type: 1 logger sensor, 2 RPM input, 4 computed by the logger, 5 GPS container |
| 20 | u8 | Decoder type: how to read one sample |
| 24 | char[8] | Short name, NUL-terminated |
| 32 | char[24] | Name, NUL-terminated, such as `RPM`, `Steering Angle`, `AccelerometerX` |
| 64 | u32 | Sample period in microseconds; 0 for irregular channels |
| 72 | u8 | Sample size in bytes |

The bytes not listed are catalogued in libxrk's `spec/docs/unknown_regions.md`.

**Decoder types** as we read them:

| Decoder type | Sample |
|---|---|
| 1, 15 | u16 |
| 4, 11 | i16 |
| 6 | f32 |
| 13 | u8 |
| 20 | f16 (IEEE half precision) |
| anything else | i32 |

libxrk's table (its `spec/docs/companion.md`, section 3) has two refinements for other loggers:

- Decoder 15 is a gear channel stored as an ASCII character: `N` means 0, `1` means 1, and so on.
- Loggers write IEEE infinity as a "no value" marker in float channels. For example, f16 0x7C00
  (+inf) appears on every sample of an unconnected External Voltage input.
  - AiM's library reports such samples as 0; libxrk reports NaN.
  - Treat them as missing.

**Units.** Decoded values are already in the channel's unit:

| Code | Unit | Code | Unit | Code | Unit |
|---|---|---|---|---|---|
| 1 | % | 14 | bar | 22 | l |
| 3 | g | 15 | rpm | 24 | l/s |
| 4 | deg | 16 | km/h | 27 | A |
| 5 | deg/s | 17 | °C | 30 | lambda |
| 6 | none | 18 | ms | 31 | gear |
| 9 | Hz | 19 | Nm | 33 | % |
| 11 | none | 20 | km/h | 43 | kg |
| 12 | mm | 21 | mV | | |

- **One exception:** a calibrated millivolt channel (unit byte 0x95, which is 21 with the high bit
  set) is stored in millivolts and reported in volts. Multiply it by 0.001.
  - That is how a logger battery reads 4.07 V rather than 4074.
- The high bit appears on other units too: on a_0242, AccelerometerY 0x83, GyroY 0x85 and
  Steering Angle 0x84. It changes nothing for those.

**A repeated CHS.** The configuration is written more than once. A later CHS for an index already
defined only renames that channel: keep the samples collected so far. AiM's library and libxrk do
the same.

### The channels of a_0242

| Index | Name | Unit byte | Source | Decoder | Period (µs) | Size |
|---|---|---|---|---|---|---|
| 0 | Master Clk | 0x12 | 4 | 3 | 100,000 | 4 |
| 1 | Lap Time | 0x9A | 4 | 31 | 0 | 20 |
| 2 | Predictive Time | 0x92 | 4 | 12 | 1,000,000 | 4 |
| 3 to 6 | Best Run Diff, Best Today Diff, Prev Lap Diff, Ref Lap Diff | 0x92 or 0x12 | 4 | 24 | 1,000,000 | 4 |
| 20, 21, 22 | AccelerometerX, Y, Z | 0x03, 0x83, 0x03 | 1 | 20 | 20,000 | 2 |
| 23, 24, 25 | GyroX, Y, Z | 0x05, 0x85, 0x05 | 1 | 20 | 20,000 | 2 |
| 26 | Logger Temperature | 0x11 | 1 | 20 | 1,000,000 | 2 |
| 27 | Internal Batt | 0x95 | 1 | 20 | 1,000,000 | 2 |
| 28 | RPM | 0x0F | 2 | 4 | 50,000 | 2 |
| 31 | Luminosity | 0x21 | 1 | 20 | 100,000 | 2 |
| 33 | Steering Angle | 0x84 | 1 | 20 | 20,000 | 2 |
| 40, 41 | AiM Exp CAN, CAN ECU | 0x9A | 4 | 42 | 0 | 38 |
| 42 | GPS Status | 0x1A | 4 | 43 | 0 | 4 |
| 43 | CPU Load | 0x01 | 4 | 20 | 100 | 2 |
| 93, 94, 95 | Alarm_1_max, Alarm_1_min, Alarm_2_max | 0x0B | 4 | 1 | 0 | 2 |
| 96 | iGPS | 0x9A | 5 | 8 | 40,000 | 56 |

Unit code 26 (bytes 0x1A and 0x9A) has no unit we could tie to it; those channels are all hidden
anyway (section 12).

## 5. Data messages

| Message | Layout | Total bytes |
|---|---|---|
| `(S` one sample | `(` `S` tc:i32 channel:u16 sample `)` | 9 + size |
| `(G` one sample per group member | `(` `G` tc:i32 group:u16, then each member's sample in GRP order, `)` | 9 + sum of member sizes |
| `(M` burst | `(` `M` tc:i32 channel:u16 count:u16, then count samples, `)` | 11 + count x size |
| `(c` expansion device | `(` `c` 0x00 field:u16 0x84 0x06 tc:i32 sample `)`. Channel = field >> 3, and field & 7 must be 4 | 12 + size |

- **`(M` timing.** Sample k of a burst has time tc + k x period, where period is the CHS period
  in µs divided by 1000, in whole ms.
  - A MyChron 6 writes its 50 Hz channels as `(M` bursts: 20 samples per burst for the
    accelerometer, 10 for the gyro and Steering Angle.
- **`(G` groups.** A GRP header's payload is the group index (u16), a member count (u16), then
  count x u16 member channel indices.
  - A member without a CHS adds no bytes, as in libxrk and TrackDataAnalysis.
- **`(c` forms.** The layout above is libxrk's "V1". libxrk documents two more forms, from its
  issue 68:
  - a 16-byte form with two f16 samples;
  - a 10-byte form with no timecode of its own.

  We do not read them: no MyChron file we have contains a `(c` message at all.
- **The closing `)`** is the only check a data message carries. That is why "it frames" is weak
  evidence on its own (section 7).
- **Duplicates.** Loggers occasionally write a block of the file twice.
  - Drop a sample whose time is not later than the last kept sample of the same channel. In an
    `(M` burst, check each sample on its own.
  - Drop a GPS fix whose tc is not later than the last kept fix.
  - AiM's library keeps only later samples, and so does libxrk.

## 6. Channels without a CHS (MyChron 6)

A MyChron 6 logs data for 13 channel ids that its file never defines. Another AiM logger's file
defines the same ids, which gives their names and sizes:

| Ids | Message | Name in the other file | Sample | Rate |
|---|---|---|---|---|
| 10 | `(S` | External Voltage | 2 bytes, f16 | 1 Hz |
| 16 to 19 | `(S` | Temp TC 1, Temp TC 2, Temp TR 1, Temp TR 2 | 2 bytes, f16 (+inf on our logger) | 20 Hz |
| 29 | `(S` | Jackshaft | 2 bytes, i16 | 20 Hz |
| 30 | `(S` | WheelSpeed | 4 bytes, f32 | 20 Hz |
| 34, 35 | `(M`, count 10 | Pitch Angle, Yaw Angle | 2 bytes, f16 | 50 Hz |
| 36 to 39 | `(M`, count 10 | Quat_X, Quat_Y, Quat_Z, Quat_W | 2 bytes, f16 | 50 Hz |

Without a size, these messages cannot be framed. A reader that does not know them skips them a
byte at a time, and that is exactly where the trap of section 8 lives. libxrk and
TrackDataAnalysis skip them byte by byte as well.

**How we learn the sizes** before the main pass:

1. **Collect the ids.** Gather every channel index that has a CHS anywhere in the file. Every
   other id is undefined.
2. **Find candidates.** A candidate is an `(S` or `(M` message for an undefined id that sits where
   a message can begin:
   - at the start of the buffer; or
   - right after a `)` or `>` byte.

   Skip `(M` candidates whose count is 0 or above 1,024.
3. **Vote.** For each candidate, try every sample size from 1 to 64. A size fits when it puts a
   `)` at the computed end, and right after that comes one of:
   - another message start (`(S`, `(G`, `(M`, `(c` or `<h`);
   - the end of the file.
4. **Choose.** For each id with at least 3 candidates, take the smallest size that fits at least
   90% of them. It must be the smallest, because a size plus the next message's length also fits.

Then step over these messages whole, and do not report them as channels. On every MyChron 6 file
we have, this gives exactly the sizes in the table, and no size to any other id.

The boundary rule in step 2 matters. Without it, sample bytes that happen to read `(S` produce
spurious ids: one such id, 10620, had 20 candidates in a_0242.

## 7. Re-syncing safely

Whenever bytes were skipped just before a position, a data message that frames there is accepted
only if both of these hold:

1. **Something real follows it.** Right after it comes another message start (`(S`, `(G`, `(M`,
   `(c`), a complete header, or the end of the file.
2. **Its time is near the last accepted message's.** Its tc, and for a burst the time of its last
   sample, are within 60 s of the last accepted data message's tc.
   - The logger's clock can jump for real. So a message that fails this test is still accepted if
     the next two data messages after it (stepping over complete headers) carry timecodes within
     60 s of its own.

At every position, skipped or not:

3. **A burst is short.** An `(M` burst may cover at most 5,000 ms (count x period). For a channel
   whose period is 0, the limit is 1,024 samples. Real bursts span a few hundred ms.
4. **No header inside.** A data message longer than 64 bytes must not contain a complete header
   message. A real one never does.

Header messages always need the full frame and checksum of section 3, whether or not bytes were
skipped.

## 8. The a_0242 trap, step by step

This is what an unguarded reader does with a_0242. Our reader up to version 1.4.1 did it, and
RaceStudio 3's export shows the same hole.

**The bytes at offset 18,342,366:**

```
18342366: 28 53 | 10 28 4D 00 | 1E 00 | 00 00 00 00 | 29 | 28 53 2B ...
          (  S    tc            ch 30   sample (4)    )    next message
```

**Read correctly**, this is an `(S` message, 13 bytes long:

- tc 0x004D2810 = 5,056,528;
- channel 30, which has no CHS (WheelSpeed on the other logger, learned size 4);
- sample `00 00 00 00`.

**Read without channel 30's size**, the message does not frame. The reader skips `(`, `S` and
`10`. At offset 18,342,369 it finds the bytes `28 4D`, which read as `(M`:

```
18342369: 28 4D | 00 1E 00 00 | 00 00 | 00 29 | ...
          (  M    tc            ch 0    count
```

- **tc** 0x00001E00 = 7,680. The real timecodes here are about 5,056,500.
- **Channel 0** is Master Clk: 4-byte samples, period 100 ms. It is a computed channel nobody
  displays.
- **Count** 0x2900 = 10,496 samples, so the length is 11 + 10,496 x 4 = 41,995 bytes. The
  closing `)` must be at 18,342,369 + 41,994 = 18,384,363.

**Byte 18,384,363 is a `)`.** It ends a real `(S` message for channel 31 (Luminosity, tc
5,063,430), and a GPS header starts right after it:

```
18384352: 29 | 28 53 | 06 43 4D 00 | 1F 00 | 00 00 | 29 | 3C 68 47 50 53 00 38 00 ...
          )    (  S    tc            ch 31   sample  )    <  h  G  P  S \0 len=56
```

So the false burst frames perfectly, and even passes rule 1 of section 7. A reader that checks
only framing accepts 10,496 "Master Clk" samples and silently drops everything inside them.

**What was inside**, bytes 18,342,369 to 18,384,363:

| What | Where |
|---|---|
| Messages | 1,278 `(S`, 401 `(M`, 172 GPS fixes, 3 GSAT records |
| Logger time | tc 5,056,306 to 5,063,430 |
| Session time | 3,012.074 s to 3,019.198 s (session origin tc 2,044,232; section 11) |
| GPS time | 15:34:23.68 to 15:34:30.52 UTC (iTOW 574,481,680 to 574,488,520 ms, week 2441) |
| Lap | 42 (2,972.103 s to 3,044.055 s; the out lap is lap 1) |

**Counts per channel**, read with and without the guards:

| Series | Unguarded reader | Correct |
|---|---|---|
| GPS fixes | 103,103 | 103,275 |
| Accelerometer, each axis | 206,340 | 206,680 |
| Gyro, each axis, and Steering Angle | 206,330 | 206,680 |
| RPM | 82,320 | 82,457 |
| Luminosity | 41,186 | 41,255 |
| Logger Temperature, Internal Batt | 4,118 | 4,125 |

**The swallowed data is real driving:**

- The 172 fixes step iTOW by exactly 40 ms.
- Their step lengths match speed x 40 ms to within 0.94 to 1.04.
- Their positions lie within 0.18 m of the same stretch on other laps.
- The speed dips to 41.36 km/h, a braking zone.

**Any one of these guards catches it:**

- Learning channel 30's size (section 6) means the reader never skips into the message.
- Rule 3: 10,496 samples x 100 ms is 1,049.6 s, far past 5 s.
- Rule 4: the false burst contains 172 complete GPS headers.
- Rule 2: tc 7,680 is 84 minutes away from the last accepted tc.

**RaceStudio has the same hole.** Its CSV export of a_0242 (100 Hz) draws straight lines across
this window in every logged channel:

- GPS Speed runs straight from 50.76 km/h at 3,012.22 s to 53.64 km/h at 3,019.17 s. The real data
  inside the window brakes to 41.36 km/h.
- The accelerometer, gyro and steering run straight from about 3,012.06 s to 3,019.07 s.

The export's time axis is the same as ours, and outside this window it matches the raw data to the
export's rounding. So AiM's own reader appears to share the blind spot, and the export cannot serve
as ground truth for this window.

## 9. GPS

Each GPS payload (token `GPS`, or `GPS1` on some loggers) is 56 bytes: the logger tc, followed by a
standard u-blox NAV-SOL record.

| Offset | Type | Field |
|---|---|---|
| 0 | i32 | Logger tc, ms (the same clock as the channel samples) |
| 4 | u32 | iTOW: GPS time of week, ms |
| 8 | i32 | fTOW, ns |
| 12 | i16 | GPS week |
| 14 | u8 | gpsFix |
| 15 | u8 | flags |
| 16, 20, 24 | i32 | ECEF position X, Y, Z, cm |
| 28 | u32 | pAcc: position accuracy, cm |
| 32, 36, 40 | i32 | ECEF velocity X, Y, Z, cm/s |
| 44 | u32 | sAcc: speed accuracy, cm/s |
| 48 | u16 | pDOP x 0.01 |
| 51 | u8 | numSV: satellites used |

**Converting a fix**

- **Position.** Convert ECEF to WGS84 latitude, longitude and height. We use Bowring's formula;
  libxrk uses Vermeille (2003).
- **Height** is ellipsoidal, not above sea level. In central Germany it reads about 47 m higher
  than an MSL altitude.
- **Speed** is the magnitude of the ECEF velocity vector, in m/s.
- **UTC** = 1980-01-06 00:00:00 + week x 604,800 s + iTOW - 18 s, where 18 is the GPS-UTC leap
  second count since 2017.
  - Sum in integer milliseconds: truncating a floating-point sum put every other fix 1 ms early
    for us.
  - Example: the first fix of a_0242 is week 2441, at 14:44:11.480 UTC on 24 October 2026.
- **Channel times.** For absolute time on any channel, use the shared clock: UTC(tc) = UTC(fix)
  + (tc - tc of the fix), from a nearby fix.
  - The logger clock runs 1.758 ppm fast against GPS: 7 ms over 69 minutes.

**What to expect in the data**

- **Rate.** A MyChron 6 logs GPS at 25 Hz: iTOW advances in steps of 40 ms.
- **Flags.** The flags byte is 0x0C on every one of a_0242's 103,275 fixes: the week and the time
  of week are valid.
  - The u-blox "gpsFixOK" bit (0x01) is never set, although gpsFix is 3 and 11 to 16 satellites
    are used. Do not filter fixes on that bit.
- **No-fix records.** A record written before the receiver has a fix carries an all-zero ECEF
  position (libxrk). Treat its position as unknown, not as 0° N 0° E.
- **Pauses at a new best lap.** The logger pauses GPS for 160 to 280 ms, and some `(S` channels
  for 0.6 to 2 s. These are real gaps in the file, not parsing errors.
- **A timecode jump on some loggers.** libxrk's `docs/gps_timing_bug.md` describes GPS timecodes
  that jump forward once by about 65,533 ms, and how it corrects them. We have not seen it on a
  MyChron.

## 10. Laps

A LAP payload is 20 bytes (version 3) on a MyChron 6:

| Offset | Type | Field |
|---|---|---|
| 1 | u8 | Segment: 0 for a lap; other values are split times inside a lap |
| 2 | u16 | Lap number |
| 4 | u32 | Lap duration, ms |
| 13 | u8 | Lap type: 1 out lap, 2 normal lap, 3 in lap |
| 14 | u8 | 1 when the lap was a new best at the time |
| 16 | u32 | Lap end, as a logger tc |

- **Version 2.** The 32-byte version 2 record keeps the lap end at offset 28; its offset 16 tracks
  only the duration.
- **Which records are laps.** Keep only segment 0, and skip a record whose lap number repeats the
  previous one: it is the same lap written again. AiM's library and libxrk do the same.
- **Start time.** A lap starts at its end tc minus its duration.
- **On a_0242:**
  - 58 records: one out lap, 56 normal laps, one in lap.
  - Byte 14 is set on laps 2, 3, 4, 8, 10, 12, 22, 23, 26, 30, 36, 39, 41, 47, 51 and 53.
  - Lap 1 lasts 74.272 s.
  - Lap 42 runs from 2,972.103 s to 3,044.055 s of session time.

## 11. Session strings and the session origin

- **TRK, the track.** Take the last non-empty value. The first one is whatever track the logger
  had loaded at power-on, often the previous outing's, and a later record replaces it once the
  logger knows where it is. `AUTO_TRACK` means a detected track with no name.
- **RCR, VEH, CMP, VTY.** Take the first non-empty value (racer, vehicle, championship, session
  type). See section 1 for where the values are.
- **TMD and TMT.** The logger's own date and time as text, in its local time zone, month first:
  `10/24/2026`, `16:44:14`.
  - The logger's real-time clock is not GPS time. On a_0242, TMT says 16:44:14, while the first
    fix is at 16:44:11.48 local time (CEST).
  - For syncing to video, use GPS time (section 9).
- **Session origin.** We take the earliest tc of any defined channel's sample or any GPS fix:
  2,044,232 on a_0242, where the first fix has tc 2,044,291. Session time is (tc - origin) / 1000
  seconds.
  - libxrk also considers the first lap's start time.
  - RaceStudio's export of a_0242 uses the same zero as our origin.

## 12. Which channels to show

- **Hidden: source type 4**, computed by the logger. These are the master clock, lap and
  predictive times, best-lap differences, alarm thresholds, CAN containers, GPS status and CPU load.
  - **Exception:** a computed channel in volts is a real measurement. That is how a MyChron 5S
    logs its battery.
- **Hidden: source type 5**, the GPS container. Read the GPS messages instead.
- **Shown: everything else** is a real logged channel, including CAN and expansion probes.

On a_0242 that leaves:

| Channel | Unit | Rate |
|---|---|---|
| AccelerometerX, Y, Z | g | 50 Hz |
| GyroX, Y, Z | deg/s | 50 Hz |
| Steering Angle | deg | 50 Hz |
| RPM | rpm | 20 Hz |
| Luminosity | % | 10 Hz |
| Logger Temperature | °C | 1 Hz |
| Internal Batt | V | 1 Hz |

**Timing.** Each channel has its own rate and its own first timecode. The accelerometer and gyro
are both 50 Hz, but on some sessions their samples are up to about 14 ms apart rather than at the
same instant. Interpolate per channel, or pair them by nearest time.

**IMU frame.** A MyChron 6 mounted the usual way has X pointing backward, Y right and Z up. In
the names Telemetry Overlay already binds for AiM data:

| Telemetry Overlay channel | From the raw channel | Positive means |
|---|---|---|
| InlineAcc | -AccelerometerX | Accelerating |
| LateralAcc | +AccelerometerY | Right-hand corner |
| VerticalAcc | +AccelerometerZ | Up (about +1 g at rest) |
| YawRate | -GyroZ | Yawing right |
| RollRate | -GyroX | Rolling right |
| PitchRate | +GyroY | Nose up |

We measured the accelerometer, yaw and steering signs against the GPS heading; roll and pitch follow
from the frame. A logger mounted differently, or another AiM model, may differ.

## 13. Checking a reader

On a_0242, a correct reader gives:

- **103,275 GPS fixes.** Count the complete, checksum-valid `<hGPS` records with a plain scan,
  independent of your parser. Every one of them must come out as a fix, apart from duplicates by
  tc.
- **206,680 samples** on each accelerometer axis.
- **Zero skipped bytes**, once the undefined channels' sizes are learned.
- **An iTOW step of 40 ms between fixes**, except for the pauses of 160 to 280 ms at new best laps.
  A step of seconds inside a lap, with no new best lap, is a parser bug.

Other references to test against:

- **AiM's own reading library**, where you have it, is the best reference. On a MyChron 6 session,
  our reader matched it exactly: every channel, fix and lap, with identical sample times and values
  identical to float32 print precision.
  - It also matched on the libxrk test corpus, which includes MyChron 5S files and other
    loggers.
- **RaceStudio's CSV export** is a good reference for values outside any straight-line stretch.
  It rounds accelerations to 2 decimals, and gyro, steering, temperature and battery to 1.

## 14. Corrections to the notes we sent earlier

Our first email about XRK support had three wrong details. This page has them right:

- 3-letter header tokens are padded with a NUL byte, not a space.
- A `(c` message is 12 + size bytes: tc at offset 7, the sample at offset 11, and field & 7 = 4.
- A LAP record has a segment byte at offset 1, only segment 0 is a lap, and the 32-byte version has
  the lap end at offset 28.

Those notes also said to skip one byte and try again when nothing frames, without the guards of
sections 6 and 7. That advice reproduces the a_0242 trap of section 8.

## References

- **libxrk**, https://github.com/m3rlin45/libxrk (MIT):
  - `spec/xrk_format.py`: a byte-level, executable spec.
  - `spec/docs/companion.md`: time origin, decoder table, burst timing, GPS processing, laps,
    leftover fragments.
  - `spec/docs/unknown_regions.md`: bytes not yet understood, and the `(c` forms.
  - `docs/gps_timing_bug.md`: the GPS timecode jump.
  - `tests/test_data`: sample files with reference values from AiM's library.
- **TrackDataAnalysis** by Scott Smith (MIT): the original reverse-engineered parser that libxrk
  builds on.
- **Our reader**: [`src/MyChron2Insta360.Core/XrkBinary.cs`](../src/MyChron2Insta360.Core/XrkBinary.cs),
  about 640 lines with comments.
- **Its tests**:
  [`tests/MyChron2Insta360.Tests/XrkFramingTests.cs`](../tests/MyChron2Insta360.Tests/XrkFramingTests.cs).
  They build small synthetic XRK files, including a reproduction of the a_0242 trap, and check
  each rule of sections 3 to 10.
- **Telemetry Overlay's CSV input**, as we produce it:
  [`docs/TelemetryOverlay-CSV-Spec.md`](TelemetryOverlay-CSV-Spec.md).
