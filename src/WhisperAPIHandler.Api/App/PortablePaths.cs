namespace WhisperAPIHandler.Api.App;

public static class PortablePaths
{
    public static string Root { get; } = ResolveRoot();
    public static string ExecutablePath { get; } = ResolveExecutablePath();
    public static string ModelsDirectory => Path.Combine(Root, "models");
    public static string ModelPath => Path.Combine(ModelsDirectory, "ggml-large-v3-turbo.bin");
    public static string VadModelPath => Path.Combine(ModelsDirectory, "ggml-silero-v6.2.0.bin");
    public static string CudaDirectory => Path.Combine(Root, "runtime", "cuda");

    private static string ResolveRoot()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(Path.GetFullPath(processPath)) ?? Directory.GetCurrentDirectory();
        }

        var assemblyPath = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        if (!string.IsNullOrWhiteSpace(assemblyPath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) ?? Directory.GetCurrentDirectory();
        }

        return Directory.GetCurrentDirectory();
    }

    private static string ResolveExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(processPath);
        }

        var assemblyPath = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        return !string.IsNullOrWhiteSpace(assemblyPath)
            ? Path.GetFullPath(assemblyPath)
            : Path.Combine(Root, "WhisperAPIHandler.Api");
    }
}
