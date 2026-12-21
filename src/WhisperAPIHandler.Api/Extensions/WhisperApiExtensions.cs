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
        app.MapPost("/api/transcriptions", (HttpRequest request, AudioDecoder decoder, WhisperRuntime whisper, CancellationToken cancellationToken) =>
            TranscribeRequestAsync(request, decoder, settings, async samples =>
                Results.Ok(await whisper.TranscribeAsync(samples, request.Query["language"].FirstOrDefault(), cancellationToken)), cancellationToken))
        .WithName("TranscribeAudio")
        .Produces<TranscriptionResponse>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        app.MapPost("/api/transcriptions/timestamps", (HttpRequest request, AudioDecoder decoder, WhisperRuntime whisper, CancellationToken cancellationToken) =>
            TranscribeRequestAsync(request, decoder, settings, async samples =>
            {
                var includeWords = ParseBooleanQuery(request.Query["words"].FirstOrDefault(), "words", defaultValue: false);
                var useVad = ParseBooleanQuery(request.Query["vad"].FirstOrDefault(), "vad", defaultValue: true);
                return Results.Ok(await whisper.TranscribeWithTimestampsAsync(samples, request.Query["language"].FirstOrDefault(), includeWords, useVad, cancellationToken));
            }, cancellationToken))
        .WithName("TranscribeAudioWithTimestamps")
        .Produces<TimestampedTranscriptionResponse>()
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

    private static async Task<IResult> TranscribeRequestAsync(HttpRequest request, AudioDecoder decoder, WhisperSettings settings, Func<float[], Task<IResult>> transcribe, CancellationToken cancellationToken)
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
            return await transcribe(samples);
        }
        catch (InvalidDataException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ArgumentException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static bool ParseBooleanQuery(string? value, string name, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return bool.TryParse(value, out var parsed) ? parsed : throw new ArgumentException($"Query parameter '{name}' must be 'true' or 'false'.");
    }
}
