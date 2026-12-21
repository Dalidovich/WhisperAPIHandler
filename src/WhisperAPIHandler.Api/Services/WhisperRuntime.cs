using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;
using WhisperAPIHandler.Api.App;
using WhisperAPIHandler.Api.Configuration;
using WhisperAPIHandler.Api.Models;

namespace WhisperAPIHandler.Api.Services;

public sealed partial class WhisperRuntime(WhisperSettings settings, ILogger<WhisperRuntime> logger, IHttpClientFactory httpClientFactory, CudaRuntimeProvider cudaRuntime) : IHostedService, IDisposable
{
    private const int SampleRate = 16000;
    private const double PassWindowSeconds = 120.0;
    private const double PassCutMarginSeconds = 5.0;
    private const double ResumeToleranceSeconds = 2.0;
    private const double MinSpeechOverlapRatio = 0.2;
    private const string WhisperModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo.bin";
    private const string VadModelUrl = "https://huggingface.co/ggml-org/whisper-vad/resolve/main/ggml-silero-v6.2.0.bin";
    private readonly SemaphoreSlim gate = new(1, 1);
    private WhisperFactory? factory;
    private WhisperVadFactory? vadFactory;
    private int? cpuThreads;
    private string backend = "unavailable";
    private int disposed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        RuntimeOptions.LibraryPath = PortablePaths.ExecutablePath;        ValidateSettings();
        await EnsureModelAsync(WhisperModelUrl, PortablePaths.ModelPath, cancellationToken);
        await LoadFactoryAsync(cancellationToken);
        logger.LogInformation("Whisper initialized on {Backend} using model {Model}", backend, PortablePaths.ModelPath);
        await LoadVadFactoryAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(float[] samples, string? requestedLanguage, CancellationToken cancellationToken)
    {
        var result = await TranscribeCoreAsync(samples, requestedLanguage, includeWords: false, useVad: false, cancellationToken);
        return new TranscriptionResponse(result.Text, result.Language ?? "unknown", (double)samples.Length / 16000, backend);
    }

    public async Task<TimestampedTranscriptionResponse> TranscribeWithTimestampsAsync(float[] samples, string? requestedLanguage, bool includeWords, bool useVad, CancellationToken cancellationToken)
    {
        var result = await TranscribeCoreAsync(samples, requestedLanguage, includeWords, useVad, cancellationToken);
        return new TimestampedTranscriptionResponse(result.Text, result.Language ?? "unknown", (double)samples.Length / 16000, backend, result.Segments);
    }

    private async Task<RecognitionResult> TranscribeCoreAsync(float[] samples, string? requestedLanguage, bool includeWords, bool useVad, CancellationToken cancellationToken)
    {
        if (factory is null)
        {
            throw new InvalidOperationException("Whisper runtime is not initialized.");
        }

        var language = NormalizeLanguage(requestedLanguage ?? settings.Language);
        logger.LogInformation("Transcription started: requestedLanguage={RequestedLanguage}, effectiveLanguage={Language}, samples={SampleCount}, durationSeconds={DurationSeconds:F2}, words={IncludeWords}, vad={UseVad}, backend={Backend}", requestedLanguage, language, samples.Length, (double)samples.Length / 16000, includeWords, useVad, backend);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var recognition = await ProcessAsync(samples, language, includeWords, cancellationToken);
            var detected = recognition.Language;
            if (language == "auto" && recognition.Text.Length > 0 && detected is not ("ru" or "en"))
            {
                language = DetectRussianOrEnglish(samples);
                recognition = await ProcessAsync(samples, language, includeWords, cancellationToken);
            }

            if (useVad)
            {
                recognition = FilterNonSpeech(recognition, samples);
            }

            var resultLanguage = language == "auto" ? detected ?? "unknown" : language;
            logger.LogInformation("Transcription completed: language={Language}, detectedLanguage={DetectedLanguage}, segments={SegmentCount}, textLength={TextLength}, text={Text}", resultLanguage, detected, recognition.Segments.Count, recognition.Text.Length, recognition.Text);
            return recognition with { Language = resultLanguage };
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        factory?.Dispose();
        factory = null;
        vadFactory?.Dispose();
        vadFactory = null;
        gate.Dispose();
    }

