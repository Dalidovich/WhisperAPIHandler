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
    private readonly SemaphoreSlim gate = new(1, 1);
    private WhisperFactory? factory;
    private int? cpuThreads;
    private string backend = "unavailable";
    private int disposed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        RuntimeOptions.LibraryPath = PortablePaths.ExecutablePath;
        ValidateSettings();
        await EnsureModelAsync(cancellationToken);
        await LoadFactoryAsync(cancellationToken);
        logger.LogInformation("Whisper initialized on {Backend} using model {Model}", backend, PortablePaths.ModelPath);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(float[] samples, string? requestedLanguage, CancellationToken cancellationToken)
    {
        if (factory is null)
        {
            throw new InvalidOperationException("Whisper runtime is not initialized.");
        }

        var language = NormalizeLanguage(requestedLanguage ?? settings.Language);
        logger.LogInformation("Transcription started: requestedLanguage={RequestedLanguage}, effectiveLanguage={Language}, samples={SampleCount}, durationSeconds={DurationSeconds:F2}, backend={Backend}", requestedLanguage, language, samples.Length, (double)samples.Length / 16000, backend);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (text, detected) = await ProcessAsync(samples, language, cancellationToken);
            if (language == "auto" && text.Length > 0 && detected is not ("ru" or "en"))
            {
                language = DetectRussianOrEnglish(samples);
                (text, _) = await ProcessAsync(samples, language, cancellationToken);
            }

            var resultLanguage = language == "auto" ? detected ?? "unknown" : language;
            var result = new TranscriptionResponse(text, resultLanguage, (double)samples.Length / 16000, backend);
            logger.LogInformation("Transcription completed: language={Language}, detectedLanguage={DetectedLanguage}, textLength={TextLength}, text={Text}", resultLanguage, detected, text.Length, text);
            return result;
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
        gate.Dispose();
    }

    private async Task EnsureModelAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(PortablePaths.ModelPath))
        {
            return;
        }

        Directory.CreateDirectory(PortablePaths.ModelsDirectory);
        var partialPath = PortablePaths.ModelPath + ".download";
        try
        {
            using var response = await httpClientFactory.CreateClient("large-downloads").GetAsync(
                "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo.bin",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                await input.CopyToAsync(output, cancellationToken);
            }

            File.Move(partialPath, PortablePaths.ModelPath, overwrite: true);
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
            factory = WhisperFactory.FromPath(PortablePaths.ModelPath, new WhisperFactoryOptions { UseGpu = false });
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

            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cuda12, RuntimeLibrary.Cpu];
            WhisperFactory cudaFactory;
            try
            {
                cudaFactory = WhisperFactory.FromPath(PortablePaths.ModelPath, new WhisperFactoryOptions { UseGpu = true, UseFlashAttention = true });
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
            {
                logger.LogWarning(exception, "CUDA Whisper runtime initialization failed");
                SetCpuFactory("CUDA Whisper runtime initialization failed");
                return;
            }

            if (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Cuda12)
            {
                factory = cudaFactory;
                cpuThreads = null;
                backend = "CUDA 12";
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

            var candidate = WhisperFactory.FromPath(PortablePaths.ModelPath, new WhisperFactoryOptions { UseGpu = true, GpuDevice = deviceIndex });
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
        factory = WhisperFactory.FromPath(PortablePaths.ModelPath, new WhisperFactoryOptions { UseGpu = false });
        SetCpuBackend(reason);
    }

    private void SetCpuBackend(string reason)
    {
        cpuThreads = settings.CpuThreads > 0 ? settings.CpuThreads : Environment.ProcessorCount;
        backend = $"CPU ({cpuThreads} threads)";
        logger.LogWarning("Whisper uses {Backend}: {Reason}", backend, reason);
    }

    private async Task<(string Text, string? Language)> ProcessAsync(float[] samples, string language, CancellationToken cancellationToken)
    {
        var builder = factory!.CreateBuilder();
        if (cpuThreads is { } threads)
        {
            builder = builder.WithThreads(threads);
        }

        if (language != "auto")
        {
            builder = builder.WithLanguage(language);
        }

        await using var processor = builder.Build();
        var text = new StringBuilder();
        string? detectedLanguage = null;
        await foreach (var segment in processor.ProcessAsync(samples, cancellationToken))
        {
            text.Append(segment.Text);
            detectedLanguage ??= segment.Language;
        }

        return (Whitespace().Replace(text.ToString(), " ").Trim(), detectedLanguage);
    }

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

    private static string NormalizeLanguage(string language)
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

    [GeneratedRegex(@"ggml_vulkan:\s*(?<index>\d+)\s*=\s*(?<name>[^|\r\n]+?)(?:\s+\([^()|\r\n]*\))?\s*\|\s*uma:\s*(?<uma>\d+)\s*\|\s*fp16:\s*(?<fp16>\d+)")]
    private static partial Regex DevicePattern();

    [GeneratedRegex(@"(?:using Vulkan(?<index>\d+) backend|Vulkan(?<index>\d+) total size)")]
    private static partial Regex ActiveDevicePattern();

    private sealed record VulkanDevice(int Index, string Name, bool IsIntegrated, bool SupportsFp16);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
