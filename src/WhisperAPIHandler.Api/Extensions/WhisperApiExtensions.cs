using WhisperAPIHandler.Api.Audio;
using WhisperAPIHandler.Api.Configuration;
using WhisperAPIHandler.Api.Models;
using WhisperAPIHandler.Api.Services;
using WhisperAPIHandler.Api.Swagger;
using Microsoft.OpenApi;

namespace WhisperAPIHandler.Api.Extensions;

public static class WhisperApiExtensions
{
    public static void AddWhisperApi(this IServiceCollection services, WhisperSettings settings)
    {
        services.AddSingleton(settings);
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "WhisperAPIHandler",
                Version = "v1",
                Description = "Local speech recognition API accepting WAV and Ogg/Opus audio."
            });
            options.OperationFilter<RawAudioOperationFilter>();
        });
        services.AddHttpClient("large-downloads", client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<AudioDecoder>();
        services.AddSingleton<CudaRuntimeProvider>();
        services.AddSingleton<WhisperRuntime>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<WhisperRuntime>());
        services.AddSingleton<StreamingTranscriptionHandler>();
    }

    public static void MapWhisperApi(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<WhisperSettings>();
        app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
        app.MapPost("/api/transcriptions", async (HttpRequest request, AudioDecoder decoder, WhisperRuntime whisper, CancellationToken cancellationToken) =>
        {
            if (request.ContentLength is > 0 && request.ContentLength > settings.MaxAudioBytes)
            {
                return Results.Problem("Audio payload exceeds the configured size limit.", statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > settings.MaxAudioBytes)
                {
                    return Results.Problem("Audio payload exceeds the configured size limit.", statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            if (buffer.Length == 0)
            {
                return Results.Problem("Audio payload is empty.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var samples = decoder.Decode(buffer.ToArray());
                var language = request.Query["language"].FirstOrDefault();
                return Results.Ok(await whisper.TranscribeAsync(samples, language, cancellationToken));
            }
            catch (InvalidDataException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (ArgumentException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        })
        .WithName("TranscribeAudio")
        .Produces<TranscriptionResponse>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        app.Map("/api/transcriptions/stream", async (HttpContext context, StreamingTranscriptionHandler handler) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                return Results.Problem("A WebSocket upgrade request is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            string language;
            try
            {
                language = WhisperRuntime.NormalizeLanguage(context.Request.Query["language"].FirstOrDefault() ?? settings.Language);
            }
            catch (ArgumentException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await handler.HandleAsync(socket, language, context.RequestAborted);
            return Results.Empty;
        })
        .WithName("StreamTranscription")
        .ExcludeFromDescription();
    }
}
