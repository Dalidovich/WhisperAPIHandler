**English** | [Русский](README.md)

<p align="center">
  <img src="docs/icon.png" alt="WhisperAPIHandler icon" width="128">
</p>

# WhisperAPIHandler

A local ASP.NET Core API for speech recognition via Whisper.net. One service instance loads one `ggml-large-v3-turbo` model and processes audio from multiple applications sequentially.

## Running

The .NET 9 SDK is required for development. On first launch, the API downloads the model into the `models` folder next to the application. On Windows, Vulkan requires an installed graphics card driver; if Vulkan or a suitable graphics card is unavailable, the service starts the CPU backend.

```powershell
dotnet run --project src/WhisperAPIHandler.Api
```

By default, the API listens on `http://127.0.0.1:5080`. The `Whisper.Backend` setting in `appsettings.json` selects `Vulkan` (default), `Cuda` or `Cpu`. The same file defines `GpuName`, `CpuThreads`, `Language` and `MaxAudioBytes`; the server address and port are in the `Server` section. An empty `GpuName` selects the first discrete Vulkan card with fp16. CUDA 13 is supported on Windows x64 for RTX 30xx and newer GPUs with NVIDIA driver 580+; when this mode is selected, the required runtime libraries are loaded next to the application, and the CUDA cache also stays in the application folder. On other platforms, selecting CUDA falls back to CPU.

The Windows x64 publish includes the Whisper CUDA runtime and is therefore noticeably larger; the NVIDIA libraries themselves are downloaded to `runtime/cuda` only when running with `Backend: Cuda`.

After starting, open `http://127.0.0.1:5080/swagger`, select `POST /api/transcriptions`, click **Try it out**, choose a language and a file, then click **Execute**. A test recording is available at [samples/test-audio.ogg](samples/test-audio.ogg).

The script creates a self-contained single-file publish in `publish/<RID>`. By default this is Windows x64; Linux x64 is selected with a parameter:

```powershell
.\build-single-exe.ps1
.\build-single-exe.ps1 -Runtime linux-x64
```

The output folder contains a single application executable and `runtimes/` with native CPU/Vulkan libraries, and for Windows x64 also CUDA. Native libraries are not extracted to temporary directories. The script preserves `appsettings.json` and the already downloaded model between builds. The model is loaded next to the application on first launch.

## Authorization

The `Server.AuthorizeToken` setting in `appsettings.json` defines the access token; changes take effect after a restart. An empty string (default) disables authorization. Any non-empty value, even a single space, makes the token mandatory for every request, including `/health`, `/swagger` and WebSocket. Without a valid token the server responds with HTTP 401.

```json
"Server": {
  "BindAddress": "127.0.0.1",
  "Port": 5080,
  "AuthorizeToken": "my-secret-token"
}
```

The token can also be set at launch with the `--Server:AuthorizeToken=my-secret-token` argument or the `WHISPERAPI_Server__AuthorizeToken` environment variable.

Ways to pass the token:

- the `Authorization: Bearer my-secret-token` header: the primary option, also for WebSocket;
- the `?access_token=my-secret-token` parameter: for clients that cannot set headers, such as browser WebSockets. A token in the URL may end up in history and proxy logs;
- HTTP Basic, with the token as the password and any user name. The browser asks for them when you open `/swagger`.

```powershell
curl.exe -H "Authorization: Bearer my-secret-token" "http://127.0.0.1:5080/health"
```

The service uses unencrypted HTTP, so the token is sent in plain text. For access from an untrusted network, put an HTTPS proxy in front of the service.

## API

`GET /health` returns `{"status":"ready"}` after the model has loaded.

`POST /api/transcriptions` accepts raw audio file bytes in the request body. PCM WAV and Ogg/Opus are supported. Audio is converted to 16 kHz mono PCM in memory; requests are serialized and no temporary files are created.

```powershell
curl.exe -X POST "http://127.0.0.1:5080/api/transcriptions?language=auto" `
  -H "Content-Type: audio/ogg" `
  --data-binary "@voice.ogg"
```

The `language` parameter is optional: `auto` (default), `ru` or `en`. The response contains the text, language, duration and actual backend:

