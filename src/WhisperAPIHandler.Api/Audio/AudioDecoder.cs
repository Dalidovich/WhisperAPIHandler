using System.Runtime.InteropServices;
using Concentus;
using Concentus.Oggfile;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WhisperAPIHandler.Api.Audio;

public sealed class AudioDecoder
{
    private const int OutputSampleRate = 16000;
    private static readonly byte[] OggSignature = "OggS"u8.ToArray();
    private static readonly byte[] OpusSignature = "OpusHead"u8.ToArray();

    public float[] Decode(byte[] audio)
    {
        if (IsOggOpus(audio))
        {
            return DecodeOggOpus(audio);
        }

        if (IsWave(audio))
        {
            return DecodeWave(audio);
        }

        throw new InvalidDataException("Supported audio formats are WAV and Ogg/Opus.");
    }

    private static bool IsOggOpus(ReadOnlySpan<byte> audio) => audio.StartsWith(OggSignature) && audio.IndexOf(OpusSignature) >= 0;

    private static bool IsWave(ReadOnlySpan<byte> audio) =>
        audio.Length >= 12 && audio[..4].SequenceEqual("RIFF"u8) && audio.Slice(8, 4).SequenceEqual("WAVE"u8);

    private static float[] DecodeOggOpus(byte[] audio)
    {
        using var stream = new MemoryStream(audio, writable: false);
        var reader = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(48000, 1), stream);
        var samples = new List<float>();
        while (reader.HasNextPacket)
        {
            var packet = reader.DecodeNextPacket();
            if (packet is not null)
            {
                foreach (var sample in packet)
                {
                    samples.Add(sample / 32768f);
                }
            }
        }

        if (samples.Count == 0)
        {
            throw new InvalidDataException("The Ogg/Opus stream contains no audio samples.");
        }

        return DownsampleFrom48Khz(CollectionsMarshal.AsSpan(samples));
    }

    private static float[] DecodeWave(byte[] audio)
    {
        using var stream = new MemoryStream(audio, writable: false);
        using var reader = new WaveFileReader(stream);
        ISampleProvider provider = reader.ToSampleProvider();
        if (provider.WaveFormat.Channels > 1)
        {
            provider = new StereoToMonoSampleProvider(provider);
        }

        if (provider.WaveFormat.SampleRate != OutputSampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, OutputSampleRate);
        }

        var output = new List<float>();
        var buffer = new float[OutputSampleRate];
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        if (output.Count == 0)
        {
            throw new InvalidDataException("The WAV stream contains no audio samples.");
        }

        return output.ToArray();
    }

    public static float[] DownsampleFrom48Khz(ReadOnlySpan<float> source)
    {
        const int factor = 3;
        const int halfLength = 24;
        var taps = BuildFilterTaps(halfLength, 0.45 / factor);
        var result = new float[source.Length / factor];
        for (var i = 0; i < result.Length; i++)
        {
            var center = i * factor;
            double sum = 0;
            for (var tap = -halfLength; tap <= halfLength; tap++)
            {
                var index = center + tap;
                if (index >= 0 && index < source.Length)
                {
                    sum += source[index] * taps[tap + halfLength];
                }
            }

            result[i] = (float)sum;
        }

        return result;
    }

    private static double[] BuildFilterTaps(int halfLength, double cutoffRatio)
    {
        var taps = new double[halfLength * 2 + 1];
        double total = 0;
        for (var i = 0; i < taps.Length; i++)
        {
            var offset = i - halfLength;
            var sinc = offset == 0 ? 2 * cutoffRatio : Math.Sin(2 * Math.PI * cutoffRatio * offset) / (Math.PI * offset);
            var window = 0.5 + 0.5 * Math.Cos(Math.PI * offset / (halfLength + 1));
            taps[i] = sinc * window;
            total += taps[i];
        }

        for (var i = 0; i < taps.Length; i++)
        {
            taps[i] /= total;
        }

        return taps;
    }
}
