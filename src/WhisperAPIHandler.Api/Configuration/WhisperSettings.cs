namespace WhisperAPIHandler.Api.Configuration;

public sealed class WhisperSettings
{
    public string Backend { get; set; } = "Vulkan";
    public string GpuName { get; set; } = string.Empty;
    public int CpuThreads { get; set; }
    public string Language { get; set; } = "auto";
    public long MaxAudioBytes { get; set; } = 100 * 1024 * 1024;
    public StreamingSettings Streaming { get; set; } = new();
}
