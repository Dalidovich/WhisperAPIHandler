namespace WhisperAPIHandler.Api.Configuration;

public sealed class ServerSettings
{
    public string BindAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5080;
    public string AuthorizeToken { get; set; } = "";
}
