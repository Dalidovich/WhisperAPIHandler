using System.Runtime.InteropServices;
using System.Text;

namespace WhisperAPIHandler.Api.Services;

internal static class Nvml
{
    private const int NameBufferSize = 64;
    private const int Success = 0;

    public static string? GetDeviceName(int deviceIndex)
    {
        try
        {
            if (Init() != Success)
            {
                return null;
            }

            try
            {
                if (GetDeviceCount(out var count) != Success || count == 0)
                {
                    return null;
                }

                if ((uint)deviceIndex >= count)
                {
                    return null;
                }

                if (GetHandleByIndex((uint)deviceIndex, out var handle) != Success)
                {
                    return null;
                }

                var buffer = new StringBuilder(NameBufferSize);
                if (GetName(handle, buffer, NameBufferSize) != Success)
                {
                    return null;
                }

                var name = buffer.ToString().Trim();
                return name.Length == 0 ? null : name;
            }
            finally
            {
                Shutdown();
            }
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    private static extern int Init();

    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")]
    private static extern int Shutdown();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCount_v2")]
    private static extern int GetDeviceCount(out uint count);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int GetHandleByIndex(uint index, out IntPtr handle);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetName", CharSet = CharSet.Ansi)]
    private static extern int GetName(IntPtr handle, StringBuilder name, int length);
}
