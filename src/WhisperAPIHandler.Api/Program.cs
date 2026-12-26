using WhisperAPIHandler.Api.Extensions;
using WhisperAPIHandler.Api.Configuration;
using WhisperAPIHandler.Api.App;
using WhisperAPIHandler.Api.Security;

namespace WhisperAPIHandler.Api;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var appConfiguration = new ConfigurationBuilder()
            .SetBasePath(PortablePaths.Root)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables("WHISPERAPI_")
            .AddCommandLine(args)
            .Build();
        var settings = appConfiguration.GetSection("Whisper").Get<WhisperSettings>() ?? new WhisperSettings();
        var serverSettings = appConfiguration.GetSection("Server").Get<ServerSettings>() ?? new ServerSettings();
        builder.Services.AddWhisperApi(settings);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = settings.MaxAudioBytes);
        builder.WebHost.UseUrls($"http://{serverSettings.BindAddress}:{serverSettings.Port}");

        var app = builder.Build();
        if (!string.IsNullOrEmpty(serverSettings.AuthorizeToken))
        {
            app.UseMiddleware<TokenAuthorizationMiddleware>(serverSettings.AuthorizeToken);
        }

        app.UseSwagger();
        app.UseSwaggerUI();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.MapWhisperApi();
        await app.RunAsync();
    }
}