    private async Task LoadVadFactoryAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureModelAsync(VadModelUrl, PortablePaths.VadModelPath, cancellationToken);
            vadFactory = WhisperVadFactory.FromPath(PortablePaths.VadModelPath, new WhisperFactoryOptions { UseGpu = false });
            logger.LogInformation("VAD initialized using model {Model}", PortablePaths.VadModelPath);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "VAD model could not be loaded; non-speech filtering is disabled");
        }
    }

    private RecognitionResult FilterNonSpeech(RecognitionResult recognition, float[] samples)
    {
        if (vadFactory is null)
        {
            return recognition;
        }

        using var processor = vadFactory.CreateBuilder().WithThreads(Math.Max(1, Environment.ProcessorCount / 2)).Build();
        var speech = processor.DetectSpeech(samples)
            .Select(region => new SpeechRegion(region.Start.TotalSeconds, region.End.TotalSeconds))
            .ToList();
        var kept = SpeechFilter.KeepSpeechSegments(recognition.Segments, speech, MinSpeechOverlapRatio);
        logger.LogInformation("VAD found {RegionCount} speech regions; kept {Kept} of {Total} segments", speech.Count, kept.Count, recognition.Segments.Count);
        return recognition with { Text = string.Join(" ", kept.Select(segment => segment.Text)), Segments = kept };
    }

    private async Task EnsureModelAsync(string url, string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            return;
        }

        Directory.CreateDirectory(PortablePaths.ModelsDirectory);
        var partialPath = path + ".download";
        try
        {
            using var response = await httpClientFactory.CreateClient("large-downloads").GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                await input.CopyToAsync(output, cancellationToken);
            }

            File.Move(partialPath, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(partialPath))
            {
                File.Delete(partialPath);
            }

            throw;
        }
    }

    private async Task LoadFactoryAsync(CancellationToken cancellationToken)
    {
        if (settings.Backend.Equals("Cpu", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];
            factory = CreateFactory(useGpu: false);
            SetCpuBackend("CPU backend is configured");
            return;
        }

        if (settings.Backend.Equals("Cuda", StringComparison.OrdinalIgnoreCase))
        {
            var failure = await cudaRuntime.PrepareAsync(cancellationToken);
            if (failure is not null)
            {
                SetCpuFactory(failure);
                return;
            }

            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cuda, RuntimeLibrary.Cpu];
            WhisperFactory cudaFactory;
            try
            {
                cudaFactory = CreateFactory(useGpu: true);
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
            {
                logger.LogWarning(exception, "CUDA Whisper runtime initialization failed");
                SetCpuFactory("CUDA Whisper runtime initialization failed");
                return;
            }

            if (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Cuda)
            {
                factory = cudaFactory;
                cpuThreads = null;
                var gpuName = Nvml.GetDeviceName(0);
                backend = string.IsNullOrEmpty(gpuName) ? "CUDA 13" : $"CUDA 13 ({gpuName})";
                return;
            }

            cudaFactory.Dispose();
            SetCpuFactory($"CUDA runtime was not loaded (loaded: {RuntimeOptions.LoadedLibrary})");
            return;
        }

        RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu];
        var log = new StringBuilder();
        using var logRegistration = LogProvider.AddLogger((_, message) =>
        {
            lock (log)
            {
                log.Append(message);
            }
        });

        var deviceIndex = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            int start;
            lock (log)
            {
                start = log.Length;
            }

            var candidate = CreateFactory(useGpu: true, deviceIndex);
            if (RuntimeOptions.LoadedLibrary != RuntimeLibrary.Vulkan)
            {
                candidate.Dispose();
                SetCpuFactory("Vulkan runtime could not be loaded");
                return;
            }

            string message;
            lock (log)
            {
                message = log.ToString();
            }

            var selected = ChooseDevice(ParseDevices(message), settings.GpuName);
            if (selected is null)
            {
                candidate.Dispose();
                SetCpuFactory(string.IsNullOrWhiteSpace(settings.GpuName) ? "No suitable Vulkan GPU was found" : $"Vulkan GPU '{settings.GpuName}' was not found");
                return;
            }

            if (ParseActiveDevice(message[start..]) == selected.Index)
            {
                factory = candidate;
                backend = $"Vulkan ({selected.Name})";
                cpuThreads = null;
                return;
            }

            candidate.Dispose();
            deviceIndex = selected.Index;
        }

        SetCpuFactory("The selected Vulkan GPU could not be confirmed");
    }

    private void ValidateSettings()
    {
        if (settings.Backend is not null && (settings.Backend.Equals("Vulkan", StringComparison.OrdinalIgnoreCase) ||
            settings.Backend.Equals("Cpu", StringComparison.OrdinalIgnoreCase) ||
            settings.Backend.Equals("Cuda", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        throw new InvalidDataException("Whisper.Backend must be set to Vulkan, Cpu, or Cuda.");
    }

    private void SetCpuFactory(string reason)
    {
        RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];
        factory = CreateFactory(useGpu: false);
        SetCpuBackend(reason);
    }

    private static WhisperFactory CreateFactory(bool useGpu, int gpuDevice = 0) =>
        WhisperFactory.FromPath(PortablePaths.ModelPath, new WhisperFactoryOptions
        {
            UseGpu = useGpu,
            GpuDevice = gpuDevice,
            UseFlashAttention = false,
            UseDtwTimeStamps = true,
            HeadsPreset = WhisperAlignmentHeadsPreset.LargeV3Turbo
        });

    private void SetCpuBackend(string reason)
    {
        cpuThreads = settings.CpuThreads > 0 ? settings.CpuThreads : Environment.ProcessorCount;
        backend = $"CPU ({cpuThreads} threads)";
        logger.LogWarning("Whisper uses {Backend}: {Reason}", backend, reason);
    }

    private async Task<RecognitionResult> ProcessAsync(float[] samples, string language, bool includeWords, CancellationToken cancellationToken)
    {
        var durationSeconds = (double)samples.Length / SampleRate;
        var text = new StringBuilder();
        var timeline = new SegmentTimeline();
        string? detectedLanguage = null;
        var offsetSeconds = 0.0;
        do
        {
            var passEndSeconds = Math.Min(durationSeconds, offsetSeconds + PassWindowSeconds);
            var isFinalPass = passEndSeconds >= durationSeconds;
            var acceptLimitSeconds = isFinalPass ? double.MaxValue : passEndSeconds - PassCutMarginSeconds;
            var passStartSample = Math.Min((int)(offsetSeconds * SampleRate), samples.Length);
            var passEndSample = isFinalPass ? samples.Length : Math.Min((int)(passEndSeconds * SampleRate), samples.Length);
            var passSamples = samples.AsMemory(passStartSample, passEndSample - passStartSample);
            var passLanguage = language == "auto" && detectedLanguage is not null ? detectedLanguage : language;
            double? lastAcceptedEnd = null;
            double? firstRejectedStart = null;            await foreach (var segment in ProcessPassAsync(passSamples, passLanguage, cancellationToken))
            {
                var segmentEnd = offsetSeconds + segment.End.TotalSeconds;
                if (segmentEnd > acceptLimitSeconds)
                {
                    firstRejectedStart ??= offsetSeconds + segment.Start.TotalSeconds;
                    continue;
                }

                text.Append(segment.Text);
                detectedLanguage ??= segment.Language;
                lastAcceptedEnd = Math.Max(lastAcceptedEnd ?? 0, segmentEnd);
                var segmentText = Whitespace().Replace(segment.Text, " ").Trim();
                if (segmentText.Length > 0)
                {
                    timeline.Add(segmentText, offsetSeconds + segment.Start.TotalSeconds, segmentEnd, WordTimingBuilder.Build(segment, offsetSeconds));
                }
            }

            var nextOffsetSeconds = lastAcceptedEnd
                ?? (firstRejectedStart > offsetSeconds ? firstRejectedStart.Value : isFinalPass ? durationSeconds : acceptLimitSeconds);
            if (nextOffsetSeconds <= offsetSeconds)
            {
                nextOffsetSeconds = isFinalPass ? durationSeconds : acceptLimitSeconds;
            }

            if (isFinalPass && lastAcceptedEnd is null)
            {
                break;
            }

            offsetSeconds = nextOffsetSeconds;
        }
        while (durationSeconds - offsetSeconds >= ResumeToleranceSeconds);

        return new RecognitionResult(Whitespace().Replace(text.ToString(), " ").Trim(), detectedLanguage, timeline.Build(includeWords));
    }

    private async IAsyncEnumerable<SegmentData> ProcessPassAsync(ReadOnlyMemory<float> samples, string language, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var builder = factory!.CreateBuilder().WithTokenTimestamps().WithProbabilities();
        if (cpuThreads is { } threads)
        {
            builder = builder.WithThreads(threads);
        }

        if (language != "auto")
        {
            builder = builder.WithLanguage(language);
        }

        await using var processor = builder.Build();
        await foreach (var segment in processor.ProcessAsync(samples, cancellationToken))
        {
            yield return segment;
        }
    }

    private sealed record RecognitionResult(string Text, string? Language, IReadOnlyList<TranscriptionSegment> Segments);

    private string DetectRussianOrEnglish(float[] samples)
    {
        var builder = factory!.CreateBuilder();
        if (cpuThreads is { } threads)
        {
            builder = builder.WithThreads(threads);
        }

        using var processor = builder.Build();
        var (language, _) = processor.DetectLanguageWithProbability(samples, "ru", "en");
        return language == "ru" ? "ru" : "en";
    }

    public static string NormalizeLanguage(string language)
    {
        var normalized = language.Trim().ToLowerInvariant();
        return normalized is "auto" or "ru" or "en" ? normalized : throw new ArgumentException("Language must be 'auto', 'ru', or 'en'.");
    }

    private static IReadOnlyList<VulkanDevice> ParseDevices(string log)
    {
        var devices = new Dictionary<int, VulkanDevice>();
        foreach (Match match in DevicePattern().Matches(log))
        {
            var index = int.Parse(match.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture);
            devices[index] = new VulkanDevice(index, match.Groups["name"].Value, match.Groups["uma"].Value != "0", match.Groups["fp16"].Value != "0");
        }

        return devices.Values.OrderBy(device => device.Index).ToList();
    }

    private static VulkanDevice? ChooseDevice(IReadOnlyList<VulkanDevice> devices, string gpuName)
    {
        var match = string.IsNullOrWhiteSpace(gpuName)
            ? devices.FirstOrDefault(device => !device.IsIntegrated && device.SupportsFp16)
            : devices.FirstOrDefault(device => device.Name.Contains(gpuName.Trim(), StringComparison.OrdinalIgnoreCase));
        return match is null ? null : match;
    }

    private static int? ParseActiveDevice(string log)
    {
        var matches = ActiveDevicePattern().Matches(log);
        return matches.Count == 0 ? null : int.Parse(matches[^1].Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"ggml_vulkan:\s*(?<index>\d+)\s*=\s*(?<name>[^|\r\n]+?)(?:\s+\([^()|\r\n]*\))?\s*\|\s*uma:\s*(?<uma>\d+)(?:\s*\|[^|\r\n]*?)*?\s*\|\s*fp16:\s*(?<fp16>\d+)")]
    private static partial Regex DevicePattern();

    [GeneratedRegex(@"(?:using Vulkan(?<index>\d+) backend|Vulkan(?<index>\d+) total size)")]
    private static partial Regex ActiveDevicePattern();

    private sealed record VulkanDevice(int Index, string Name, bool IsIntegrated, bool SupportsFp16);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
