using System.Security;
using Microsoft.Win32;

namespace ReelPlayer;

/// <summary>Detects whether an NVIDIA RTX card is installed (needed for RTX Video Super Resolution / HDR).</summary>
static class GpuInfo
{
    const string DisplayAdapters = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    static readonly Lazy<bool> s_hasRtx = new(Detect);

    public static bool HasNvidiaRtx => s_hasRtx.Value;

    static bool Detect()
    {
        try
        {
            using var adapters = Registry.LocalMachine.OpenSubKey(DisplayAdapters);
            if (adapters == null) return false;
            foreach (var name in adapters.GetSubKeyNames())
            {
                try
                {
                    using var key = adapters.OpenSubKey(name);
                    if (key?.GetValue("DriverDesc") is string desc
                        && desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                        && desc.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (SecurityException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (SecurityException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }
}
