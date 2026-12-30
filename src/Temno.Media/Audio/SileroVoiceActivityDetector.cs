using Microsoft.ML.OnnxRuntime;

namespace Temno.Media.Audio;

/// <summary>Silero v6.3 on 16 kHz mono PCM. All boundaries are local to one decoded window.</summary>
internal sealed class SileroVoiceActivityDetector : IDisposable
{
    private const int Rate = SilenceDetector.SampleRate;
    private const int Cell = 512;
    private const int Context = 64;
    private const int Lead = 2 * Cell;
    private const int Trail = Cell;
    private readonly InferenceSession _session;

    private SileroVoiceActivityDetector(byte[] model)
    {
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        _session = new InferenceSession(model, options);
    }

    internal static SileroVoiceActivityDetector? Open() =>
        SileroVadModelStore.ReadPinned(SileroVadModelStore.ModelPath) is { } model ? new(model) : null;

    public void Dispose() => _session.Dispose();

    /// <summary>
    /// <paramref name="gain"/> raises what the model listens to, clipped at full scale, without
    /// touching the caller's samples.
    /// </summary>
    internal float[] Probabilities(ReadOnlySpan<float> samples, CancellationToken cancellationToken, float gain = 1f)
    {
        var probabilities = new float[(samples.Length + Cell - 1) / Cell];
        if (probabilities.Length == 0) return probabilities;

        // Reset recurrent state for each overlapping decode window. Reuse the tensors across cells.
        var input = new float[Context + Cell];
        var state = new float[256];
        var next = new float[256];
        var score = new float[1];
        using var audio = OrtValue.CreateTensorValueFromMemory(input, [1, input.Length]);
        using var previousState = OrtValue.CreateTensorValueFromMemory(state, [2, 1, 128]);
        using var rate = OrtValue.CreateTensorValueFromMemory(new long[] { Rate }, []);
        using var output = OrtValue.CreateTensorValueFromMemory(score, [1, 1]);
        using var nextState = OrtValue.CreateTensorValueFromMemory(next, [2, 1, 128]);
        using var options = new RunOptions();
        string[] inputNames = ["input", "state", "sr"];
        string[] outputNames = ["output", "stateN"];
        OrtValue[] inputs = [audio, previousState, rate];
        OrtValue[] outputs = [output, nextState];

        for (var i = 0; i < probabilities.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(Cell, samples.Length - i * Cell);
            samples.Slice(i * Cell, count).CopyTo(input.AsSpan(Context));
            if (gain != 1f)
            {
                foreach (ref var sample in input.AsSpan(Context, count))
                    sample = Math.Clamp(sample * gain, -1f, 1f);
            }
            input.AsSpan(Context + count).Clear();
            _session.Run(options, inputNames, inputs, outputNames, outputs);
            probabilities[i] = score[0];
            next.CopyTo(state, 0);
            input.AsSpan(Cell, Context).CopyTo(input);
        }
        return probabilities;
    }

    internal readonly record struct Speech(int Start, int End);
    internal readonly record struct Chunk(int From, int To, int KeepFrom, int KeepTo);

    internal static List<Speech> Islands(ReadOnlySpan<float> probabilities, int sampleCount)
    {
        var speech = new List<Speech>();
        var start = -1;
        var last = -1;
        var hits = 0;
        for (var i = 0; i <= probabilities.Length; i++)
        {
            if (i < probabilities.Length && probabilities[i] >= (start < 0 ? 0.5f : 0.30f))
            {
                if (start < 0) start = i;
                last = i;
                hits++;
            }
            // Bridge brief closures within words. Ignore isolated spikes under 96 ms.
            if (start < 0 || (i < probabilities.Length && i - last < 8)) continue;
            if (hits >= 3)
                speech.Add(new(start * Cell, Math.Min(sampleCount, (last + 1) * Cell)));
            start = -1;
            hits = 0;
        }
        return speech;
    }

    // Keep phoneme edges just outside the detected cells. Whisper gets more context than
    // the mapper may display, so a decoder timestamp in the padding cannot extend a caption.
    internal static List<SilenceRange> Pauses(List<Speech> speech, int sampleCount)
    {
        var pauses = new List<SilenceRange>();
        var previous = 0;
        foreach (var island in speech)
        {
            var end = island.Start - Lead;
            if (end > previous)
                pauses.Add(new((double)previous / Rate, (double)end / Rate));
            previous = island.End + Trail;
        }
        if (sampleCount > previous)
            pauses.Add(new((double)previous / Rate, (double)sampleCount / Rate));
        return pauses;
    }

    internal static IEnumerable<Chunk> Chunks(List<Speech> speech, int sampleCount)
    {
        const int padding = 15 * Cell;
        const int maxSpeech = 28 * Rate;
        const int joinGap = 1800 * Rate / 1000;
        for (var i = 0; i < speech.Count; i++)
        {
            var (start, end) = speech[i];
            var left = Math.Max(0, start - Lead);
            // Prefer a natural pause over a hard split. Adjacent chunks share only context.
            while (i + 1 < speech.Count)
            {
                var next = speech[i + 1];
                var gap = next.Start - end;
                if (gap > joinGap || next.End - start > maxSpeech) break;
                // An isolated short reply is easily lost at the tail of a longer utterance.
                if (gap >= 2 * padding && next.End - next.Start < Rate / 2) break;
                end = next.End;
                i++;
            }

            while (start < end)
            {
                var stop = Math.Min(end, start + maxSpeech);
                var from = Math.Max(0, start - padding);
                var to = Math.Min(sampleCount, stop + padding);
                var right = stop == end ? Math.Min(sampleCount, stop + Trail) : stop;
                yield return new Chunk(from, to, left, right);
                left = start = stop;
            }
        }
    }
}
