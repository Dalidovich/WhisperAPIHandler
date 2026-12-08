using System.Buffers.Binary;
using Concentus;

namespace WhisperAPIHandler.Api.Audio;

public sealed class OggOpusStreamDecoder
{
    public const int SampleRate = 48000;
    private const int PageHeaderLength = 27;
    private const int MaxFrameSamples = 5760;
    private const int MaxPacketBytes = 1024 * 1024;
    private static readonly byte[] OggSignature = "OggS"u8.ToArray();
    private static readonly byte[] OpusHeadSignature = "OpusHead"u8.ToArray();
    private static readonly byte[] OpusTagsSignature = "OpusTags"u8.ToArray();

    private readonly IOpusDecoder decoder = OpusCodecFactory.CreateDecoder(SampleRate, 1);
    private readonly float[] frame = new float[MaxFrameSamples];
    private readonly List<byte> packet = [];
    private byte[] pending = new byte[64 * 1024];
    private int pendingLength;
    private int packetIndex;
    private int samplesToSkip;

    public float[] Decode(ReadOnlySpan<byte> data)
    {
        Append(data);
        var output = new List<float>();
        var offset = 0;
        while (TryReadPage(offset, out var pageLength))
        {
            ProcessPage(pending.AsSpan(offset, pageLength), output);
            offset += pageLength;
        }

        if (offset > 0)
        {
            pending.AsSpan(offset, pendingLength - offset).CopyTo(pending);
            pendingLength -= offset;
        }

        return output.ToArray();
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (pendingLength + data.Length > pending.Length)
        {
            Array.Resize(ref pending, Math.Max(pending.Length * 2, pendingLength + data.Length));
        }

        data.CopyTo(pending.AsSpan(pendingLength));
        pendingLength += data.Length;
    }

    private bool TryReadPage(int offset, out int pageLength)
    {
        pageLength = 0;
        var available = pending.AsSpan(offset, pendingLength - offset);
        if (available.Length < PageHeaderLength)
        {
            return false;
        }

        if (!available.StartsWith(OggSignature))
        {
            throw new InvalidDataException("The audio stream is not a valid Ogg stream.");
        }

        var segmentCount = available[26];
        var headerLength = PageHeaderLength + segmentCount;
        if (available.Length < headerLength)
        {
            return false;
        }

        var bodyLength = 0;
        foreach (var lacing in available.Slice(PageHeaderLength, segmentCount))
        {
            bodyLength += lacing;
        }

        if (available.Length < headerLength + bodyLength)
        {
            return false;
        }

        pageLength = headerLength + bodyLength;
        return true;
    }

    private void ProcessPage(ReadOnlySpan<byte> page, List<float> output)
    {
        var segmentCount = page[26];
        var segmentTable = page.Slice(PageHeaderLength, segmentCount);
        var position = PageHeaderLength + segmentCount;
        foreach (var lacing in segmentTable)
        {
            if (packet.Count + lacing > MaxPacketBytes)
            {
                throw new InvalidDataException("The Ogg stream contains an oversized packet.");
            }

            foreach (var value in page.Slice(position, lacing))
            {
                packet.Add(value);
            }

            position += lacing;
            if (lacing < 255)
            {
                ProcessPacket(output);
                packet.Clear();
            }
        }
    }

    private void ProcessPacket(List<float> output)
    {
        var data = packet.ToArray().AsSpan();
        switch (packetIndex++)
        {
            case 0:
                if (data.Length < 19 || !data.StartsWith(OpusHeadSignature))
                {
                    throw new InvalidDataException("The Ogg stream does not contain Opus audio.");
                }

                samplesToSkip = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(10, 2));
                return;
            case 1 when data.StartsWith(OpusTagsSignature):
                return;
        }

        if (data.Length == 0)
        {
            return;
        }

        int decoded;
        try
        {
            decoded = decoder.Decode(data, frame, MaxFrameSamples, false);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The Opus stream contains a corrupted packet.", exception);
        }

        var skipped = Math.Min(samplesToSkip, decoded);
        samplesToSkip -= skipped;
        output.AddRange(frame.AsSpan(skipped, decoded - skipped));
    }
}
