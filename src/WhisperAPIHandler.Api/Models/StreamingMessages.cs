namespace WhisperAPIHandler.Api.Models;

public sealed record StreamingPhraseMessage(string Text, string Language, double StartSeconds, double DurationSeconds, string Backend)
{
    public string Type => "phrase";
}

public sealed record StreamingErrorMessage(string Message)
{
    public string Type => "error";
}
