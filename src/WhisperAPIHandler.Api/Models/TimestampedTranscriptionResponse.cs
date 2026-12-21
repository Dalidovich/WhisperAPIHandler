using System.Text.Json.Serialization;

namespace WhisperAPIHandler.Api.Models;

public sealed record TimestampedTranscriptionResponse(
    string Text,
    string Language,
    double DurationSeconds,
    string Backend,
    IReadOnlyList<TranscriptionSegment> Segments);

public sealed record TranscriptionSegment(
    double Start,
    double End,
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TranscriptionWord>? Words);

public sealed record TranscriptionWord(double Start, double End, string Text, double Probability);
