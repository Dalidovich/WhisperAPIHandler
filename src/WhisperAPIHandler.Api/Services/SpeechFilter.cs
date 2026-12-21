using WhisperAPIHandler.Api.Models;

namespace WhisperAPIHandler.Api.Services;

public readonly record struct SpeechRegion(double Start, double End);

public static class SpeechFilter
{
    public static IReadOnlyList<TranscriptionSegment> KeepSpeechSegments(IReadOnlyList<TranscriptionSegment> segments, IReadOnlyList<SpeechRegion> speech, double minOverlapRatio)
    {
        var kept = new List<TranscriptionSegment>(segments.Count);
        foreach (var segment in segments)
        {
            var duration = segment.End - segment.Start;
            var overlap = speech.Sum(region => Math.Max(0, Math.Min(region.End, segment.End) - Math.Max(region.Start, segment.Start)));
            if (duration <= 0 ? overlap > 0 || IsInsideSpeech(segment.Start, speech) : overlap / duration >= minOverlapRatio)
            {
                kept.Add(segment);
            }
        }

        return kept;
    }

    private static bool IsInsideSpeech(double time, IReadOnlyList<SpeechRegion> speech) =>
        speech.Any(region => time >= region.Start && time <= region.End);
}
