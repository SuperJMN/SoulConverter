# SoulConverter

Convert music and sound effects between the NES, Game Boy, Master System,
Game Gear, Mega Drive and Super NES. SoulConverter is a .NET 10 library and
command-line tool. It reads and writes VGM register logs, gzip-compressed
VGZ logs and standalone Super NES SPC snapshots.

| System | Sound hardware | `--to` | C# `SoundChip` member |
|---|---|---|---|
| NES / Famicom | 2A03 | `nes` | `Nes2A03` |
| Game Boy | DMG | `gb` | `GameBoyDmg` |
| Master System / Game Gear | SN76489 | `sms` or `gg` | `Sn76489` |
| Mega Drive / Genesis | YM2612 with optional SN76489 input | `md`, `genesis` or `ym2612` | `MegaDriveYm2612` |
| Super NES | SPC700 and S-DSP | `snes` or `spc` | `SnesDsp` |

All four VGM formats convert to each other. Each also supports conversion
to [Super NES SPC](#super-nes-output) and back from [SPC](#super-nes-input).

[Command line](#command-line) · [C# API](#library) ·
[Channel mapping](#how-conversion-works) ·
[Sample strategies](#recreating-samples-on-game-boy-and-psg) ·
[Listening comparisons](#earlier-listening-comparisons)

## Quick start

Install the tool and try a synthetic NES drum track. These commands create
a Game Boy log, two WAVs for listening, a comparison image and a JSON report.

```bash
dotnet tool install -g SoulConverter.Tool
soulconverter demo --song drum-kit -o drums.vgm
soulconverter convert drums.vgm --to gb --dpcm balanced -o out/drums.gb.vgz --report out --wav --spectrogram
```

Play `out/drums.nes.wav` and `out/drums.gb.wav` to compare the two chips.
Open `out/drums.compare.png` to see their spectra and `out/drums.json` to
inspect the conversion. In this example, `dpcm.hits` and `dpcm.placed`
both read 16. The converter plays the kicks, snares and hats on CH4.
To compare all four ways to handle samples, run

```bash
soulconverter convert drums.vgm --to gb --variants -o out/drums.gb.vgm
```

From a source checkout, use `dotnet run --project src/SoulConverter.Cli --`
in place of `soulconverter`.

## Command line

```bash
# NES defaults to Game Boy. Game Boy defaults to NES.
soulconverter convert song.nes.vgz -o song.gb.vgm
soulconverter convert song.gb.vgm -o roundtrip.nes.vgz

# Choose a target explicitly for PSG and Mega Drive sources.
soulconverter convert song.nes.vgz --to sms -o song.sms.vgm
soulconverter convert song.sms.vgm --to gb -o from-psg.gb.vgm
soulconverter convert song.sms.vgm --to md --md-drums kit -o song.md.vgz
soulconverter convert song.md.vgz --to nes -o from-md.nes.vgm

# Process files directly inside a directory.
soulconverter convert songs/ --to sms -o converted/
```

Without `-o`, `convert` writes next to the input and appends the target
suffix to the input stem. For example, `song.nes.vgz --to sms` produces
`song.nes.sms.vgm`. Both `gg` and `sms` use the suffix `.sms.vgm`. For a
single input, supply a file name or an existing directory. For a batch,
`-o` names the output directory. Directory scans include `.vgm`, `.vgz` and `.spc` files in the top level only.

Use `.spc` for Super NES output. For the other targets, choose `.vgz` for
gzip compression or `.vgm` for plain bytes. The `demo` command always writes plain VGM. Its default file is
`demo.vgm` and `--song` accepts `four-channel` (default), `drum-kit` and
`sampled-bass`.

| Conversion option | Effect |
|---|---|
| `-o PATH`, `--out PATH` | Set the output file or directory. |
| `--to TARGET` | Choose a target from the table above. The default, `auto`, only handles NES and Game Boy input. |
| `--duration N` | Override SPC input duration in seconds (greater than 0 and at most 600). Bypasses automatic loops and fades. |
| `--tick-hz N` | Set the conversion grid to 1–1,000 Hz. By default a VGM header rate of 25–240 Hz is used, otherwise 60 Hz. Try 240 Hz for fast arpeggios. Finer grids can increase file size. |
| `--volume-mode envelope` | Fit the Game Boy's 64 Hz hardware envelopes to each note's volume curve. This is the default. |
| `--volume-mode retrigger` | Follow changes in Game Boy volume by retriggering the channel. This can interrupt the waveform during fades. |
| `--no-transpose` | Clamp low notes on Game Boy and PSG targets instead of raising them by octaves. |
| `--dpcm off\|safe\|balanced\|full` | Choose how to recreate NES DPCM or Mega Drive DAC samples on Game Boy or PSG. Defaults to `off`. |
| `--variants` | For those same source and target pairs, write all four strategies and print a comparison. Other pairs produce one conversion. |
| `--dpcm-role ADDR=ROLE` | Override the classifier for a sample address. Accepts decimal or hexadecimal, e.g. `--dpcm-role 0xEA80=kick`. Repeat for other addresses. |
| `--dpcm-dump DIR` | Save one WAV per distinct decoded NES or Mega Drive sample and playback rate. |
| `--md-drums faithful\|kit` | Keep 8-bit noise and sample percussion on PSG and DAC (default) or arrange it for the [Mega Drive kit](#mega-drive-output). |
| `--report DIR` | Save a JSON report for each result. |
| `--wav` | Save source and target reference renders beside the output. |
| `--spectrogram` | Save a PNG with the two spectrograms stacked vertically. |
| `--quiet` | Print only errors. Skip rendering unless a report, WAV or spectrogram was requested. |

With `--variants -o song.gb.vgm`, the first file is `song.off.gb.vgm`.
With `--variants -o song.vgz`, it is `song.off.vgz`. Use separate directories
when comparing targets with the same base name. Companion files such as
`song.json` omit the target suffix and can overwrite an earlier run.

The exit code is `0` on success, including conversions with warnings, `2`
for a partially successful batch and `1` for invalid arguments, missing
input or failure of every conversion.

## Library

```bash
dotnet add package SoulConverter
```

```csharp
using System;
using System.IO;
using SoulConverter;

byte[] input = File.ReadAllBytes("drums.vgm");
var options = new ConversionOptions { Dpcm = DpcmStrategy.Balanced };
ConversionResult result = VgmConverter.Convert(input, SoundChip.Sn76489, options);

foreach (var warning in result.Warnings)
    Console.WriteLine($"{warning.Code}: {warning.Message}");

if (result.IsSilent)
    Console.WriteLine("No playable voices. Try another source or sample strategy.");
else
    File.WriteAllBytes("drums.sms.vgm", result.Vgm);
```

The library works in memory and has no external package dependencies.
The caller owns file access and logging.

| API | Purpose |
|---|---|
| `VgmConverter.Convert(bytes, target, options)` | Accepts `ReadOnlyMemory<byte>` or a `Stream` read to the end. Omit `options` to use the defaults. |
| `VgmConverter.DetectChip(bytes)` | Identify the source from its header. |
| `VgmConverter.AnalyzeDpcm(bytes, options)` | Decode NES DPCM or Mega Drive DAC samples. Each result includes the waveform, rate, address, role and confidence. |
| `ConversionResult.OutputBytes` or `.Vgm` | Standalone SPC bytes for Super NES and uncompressed VGM bytes for other targets. Compress VGM bytes yourself if writing a VGZ. |
| `Source`, `Target`, `Dpcm` | Identify the two chips and the sample strategy. |
| `Warnings`, `IsSilent` | Inspect stable identifiers from `WarningCodes` and check whether any channel plays. |
| `Report`, `Summary` | Get a JSON object and its human-readable summary. |
| `SourceAudio`, `TargetAudio` | Mono 44,100 Hz samples for cross-chip conversions with `Analyze = true`. |
| `ConversionOptions` | Set `TickHz`, `VolumeMode`, `TransposeOutOfRange`, `Dpcm`, `DpcmRoles`, `MegaDriveDrums`, `Analyze` and `SourceName`. Use `DurationSeconds` for SPC input duration and `SpcUseDac` for SPC percussion on Mega Drive. |
| `DemoSongs` | Create synthetic NES logs with `FourChannel()`, `DrumKit()` or `SampledBass()`. |
| `WavFile.Encode`, `SpectrogramImage.EncodePng` | Encode renders as WAV files or a comparison image. |

When the input already drives the target chip, the library returns the
original decompressed file and sets `output.unchanged`. It skips comparison
renders, so even with analysis enabled there are no WAV or PNG companions.

Malformed input raises `VgmFormatException`. The size limit is 64 MiB
before and after decompression. VGM duration is limited to one hour.
The reader derives duration and loop timing from the command stream.
Unsupported chips, chip combinations, expansion registers and commands
raise `UnsupportedChipException`. An explicit `TickHz` outside 1–1,000
raises `ArgumentOutOfRangeException`.

## Super NES output

```bash
soulconverter convert drums.vgm --to snes -o drums.spc
soulconverter convert effect.gb.vgz --to spc --report out --wav --spectrogram
```

```csharp
var snapshot = VgmConverter.Convert(File.ReadAllBytes("drums.vgm"), SoundChip.SnesDsp);
File.WriteAllBytes("drums.spc", snapshot.OutputBytes);
```

The SPC v0.30 file contains an SPC700 player, initial CPU and DSP state,
a BRR sample bank and ID666 metadata. Timer 0 schedules register changes
at 0.5 ms resolution. The xid6 tags preserve fractional durations and loop
points. The player skips the intro on repeat and releases all voices at
the end of a one-shot. In a batch, give each input a distinct stem to
avoid collisions such as `song.vgz` and `song.vgm` both producing `song.spc`.

The bank includes pulse waves and the 32-step NES triangle. The writer also
encodes Game Boy wave RAM and reserves a voice for NES DPCM or Mega Drive
DAC samples when present. Noise uses the S-DSP noise generator. FM tones
use pulses selected by brightness. Notes above the DSP pitch range are
clamped. Up to eight voices can play together, including noise and samples.

The player, sequence, sample directory and BRR data share 64 KiB. If space
runs out, the writer can downsample or omit samples or shorten the sequence
and end it in silence. The `spc-capacity` warning identifies these cases.
Check `output.brr_bytes`, `output.brr_samples`, `output.sequence_bytes`,
`output.loop_start_seconds` and `output.duration_seconds` in the report.
The maximum duration is 600 seconds or 120,000 ticks, whichever comes first.

## Super NES input

Specify a target with `--to` for every SPC conversion. If you extracted the
track with [SoulRipper](https://github.com/SuperJMN/SoulRipper), choose
the `.spc` snapshot under `spc/`. The stereo YMZ280B VGZ in `music/` is
a rendered mix that SoulConverter cannot import.

```bash
soulconverter convert song.spc --to nes -o song.nes.vgz
soulconverter convert song.spc --to gb -o song.gb.vgz
soulconverter convert song.spc --to sms -o song.sms.vgz
soulconverter convert song.spc --to gg -o song.gg.vgz
soulconverter convert song.spc --to md -o song.md.vgz
```

`VgmConverter.DetectChip` identifies `SoundChip.SnesDsp` from the header.
An SPC snapshot contains the SPC700 program, RAM and DSP registers.
SoulConverter runs the program in memory, tracks all eight voices and
estimates pitch from BRR sample periodicity and playback speed. It needs
no separate ROM, instrument files or installed emulator. A driver that
expects more data from the console may stop playing.

- **NES, Game Boy and PSG** keep up to three tones plus noise. The first
  voice favors the estimated lead and the third favors bass. Sustained
  parts take priority over echoes. NES can also encode BRR percussion
  as DPCM with a 6 KiB allocation budget, using the most frequent tuning
  of each sample on the single DMC channel.
- **Game Boy and PSG** apply up to 8 dB of gain across the
  whole track when tones overlap. The peak calculation includes noise.
  PSG gain uses 2 dB steps and leaves headroom when three tones and noise
  peak together. Game Boy gain precedes envelope fitting. The report
  includes `output.spc_gain_db` when the gain is positive.
- **Mega Drive** mixes overlapping BRR hits at 16 kHz on the YM2612 DAC.
  Five FM voices remain for melody, bass and accompaniment, or six when
  the DAC is idle for the whole track. The PCM bank travels in the VGM
  and `dac.hits` counts the hits. Set `SpcUseDac = false` in the API to
  synthesize percussion with FM for players without DAC support.

The reader takes the intro and one loop from xid6 tags. It also reads
text and binary ID666 play times and fades. The fallback is 180 seconds.
SPC input is limited to 600 seconds and 120,000 ticks. Without a declared
loop, xid6 ending or fade, the reader looks for three identical passes
at the end, each at least half a second long and containing note attacks.
Repeated bars can resemble a loop. To play a fixed length without automatic
loops or fades, pass `--duration 12.5` or use
`new ConversionOptions { DurationSeconds = 12.5 }`.

For conversions in either direction, `Analyze = true`, `--report`, `--wav`
and `--spectrogram` use the actual SPC file as the reference. The renderer
mixes eight BRR voices at 32 kHz with noise, pitch modulation and filtered
echo, then resamples the mix to 44,100 Hz mono. Pitch estimates, linear
interpolation, envelopes and echo approximate the original hardware.
Per-channel metrics compare three tonal roles and noise.

## How conversion works

The reader replays the source chip's envelopes, sweeps, length and linear
counters, frame sequencer, FM operators and sample triggers as applicable.
It produces a timeline of pitch, volume, timbre, noise, samples and panning.
A writer arranges those voices for the available channels and emits timed
register writes. Five readers and five writers cover twenty cross-chip
conversions, including eight involving SPC.

| Part | NES 2A03 | Game Boy DMG | SN76489 | Mega Drive |
|---|---|---|---|---|
| Lead | Pulse 1 (`$4000–$4003`) | CH1 square (`$FF10–$FF14`) | Tone 0 | FM 1 |
| Harmony | Pulse 2 (`$4004–$4007`) | CH2 square (`$FF16–$FF19`) | Tone 1 | FM 2 |
| Bass or third tone | Triangle (`$4008–$400B`) | CH3 wave (`$FF1A–$FF1E` and wave RAM) | Tone 2 | FM 3 |
| Noise | `$400C–$400F` | CH4 (`$FF20–$FF23`) | Noise | Onboard PSG or drum kit |
| Samples | DMC (`$4010–$4013`) | Optional resynthesis | Optional resynthesis | YM2612 channel 6 in DAC mode |

These are typical assignments. The source and available polyphony affect
which parts survive and where they play.

### Game Boy output

Pulse duty cycles map directly at 12.5%, 25%, 50% and 75%. CH3 uses a
32-step triangle for NES input and a square wave for PSG input. The writer
maps noise to the nearest shift and divisor and normally leaves sweep
disabled (`NR10 = 0`). A percussion sound may use sweep temporarily.

By default, the writer fits CH1, CH2 and CH4 hardware envelopes
(`NR12`, `NR22`, `NR42`) to the source volume curve, including software
fades. A new attack or a large deviation can restart the envelope.
This avoids repeated phase resets on gradual fades. Use `retrigger` when
following the exact volume at each tick matters more.

A detail that matters for bass is how CH3 rests. Reloading the NES
triangle's linear counter with `$400B` leaves its waveform running.
Retriggering `NR34` on each note would rewind the Game Boy waveform,
causing a click. The writer starts CH3 once, changes its period for new
notes and sets `NR32` to zero during rests. It keeps the DAC running.
Restoring wave RAM after a borrowed channel still requires a restart.

### NES output

The writer preserves the sample timing of Game Boy changes and translates
envelopes into constant-volume updates. The wave channel becomes the
triangle. With PSG input, one or two active tones can use the pulses.
When all three are needed, a low, loud, stable voice is a good candidate
for the fixed-volume triangle. The writer balances the other channels
against it and accounts for DMC playback on Mega Drive conversions.

Pulse sweep uses negate mode (`$4001` and `$4005` set to `$08`) to
avoid muting low notes when the sweep target overflows. A triangle
returning from silence reloads `$400B` to restart its counters.

The NES writer encodes Mega Drive DAC samples as native 1-bit DPCM.
It filters out artifacts, resamples, favors a high DMC rate for sharp
attacks and encodes around `$4011 = 64`. Identical payloads share storage.
Blocks start on 64-byte boundaries in the 16 KiB window at `$C000–$FFFF`.
Samples that cannot fit are skipped with a warning. Playback uses
`$4010–$4013` and bit 4 of `$4015`.

### SN76489 output

The tone period is approximately `3579545 / (32 × frequency)`. For a
linear volume `v` from 1 to 15, attenuation is
`round(20 × log10(15 / v) / 2)` in 2 dB steps. Zero mutes the channel.
The writer maps noise to the nearest of three fixed clock rates. NES
short-mode noise and Game Boy 7-bit noise become periodic noise.

The writer emits only channels that sound at some point. This keeps a
short effect from taking over other channels just because the source
initialized them. Sample resynthesis can borrow a tone for a downward
square-wave kick and restore its period and attenuation afterwards.

### Mega Drive output

The output declares both the YM2612 (7,670,454 Hz) and SN76489
(3,579,545 Hz). For 8-bit sources, the writer chooses FM patches for
different pulse widths, triangle and wave timbres. Carrier total level
controls volume in 0.75 dB steps. FM voices can preserve left/right
routing from Game Boy or Game Gear.

In `faithful` mode, noise uses the PSG, sometimes clocked by muted tone 2
when the fixed rates are a poor match. Decoded NES DPCM samples play
from a PCM bank through channel 6 of the YM2612.

Use `--md-drums kit` or `MegaDriveDrums = MegaDriveDrums.Kit` for
procedurally generated drums. The classifier splits noise into hits at
silences, retriggers and abrupt volume or rate changes. Clock rate,
duration, decay and noise mode help distinguish kicks, snares, hats and
cymbals. NES sample roles also guide the kit.

- Kicks and snares have three velocity levels and play as 8-bit PCM at
  11,025 Hz through the DAC.
- Metallic hats and tuned toms use spare FM channels, leaving the three
  melodic voices available.
- Sustained noise stays on the PSG. Sampled bass keeps its PCM waveform.
  A competing noise hit can stay on the PSG to avoid cutting off the bass.
  The `md_drums` report section lists the roles.

### Reading Mega Drive logs

The reader tracks six FM channels, channel 3 special mode, all eight
algorithms, operator envelopes, carrier pitch and modulator brightness.
It combines them with the companion PSG. Channel 6 DAC input can come
from a PCM bank and seeks, stream commands (`0x90–0x95`) or direct
`0x52 0x2A` writes. The reader splits bursts at abrupt rate changes and
groups repeated samples. It skips compressed PCM blocks of types
`0x40–0x7F`.

When only three tones fit, the reducer first looks for detuned chorus
doubles and delayed echoes. It favors fresh attacks over release tails
and tries to keep lead, harmony and bass distinct.

## Recreating samples on Game Boy and PSG

The NES has two pulses, triangle, noise and a fifth voice for samples.
On Game Boy and PSG, dropping the fifth voice can remove the whole drum
part. SoulConverter can recreate the attack and rhythm using the target's
generators. A kick might become a falling square wave, a snare a short
burst of midrange noise and a hi-hat two frames of bright noise.

```bash
soulconverter convert drums.vgm --to sms --variants --dpcm-dump samples
```

| Strategy | Trade-off |
|---|---|
| `off` | Drop samples and report the loss. This is the default. A sample-only effect can become silent. |
| `safe` | Put percussion on noise only. Leave tonal channels alone. |
| `balanced` | Also borrow a tonal channel for drums or sampled bass when the interruption is small enough. |
| `full` | Allow more borrowing and reinforce a hit on a second channel when it is free. |

### Classifying samples

For each distinct sample and rate, the classifier measures effective
duration, attack position, decay, energy in three bands, spectral centroid
and flatness, pitch confidence and pitch drift. Named rules add or
subtract points for each role. The report explains the decision.

An earlier analysis illustrates the evidence behind three classifications.

| Address | Size and uses | Role | Confidence | Evidence |
|---|---|---|---:|---|
| `0xE980` | 257 bytes × 33 | `snare` | 0.769 | Midrange energy, sharp attack and fast decay |
| `0xEA80` | 897 bytes × 26 | `kick` | 0.625 | Low pitch, short body and downward sweep |
| `0xE000` | 129 bytes × 1 | `artifact` | 1.000 | Late peak and little energy in the playable range |

Listen to `--dpcm-dump` output to check a decision. To change it, pass
`--dpcm-role 0xEA80=kick` or set `ConversionOptions.DpcmRoles`. Valid
roles are `kick`, `snare`, `hat`, `tom`, `tonal`, `noise_sfx` and `artifact`.
An override applies to the sample address. Use `artifact` to suppress a
spurious trigger in a path that uses the classifier.

### When the sample channel plays bass

A single low, percussive recording can sound like a kick in isolation.
The arrangement gives another clue. Drivers such as those in *Journey
to Silius* and *Gremlins 2* play a bass sample at several rates. The
classifier checks usage across the whole log alongside the waveform.

| Rates used for one sample | Interpretation |
|---|---|
| One | Classify the recording on its own merits. |
| Two, at least two semitones apart | A pitched drum may play its usual part at the common rate and a tuned tom at the other. |
| Three or more | A sample with reliable pitch may be a melodic instrument. |

For a very low note, the classifier can infer pitch from a clearer
version of the same sample and the ratio of playback rates. A tom needs
a steady pitch and a ringing tail. A kick's downward sweep would hide
the tuning. The Game Boy wave channel can use a waveform derived from
the recording for a tom or a sampled bass note.

For example, in the *Super Mario Bros. 3* overworld track, the driver
plays the kick sample a fourth lower for three hits. Both tunings scored
6.5 for kick and 4.5 for tom when judged in isolation. The lower variant
still had 16% of its peak level after a quarter of a second. Treating it
as a tom keeps the roll pitched and lets it ring.

Two properties of delta modulation complicate classification. A snare
can look periodic after filtering, so the classifier also checks how
quickly it dies away. Encoded silence can alternate up and down by a
single DAC step and resemble a hi-hat. The classifier measures the
smoothed trend and rejects signals near the quantization floor.

### Choosing a channel to borrow

The allocator weighs the benefit of a hit against the interruption per
frame. This keeps long bass notes eligible. A sustained note or a fresh
attack costs more to interrupt than a fading noise burst that the new
hit will mask. Among similarly priced channels, timbre breaks the tie.

Even a free pulse can clash with the bass. A square-wave kick ending at
183 Hz against a 196 Hz triangle can sound like a wrong bass note. The
allocator considers other voices within an octave, looks four frames
either side of the hit and charges for the worst clash. It excludes the
voice being replaced. A noise hit avoids the pitch conflict. An optional
second layer must have no interruption or clash cost.

The NES DMC plays one sample at a time. A new trigger cuts off the
previous voice, and a non-looping sample limits the note's length.
After borrowing a channel the writer restores its state, including
Game Boy sweep and wave RAM where applicable.

## Limits and warnings

- **Pitch range.** Game Boy wave bottoms out at 32 Hz, its squares at
  64 Hz and PSG tones at about 109 Hz. The default octave shifts keep
  low parts audible. `--no-transpose` clamps them instead.
- **Timbre and dynamics.** PSG tones are 50% squares. Game Boy CH3 has
  four levels (0%, 25%, 50%, 100%) and no envelope. The NES triangle
  has fixed amplitude and replaces the Game Boy's programmable wave.
- **Noise.** The 16 NES noise rates rarely coincide with the Game Boy
  grid or the three fixed PSG rates. Errors can exceed 100 cents.
- **Stereo.** Mono output loses left/right separation. A source channel
  routed to neither side is silent. Mega Drive FM can retain panning.
- **Timing.** A coarse grid can miss changes within a frame. Higher tick
  rates help where the source contains finer timing information.
- **Expansion audio.** Only the base NES APU is supported. Expansion
  registers for VRC6, VRC7, FDS, MMC5, Namco 163 and Sunsoft 5B can
  trigger `UnsupportedChipException`.

Check `ConversionResult.Warnings` for the specific losses detected and
`IsSilent` before using an effect in a game. Several channels can raise
warnings with the same code.

## Reading the measurements

Set `ConversionOptions.Analyze = true` to render the source and converted
log. The CLI enables this for its regular summary, reports, WAVs and
spectrograms. The metrics include pitch error in cents, channel activity,
envelope and spectral correlation, and the ratio of RMS levels. The NES
reference includes DPCM. The Game Boy renderer reads the emitted VGM.

Metrics can trigger warnings. They never fail a conversion. Listen to the
part you care about, especially when it only plays for a few beats.

### Earlier listening comparisons

These figures record earlier NES-to-Game Boy experiments. They depend on
the material and converter revision. They are useful for interpreting
the metrics and are separate from the synthetic tests below.

The RetroSharp runner's 28.6-second backing track used four samples
and 60 triggers. One trigger was a DAC leveling artifact. All three
active strategies skipped it and left every frame of melody intact.

| Strategy | Bytes | Hits | Attacks | Envelope | Spectral |
|---|---:|---:|---:|---:|---:|
| off | 13,109 | 0/60 | 0.763 | 0.555 | 0.982 |
| safe | 13,637 | 59/60 | 0.830 | 0.693 | 0.986 |
| balanced | 13,895 | 59/60 | 0.822 | 0.709 | 0.986 |
| full | 14,054 | 59/60 | 0.830 | 0.721 | 0.986 |

With `off`, spectral correlation was high even though missing drums
reduced envelope correlation to 0.555. A reference render that also
omitted DPCM had misleadingly scored 0.974 on the envelope. The channel
breakdown for the run with the complete reference was

```text
channel     active   notes  retrig  transp    cents  on/off
pulse1         891      79     667       0      0.8    1.00
pulse2         922      81     687       0      2.1    1.00
triangle       963      51      51       0      0.9    1.00
noise           81      76      76       0    111.9    1.00
```

Recognizing three tuned hits in bar 15 brought the measured 110–170 Hz
band from 703 to 1,855 in `balanced`, against 1,889 in the source.
Those three hits barely changed the overall score. Accounting for pitch
clashes reduced kick placements on a pulse from 15 of 23 to five, and
overlaps with the triangle bass from nine to zero. The 250–600 Hz energy
ratio fell from 1.42 to 1.34 in `balanced` and from 1.57 to 1.39 in `full`.

A second track used four bass recordings at five playback speeds. The
DMC played for 80% of the track. The noise-only strategy had little room
to help. Recognizing the melodic role raised correlation in the 40–100 Hz
band from 0.28 to 0.65.

| Strategy | Bytes | Hits | Attacks | Envelope | Spectral |
|---|---:|---:|---:|---:|---:|
| off | 52,699 | 0/275 | 0.891 | 0.605 | 0.960 |
| safe | 52,648 | 2/275 | 0.887 | 0.604 | 0.960 |
| balanced | 65,131 | 231/275 | 0.875 | 0.689 | 0.968 |
| full | 65,914 | 274/275 | 0.868 | 0.719 | 0.968 |

The band ratios below compare the conversion to the NES reference with
DPCM playing. A value of 1 means equal level. Recreating the bass restored
the bottom octave and added harmonics higher up.

| Band | off | safe | balanced | full |
|---|---:|---:|---:|---:|
| 40–100 Hz (sampled bass) | 0.510 | 0.510 | 1.027 | 1.103 |
| 100–170 Hz (triangle) | 0.910 | 0.910 | 1.221 | 1.216 |
| 170–400 Hz | 1.175 | 1.175 | 1.350 | 1.377 |
| 400 Hz–1 kHz | 1.445 | 1.444 | 1.634 | 1.653 |

A separate comparison isolated the Game Boy wave channel against the NES
triangle. Keeping CH3 running reduced 51 triggers and 27 DAC shutdowns
to one of each over roughly half a minute. The fundamental was already
close (1.00 and 1.02). The extra attacks showed up most clearly at 1–2 kHz.

| Band | Before | With continuous phase |
|---|---:|---:|
| 250–500 Hz | 1.13 | 0.99 |
| 500 Hz–1 kHz | 1.21 | 1.03 |
| 1–2 kHz | 1.52 | 1.14 |
| 2–5 kHz | 1.37 | 1.12 |

## RetroSharp and VGM importers

[RetroSharp](https://github.com/SuperJMN/RetroSharp) uses SoulConverter
at build time. When integrating another importer, check `output.commands`
in the report for the commands used by a particular log.

| Target | Clock offsets | Writes and sample data |
|---|---|---|
| NES | `0x84` | `0xB4`, plus `0x67` type `0xC2` blocks for DPCM |
| Game Boy | `0x80` | `0xB3` for registers `0x00–0x16` and wave RAM `0x20–0x2F` |
| SN76489 | `0x0C` | `0x50` |
| Mega Drive | `0x2C` and `0x0C` | `0x52`, `0x53`, `0x50` and, for DAC playback, `0x67` type `0x00`, `0xE0` and `0x80–0x8F` |

The writers use `0x61` and `0x62` waits, end the command stream with
`0x66` and place any GD3 tag after it. Loop offset and length occupy
`0x1C` and `0x20`. Same-chip passthrough preserves the input's commands.

## Build and test

```bash
dotnet build SoulConverter.sln
dotnet test SoulConverter.sln
```

Tests exercise the public API and CLI with synthetic logs. Despite its
historical name, `SixDirectionsTests` covers all twelve cross-chip VGM
directions. An independent decoder checks a hand-written score for
pitch (within 20 cents modulo octaves), timing (one frame at either end)
and volume (one target step). Additional tests cover sample playback,
loops, silence, channel allocation and synthetic SPC snapshots. A separate
test interpreter executes the embedded SPC700 player and decodes BRR data
to verify timing, pitch, volume, stereo, looping and sample preservation.

[DotnetDeployer.Fleet](https://github.com/SuperJMN/DotnetDeployer.Fleet)
publishes the `SoulConverter` library and `SoulConverter.Tool` global tool
using `deployer.yaml`. GitVersion reads `GitVersion.yml`.

## Future work

- Explore expansion audio, starting with VRC6.
- Allow a custom Game Boy wave RAM shape per track.
- Try stepping `NR32` through 100%, 50%, 25% and zero during rests to
  reduce residual clicks. Listen for extra tails on short notes.
- Avoid rewriting `$4003` and `$4007` on NES pulse pitch changes when
  only the low byte changes, to preserve phase during vibrato and sweeps.
- Check whether writing intermediate wave volume steps can better
  preserve the decay of tuned toms.

## License

[MIT](LICENSE). Tests and demos use synthetic material. Commercial ROM
data and conversions of commercial tracks are excluded from the repository.
