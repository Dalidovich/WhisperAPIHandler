namespace WhisperAPIHandler.Api.Models;

public sealed record TranscriptionResponse(string Text, string Language, double DurationSeconds, string Backend);
