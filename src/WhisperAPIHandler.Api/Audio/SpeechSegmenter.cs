using WhisperAPIHandler.Api.Configuration;

namespace WhisperAPIHandler.Api.Audio;

public sealed record SpeechPhrase(float[] Samples, double StartSeconds);

public sealed class SpeechSegmenter
{
    private const int FrameMilliseconds = 20;
    private const int NoiseWindowFrames = 5000 / FrameMilliseconds;
    private const double NoisePercentile = 0.1;

    private readonly int sampleRate;
    private readonly int frameSamples;
    private readonly double threshold;
    private readonly double noiseMultiplier;
    private readonly Queue<double> noiseWindow = new();
    private readonly List<double> sortedLevels = new(NoiseWindowFrames);
    private readonly int endSilenceFrames;
    private readonly int minSpeechFrames;
    private readonly int preRollFrames;
    private readonly int maxPhraseSamples;
    private readonly float[] frame;
    private readonly Queue<float[]> preRoll = new();
    private readonly List<float> phrase = [];
    private int frameFill;
    private long processedSamples;
    private long phraseStartSample;
    private bool inSpeech;
    private int speechFrames;
    private int silentFrames;

    public SpeechSegmenter(StreamingSettings settings, int sampleRate)
    {
        this.sampleRate = sampleRate;
        frameSamples = sampleRate * FrameMilliseconds / 1000;
        threshold = settings.SpeechThreshold;
        noiseMultiplier = settings.NoiseMultiplier;
        endSilenceFrames = Math.Max(1, settings.EndSilenceMilliseconds / FrameMilliseconds);
        minSpeechFrames = Math.Max(1, settings.MinSpeechMilliseconds / FrameMilliseconds);
        preRollFrames = Math.Max(0, settings.PreRollMilliseconds / FrameMilliseconds);
        maxPhraseSamples = Math.Max(1, settings.MaxPhraseSeconds) * sampleRate;
        frame = new float[frameSamples];
    }

    public IReadOnlyList<SpeechPhrase> Push(ReadOnlySpan<float> samples)
    {
        var phrases = new List<SpeechPhrase>();
        while (!samples.IsEmpty)
        {
            var count = Math.Min(frameSamples - frameFill, samples.Length);
            samples[..count].CopyTo(frame.AsSpan(frameFill));
            frameFill += count;
            samples = samples[count..];
            if (frameFill == frameSamples)
            {
                ProcessFrame(phrases);
                frameFill = 0;
            }
        }

        return phrases;
    }

    public IReadOnlyList<SpeechPhrase> Flush()
    {
        var phrases = new List<SpeechPhrase>();
        if (inSpeech)
        {
            phrase.AddRange(frame.AsSpan(0, frameFill));
            EmitPhrase(phrases);
        }

        frameFill = 0;
        return phrases;
    }

    private void ProcessFrame(List<SpeechPhrase> phrases)
    {
        var frameStart = processedSamples;
        processedSamples += frameSamples;
        var voiced = IsVoiced(frame);

        if (!inSpeech)
        {
            if (!voiced)
            {
                preRoll.Enqueue((float[])frame.Clone());
                if (preRoll.Count > preRollFrames)
                {
                    preRoll.Dequeue();
                }

                return;
            }

            StartPhrase(frameStart);
            return;
        }

        phrase.AddRange(frame);
        if (voiced)
        {
            speechFrames++;
            silentFrames = 0;
        }
        else
        {
            silentFrames++;
        }

        if (silentFrames >= endSilenceFrames || phrase.Count >= maxPhraseSamples)
        {
            EmitPhrase(phrases);
        }
    }

    private void StartPhrase(long frameStart)
    {
        inSpeech = true;
        speechFrames = 1;
        silentFrames = 0;
        phraseStartSample = frameStart - (long)preRoll.Count * frameSamples;
        foreach (var buffered in preRoll)
        {
            phrase.AddRange(buffered);
        }

        preRoll.Clear();
        phrase.AddRange(frame);
    }

    private void EmitPhrase(List<SpeechPhrase> phrases)
    {
        if (speechFrames >= minSpeechFrames)
        {
            phrases.Add(new SpeechPhrase(phrase.ToArray(), (double)phraseStartSample / sampleRate));
        }

        phrase.Clear();
        inSpeech = false;
        speechFrames = 0;
        silentFrames = 0;
    }

    private bool IsVoiced(ReadOnlySpan<float> samples)
    {
        double energy = 0;
        foreach (var sample in samples)
        {
            energy += sample * sample;
        }

        var level = Math.Sqrt(energy / samples.Length);
        TrackNoiseLevel(level);
        return level >= Math.Max(threshold, EstimateNoiseFloor() * noiseMultiplier);
    }

    private void TrackNoiseLevel(double level)
    {
        noiseWindow.Enqueue(level);
        InsertSorted(level);
        if (noiseWindow.Count > NoiseWindowFrames)
        {
            var expired = noiseWindow.Dequeue();
            sortedLevels.RemoveAt(sortedLevels.BinarySearch(expired));
        }
    }

    private void InsertSorted(double level)
    {
        var index = sortedLevels.BinarySearch(level);
        sortedLevels.Insert(index >= 0 ? index : ~index, level);
    }

    private double EstimateNoiseFloor() => sortedLevels[(int)((sortedLevels.Count - 1) * NoisePercentile)];
}
