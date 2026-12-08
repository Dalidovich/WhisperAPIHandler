namespace WhisperAPIHandler.Api.Configuration;

public sealed class StreamingSettings
{
    public double SpeechThreshold { get; set; } = 0.003;
    public double NoiseMultiplier { get; set; } = 3.0;
    public int EndSilenceMilliseconds { get; set; } = 700;
    public int MinSpeechMilliseconds { get; set; } = 250;
    public int PreRollMilliseconds { get; set; } = 300;
    public int MaxPhraseSeconds { get; set; } = 25;
}
