using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using WhisperAPIHandler.Api.App;

namespace WhisperAPIHandler.Api.Services;

public sealed class CudaRuntimeProvider(IHttpClientFactory httpClientFactory, ILogger<CudaRuntimeProvider> logger)
{
    private const string RedistBaseUrl = "https://developer.download.nvidia.com/compute/cuda/redist/";
    private const string RedistManifest = "redistrib_13.5.1.json";
    private const string Platform = "windows-x86_64";
    private const string CacheMaxBytes = "4294967296";
    private static readonly string[] RequiredFiles = ["cudart64_13.dll", "cublas64_13.dll", "cublasLt64_13.dll"];
    private static readonly List<nint> LoadedHandles = [];

    public async Task<string?> PrepareAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "CUDA is supported only on Windows.";
        }

        if (!NativeLibrary.TryLoad("nvcuda.dll", out var driverHandle))
        {
            return "The NVIDIA CUDA driver is not available.";
        }

        NativeLibrary.Free(driverHandle);
        try
        {
            await EnsureLibrariesAsync(cancellationToken);
            Directory.CreateDirectory(Path.Combine(PortablePaths.CudaDirectory, "cache"));
            Environment.SetEnvironmentVariable("CUDA_CACHE_PATH", Path.Combine(PortablePaths.CudaDirectory, "cache"));
            Environment.SetEnvironmentVariable("CUDA_CACHE_MAXSIZE", CacheMaxBytes);
            if (!NativeMethods.SetDllDirectory(PortablePaths.CudaDirectory))
            {
                return "The CUDA library directory could not be activated.";
            }

            foreach (var library in RequiredFiles)
            {
                if (!NativeLibrary.TryLoad(Path.Combine(PortablePaths.CudaDirectory, library), out var handle))
                {
                    return $"The CUDA library {library} could not be loaded.";
                }

                LoadedHandles.Add(handle);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            CleanUpArtifacts();
            logger.LogWarning(exception, "CUDA runtime libraries could not be prepared");
            return "CUDA runtime libraries could not be prepared.";
        }
    }

    private async Task EnsureLibrariesAsync(CancellationToken cancellationToken)
    {
        var missing = RequiredFiles.Where(file => !File.Exists(Path.Combine(PortablePaths.CudaDirectory, file))).ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        Directory.CreateDirectory(PortablePaths.CudaDirectory);
        var client = httpClientFactory.CreateClient("large-downloads");
        using var manifestResponse = await client.GetAsync(RedistBaseUrl + RedistManifest, cancellationToken);
        manifestResponse.EnsureSuccessStatusCode();
        await using var manifestStream = await manifestResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: cancellationToken);
        var packages = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["cuda_cudart"] = ["cudart64_13.dll"],
            ["libcublas"] = ["cublas64_13.dll", "cublasLt64_13.dll"]
        };

        foreach (var package in packages)
        {
            if (!package.Value.Any(file => missing.Contains(file, StringComparer.OrdinalIgnoreCase)))
            {
                continue;
            }

            await DownloadPackageAsync(client, manifest.RootElement, package.Key, package.Value, cancellationToken);
        }

        var stillMissing = RequiredFiles.Where(file => !File.Exists(Path.Combine(PortablePaths.CudaDirectory, file))).ToArray();
        if (stillMissing.Length > 0)
        {
            throw new InvalidDataException($"CUDA files are missing: {string.Join(", ", stillMissing)}");
        }
    }

    private async Task DownloadPackageAsync(HttpClient client, JsonElement manifest, string packageName, string[] expectedFiles, CancellationToken cancellationToken)
    {
        var entry = manifest.GetProperty(packageName).GetProperty(Platform);
        var relativePath = entry.GetProperty("relative_path").GetString() ?? throw new InvalidDataException($"Missing archive path for {packageName}.");
        var expectedHash = entry.GetProperty("sha256").GetString() ?? throw new InvalidDataException($"Missing archive checksum for {packageName}.");
        var archivePath = Path.Combine(PortablePaths.CudaDirectory, Path.GetFileName(relativePath));
        var partialPath = archivePath + ".part";

        using var response = await client.GetAsync(RedistBaseUrl + relativePath, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using (var output = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            var actualHash = Convert.ToHexString(hash.GetHashAndReset());
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Checksum mismatch for {Path.GetFileName(archivePath)}.");
            }
        }

        File.Move(partialPath, archivePath, overwrite: true);
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var extractedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var archiveEntry in archive.Entries)
            {
                var fileName = Path.GetFileName(archiveEntry.FullName);
                if (expectedFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    var targetPath = Path.Combine(PortablePaths.CudaDirectory, fileName);
                    var targetPartialPath = targetPath + ".part";
                    await using (var source = archiveEntry.Open())
                    await using (var target = new FileStream(targetPartialPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                    {
                        await source.CopyToAsync(target, cancellationToken);
                    }

                    File.Move(targetPartialPath, targetPath, overwrite: true);
                    extractedFiles.Add(fileName);
                }
            }

            if (expectedFiles.Any(file => !extractedFiles.Contains(file)))
            {
                throw new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is missing required CUDA libraries.");
            }
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    private static void CleanUpArtifacts()
    {
        if (!Directory.Exists(PortablePaths.CudaDirectory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(PortablePaths.CudaDirectory)
                     .Where(path => path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetDllDirectory(string pathName);
    }
}
