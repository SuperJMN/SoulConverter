using SoulConverter.Model;

namespace SoulConverter.Md;

internal static partial class MdWriter
{
    // Algorithm 2 keeps the fundamental on S4. S1 provides the body,
    // S2 and S3 give the attack a separate set of decaying harmonics.
    private readonly record struct Modulator(int Multiple, int Level, int Decay, int Sustain);
    private readonly record struct InstrumentPatch(int Feedback, Modulator Body, Modulator Attack,
        Modulator Colour, int CarrierDecay, int CarrierSustain);

    // Reserve room for simultaneous strikes and chords. One gain per song
    // keeps the lead steady through drum rolls and across loop boundaries.
    private static double SpcMixGain(List<MusicalFrame> frames)
    {
        const double headroom = 2.1;
        var peak = headroom;
        foreach (var frame in frames)
        {
            double left = 0, right = 0;
            foreach (var voice in frame.AllTones!)
            {
                if (!voice.Playing) continue;
                var level = voice.LinearLevel;
                if (voice.Timbre is Timbre.Snare or Timbre.Cymbal) level *= 1.7;
                if (voice.PanLeft) left += level;
                if (voice.PanRight) right += level;
            }
            peak = Math.Max(peak, Math.Max(left, right));
        }
        return headroom / peak;
    }

    private static bool IsSpcPatch(Timbre role) =>
        role is Timbre.Brass or Timbre.Bass or Timbre.Strings || FmArrangement.IsDrum(role);

    private static void InitSpcChannel(List<MdEvent> events, ref int sequence, int sample, int port, int channel, Timbre role)
    {
        // Algorithm 4 gives us two independent carriers. S1 -> S2
        // supplies a short noisy attack, S3 -> S4 the lower drum body.
        // Keep feedback out of the pitched tail of the hit.
        if (role is Timbre.Snare or Timbre.Cymbal)
        {
            var snare = role == Timbre.Snare;
            var attack = new Modulator(snare ? 2 : 5, 8, 16, 1);
            var body = snare ? new Modulator(1, 29, 19, 3) : new Modulator(4, 16, 15, 4);
            WriteModulator(events, ref sequence, sample, port, channel, attack);
            WriteOperator(events, ref sequence, sample, port, channel + 8,
                snare ? 3 : 4, 127, 31, snare ? 20 : 16, 0, 15, 15);
            WriteModulator(events, ref sequence, sample, port, channel + 4, body);
            WriteOperator(events, ref sequence, sample, port, channel + 12,
                snare ? 1 : 3, 127, 31, snare ? 17 : 16, 0, 15, 15);
            events.Add(MdEvent.Ym(sample, sequence++, port, 0xB0 + channel, (7 << 3) | 4));
            return;
        }

        InstrumentPatch patch = role switch
        {
            Timbre.Brass   => new(4, new(1, 21, 14, 1), new(3, 26, 18, 5), new(2, 24, 16, 3), 0, 0),
            Timbre.Strings => new(3, new(2, 28, 12, 1), new(3, 32, 16, 4), new(1, 30, 13, 3), 0, 0),
            Timbre.Bass    => new(4, new(1, 18, 15, 2), new(5, 23, 21, 8), new(2, 19, 19, 6), 0, 0),
            Timbre.Kick    => new(3, new(1, 23, 22, 8), new(3, 29, 27, 15), new(2, 27, 25, 15), 16, 15),
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        WriteModulator(events, ref sequence, sample, port, channel, patch.Body);
        WriteModulator(events, ref sequence, sample, port, channel + 8, patch.Attack);
        WriteModulator(events, ref sequence, sample, port, channel + 4, patch.Colour);
        WriteOperator(events, ref sequence, sample, port, channel + 12, 1,
            127, 31, patch.CarrierDecay, 0, patch.CarrierSustain, 15);
        events.Add(MdEvent.Ym(sample, sequence++, port, 0xB0 + channel, (patch.Feedback << 3) | 2));
    }

    private static void WriteModulator(List<MdEvent> events, ref int sequence, int sample, int port, int offset, Modulator op) =>
        WriteOperator(events, ref sequence, sample, port, offset, op.Multiple, op.Level, 31, op.Decay, 0, op.Sustain, 15);
}
