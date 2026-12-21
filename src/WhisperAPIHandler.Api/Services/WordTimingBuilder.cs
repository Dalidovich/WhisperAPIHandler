using System.Text;
using Whisper.net;

namespace WhisperAPIHandler.Api.Services;

public static class WordTimingBuilder
{
    private const double CentisecondsPerSecond = 100.0;

    public static List<TimedWord> Build(SegmentData segment, double offsetSeconds)
    {
        var pieces = GroupTokens(segment.Tokens ?? [], offsetSeconds);
        var textWords = segment.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var useSegmentText = textWords.Length == pieces.Count;
        var segmentEnd = offsetSeconds + segment.End.TotalSeconds;
        var words = new List<TimedWord>(pieces.Count);
        var previousEnd = offsetSeconds;
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var nextStart = i + 1 < pieces.Count ? pieces[i + 1].Start : segmentEnd;
            var start = Math.Max(piece.Start, previousEnd);
            var end = Math.Max(piece.HasDtw ? nextStart : piece.End, start);
            var text = useSegmentText ? textWords[i] : piece.Text.ToString().Trim();
            words.Add(new TimedWord(text, start, end, piece.Probability));
            previousEnd = end;
        }

        return words;
    }

    private static List<WordPiece> GroupTokens(IEnumerable<WhisperToken> tokens, double offsetSeconds)
    {
        var pieces = new List<WordPiece>();
        WordPiece? current = null;
        foreach (var token in tokens)
        {
            var text = token.Text ?? string.Empty;
            if (text.Length == 0 || IsSpecial(text))
            {
                continue;
            }

            if (current is null || (text[0] == ' ' && current.HasVisibleText))
            {
                var hasDtw = token.DtwTimestamp >= 0;
                current = new WordPiece(offsetSeconds + (hasDtw ? token.DtwTimestamp : token.Start) / CentisecondsPerSecond, hasDtw);
                pieces.Add(current);
            }

            current.Text.Append(text);
            current.End = offsetSeconds + token.End / CentisecondsPerSecond;
            current.AddProbability(token.Probability);
        }

        pieces.RemoveAll(piece => !piece.HasVisibleText);
        return pieces;
    }

    private static bool IsSpecial(string text) => text.StartsWith("[_", StringComparison.Ordinal) || text.StartsWith("<|", StringComparison.Ordinal);

    private sealed class WordPiece(double start, bool hasDtw)
    {
        private double probabilitySum;
        private int probabilityCount;

        public StringBuilder Text { get; } = new();
        public double Start { get; } = start;
        public bool HasDtw { get; } = hasDtw;
        public double End { get; set; } = start;
        public bool HasVisibleText => Text.ToString().Trim().Length > 0;
        public double Probability => probabilityCount == 0 ? 0 : probabilitySum / probabilityCount;

        public void AddProbability(float probability)
        {
            probabilitySum += probability;
            probabilityCount++;
        }
    }
}

public sealed class TimedWord(string text, double start, double end, double probability)
{
    public string Text { get; } = text;
    public double Start { get; set; } = start;
    public double End { get; set; } = end;
    public double Probability { get; } = probability;
}
