using WhisperAPIHandler.Api.Models;

namespace WhisperAPIHandler.Api.Services;

public sealed class SegmentTimeline
{
    private readonly List<SegmentDraft> segments = [];

    public void Add(string text, double start, double end, List<TimedWord> words)
    {
        if (words.Count > 0)
        {
            start = words[0].Start;
            end = Math.Max(end, words[^1].Start);
        }

        segments.Add(new SegmentDraft(text, start, Math.Max(end, start), words));
    }

    public IReadOnlyList<TranscriptionSegment> Build(bool includeWords)
    {
        for (var i = 1; i < segments.Count; i++)
        {
            var previous = segments[i - 1];
            var current = segments[i];
            if (current.Start >= previous.End)
            {
                continue;
            }

            if (current.Start >= previous.Start)
            {
                previous.End = current.Start;
            }
            else
            {
                current.Start = previous.End;
                current.End = Math.Max(current.End, current.Start);
            }
        }

        return segments.Select(segment => segment.ToResponse(includeWords)).ToList();
    }

    private static double Round(double seconds) => Math.Round(seconds, 2);

    private sealed class SegmentDraft(string text, double start, double end, List<TimedWord> words)
    {
        public string Text { get; } = text;
        public double Start { get; set; } = start;
        public double End { get; set; } = end;

        public TranscriptionSegment ToResponse(bool includeWords)
        {
            return new TranscriptionSegment(Round(Start), Round(End), Text, includeWords ? BuildWords() : null);
        }

        private List<TranscriptionWord> BuildWords()
        {
            var result = new List<TranscriptionWord>(words.Count);
            var previousEnd = Start;
            foreach (var word in words)
            {
                var wordStart = Math.Clamp(word.Start, previousEnd, End);
                var wordEnd = Math.Clamp(word.End, wordStart, End);
                result.Add(new TranscriptionWord(Round(wordStart), Round(wordEnd), word.Text, Math.Round(word.Probability, 4)));
                previousEnd = wordEnd;
            }

            return result;
        }
    }
}
