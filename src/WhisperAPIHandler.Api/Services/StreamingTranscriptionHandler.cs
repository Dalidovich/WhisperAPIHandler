using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using WhisperAPIHandler.Api.Audio;
using WhisperAPIHandler.Api.Configuration;
using WhisperAPIHandler.Api.Models;

namespace WhisperAPIHandler.Api.Services;

public sealed class StreamingTranscriptionHandler(WhisperSettings settings, WhisperRuntime whisper, ILogger<StreamingTranscriptionHandler> logger)
{
    private const int ReceiveBufferBytes = 16 * 1024;
    private const string EndOfStreamCommand = "end";
    private static readonly TimeSpan CloseDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions MessageJsonOptions = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task HandleAsync(WebSocket socket, string language, CancellationToken cancellationToken)
    {
        logger.LogInformation("Streaming session started: language={Language}", language);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var phrases = Channel.CreateUnbounded<SpeechPhrase>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var transcription = TranscribePhrasesAsync(socket, phrases.Reader, language, session);

        string? failure = null;
        try
        {
            await ReceiveAudioAsync(socket, phrases.Writer, session.Token);
        }
        catch (InvalidDataException exception)
        {
            failure = exception.Message;
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
            session.Cancel();
        }
        finally
        {
            phrases.Writer.TryComplete();
        }

        try
        {
            await transcription;
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
            logger.LogInformation("Streaming session aborted by the client");
            return;
        }

        if (session.IsCancellationRequested)
        {
            logger.LogInformation("Streaming session aborted by the client");
            return;
        }

        await CompleteAsync(socket, failure, cancellationToken);
        logger.LogInformation("Streaming session completed: failure={Failure}", failure);
    }

    private async Task ReceiveAudioAsync(WebSocket socket, ChannelWriter<SpeechPhrase> writer, CancellationToken cancellationToken)
    {
        var decoder = new OggOpusStreamDecoder();
        var segmenter = new SpeechSegmenter(settings.Streaming, OggOpusStreamDecoder.SampleRate);
        var buffer = new byte[ReceiveBufferBytes];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                if (result.EndOfMessage && Encoding.UTF8.GetString(buffer, 0, result.Count).Trim() == EndOfStreamCommand)
                {
                    break;
                }

                throw new InvalidDataException($"The only supported text message is '{EndOfStreamCommand}'.");
            }

            Publish(segmenter.Push(decoder.Decode(buffer.AsSpan(0, result.Count))), writer);
        }

        Publish(segmenter.Flush(), writer);
    }

    private static void Publish(IReadOnlyList<SpeechPhrase> phrases, ChannelWriter<SpeechPhrase> writer)
    {
        foreach (var phrase in phrases)
        {
            writer.TryWrite(phrase);
        }
    }

    private async Task TranscribePhrasesAsync(WebSocket socket, ChannelReader<SpeechPhrase> reader, string language, CancellationTokenSource session)
    {
        try
        {
            await foreach (var phrase in reader.ReadAllAsync(session.Token))
            {
                var samples = AudioDecoder.DownsampleFrom48Khz(phrase.Samples);
                var result = await whisper.TranscribeAsync(samples, language, session.Token);
                if (result.Text.Length == 0)
                {
                    continue;
                }

                var message = new StreamingPhraseMessage(result.Text, result.Language, Math.Round(phrase.StartSeconds, 2), Math.Round(result.DurationSeconds, 2), result.Backend);
                await SendAsync(socket, message, session.Token);
            }
        }
        catch
        {
            await session.CancelAsync();
            throw;
        }
    }

    private static async Task CompleteAsync(WebSocket socket, string? failure, CancellationToken cancellationToken)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        if (failure is null)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Stream completed", cancellationToken);
            return;
        }

        await SendAsync(socket, new StreamingErrorMessage(failure), cancellationToken);
        if (socket.State == WebSocketState.CloseReceived)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidPayloadData, "Invalid audio stream", cancellationToken);
            return;
        }

        using var drainTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainTimeout.CancelAfter(CloseDrainTimeout);
        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.InvalidPayloadData, "Invalid audio stream", drainTimeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
        }
    }

    private static Task SendAsync<T>(WebSocket socket, T message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, MessageJsonOptions);
        return socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken);
    }
}