```json
{
  "text": "Sample recognized text.",
  "language": "ru",
  "durationSeconds": 3.2,
  "backend": "Vulkan (NVIDIA GeForce ...)"
}
```

An unsupported or corrupted file returns HTTP 400; exceeding `MaxAudioBytes` returns HTTP 413.

### Recognition with timestamps

`POST /api/transcriptions/timestamps` accepts the same request as `POST /api/transcriptions` and additionally returns `segments`: phrases with start and end times in seconds from the start of the audio. Suitable for long recordings such as a full episode (~24 min, 16 kHz mono WAV ≈ 46 MB).

```powershell
curl.exe -X POST "http://127.0.0.1:5080/api/transcriptions/timestamps?language=ru&words=true" `
  -H "Content-Type: audio/wav" `
  --data-binary "@episode.wav"
```

Parameters:

- `language` — same as for `POST /api/transcriptions`.
- `words` — `true` adds a `words` array with word timestamps and recognition probability to each segment; defaults to `false`, in which case the `words` field is omitted.
- `vad` — defaults to `true`: segments that Silero VAD does not consider speech (less than 20% of their duration is speech) are removed from `segments` and `text`. This cuts whisper hallucinations on silence and music ("Subtitles by…", "Music."). Quiet lines over noise may be removed too; `vad=false` disables the filter. The `ggml-silero-v6.2.0.bin` model (~1 MB) is downloaded to `models/` on first start; if it cannot be loaded, the filter is skipped.

```json
{
  "text": "Test recording. Unintelligible text.",
  "language": "en",
  "durationSeconds": 34.36,
  "backend": "CUDA 13 (NVIDIA GeForce ...)",
  "segments": [
    {
      "start": 6.52,
      "end": 8.64,
      "text": "Test recording.",
      "words": [
        { "start": 6.52, "end": 7.24, "text": "Test", "probability": 0.62 },
        { "start": 7.24, "end": 8.64, "text": "recording.", "probability": 0.84 }
      ]
    }
  ]
}
```

Timestamps come from whisper.cpp DTW alignment (flash attention is therefore disabled). Segments are ordered and do not overlap; words are ordered, do not overlap and stay within their segment. A word ends where the next word starts, so its end may include a pause. Long audio is processed in 120 s windows.

### Streaming recognition

`ws://127.0.0.1:5080/api/transcriptions/stream?language=auto` is a WebSocket endpoint (not shown in Swagger). The `language` parameter is the same as for `POST /api/transcriptions`.

1. The client sends an Ogg/Opus stream in binary messages of arbitrary size, as it is being recorded. Message boundaries do not have to align with Ogg pages.
2. The server splits the sound into phrases by pauses and, after each phrase, sends a text message:

   ```json
   {"type":"phrase","text":"One, two, three.","language":"ru","startSeconds":6.42,"durationSeconds":4.7,"backend":"Vulkan (NVIDIA GeForce ...)"}
   ```

   `startSeconds` is the start of the phrase from the beginning of the stream. Phrases without recognized text are not sent.
3. To finish the stream, the client sends the text message `end` (or closes its side of the connection). The server recognizes the last phrase, sends the remaining results and closes the connection with `NormalClosure`.

On a corrupted stream or an unknown text command, the server sends `{"type":"error","message":"..."}` and closes the connection with `InvalidPayloadData`. Phrases from multiple connections and regular requests are recognized one at a time on a single model.

Phrase segmentation is configured in the `Whisper.Streaming` section:

| Parameter | Default | Purpose |
|---|---|---|
| `SpeechThreshold` | `0.003` | Minimum RMS speech level (≈ −50 dBFS) |
| `NoiseMultiplier` | `3.0` | How many times louder than the background noise estimate (10th percentile over 5 s) speech must be |
| `EndSilenceMilliseconds` | `700` | Pause that ends a phrase |
| `MinSpeechMilliseconds` | `250` | Shorter sound bursts are discarded |
| `PreRollMilliseconds` | `300` | How much audio before the start of speech is added to the phrase |
| `MaxPhraseSeconds` | `25` | Forced end of an overly long phrase |
