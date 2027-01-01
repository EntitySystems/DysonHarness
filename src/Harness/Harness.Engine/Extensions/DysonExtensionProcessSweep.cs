using System.ComponentModel;
using System.Diagnostics;

namespace DysonHarness;

/// <summary>
/// Startup backstop for extension processes left behind by a crashed Dyson (plan 558 §7). Kills a process
/// only when its main module path is readable and lies under the install root. Unlike
/// <c>DysonCliProxyHost.KillOrphanProcesses</c> it never falls back to matching the process name alone,
/// so a user's own <c>gortex</c> daemon or editor integration is never touched.
/// </summary>
public static class DysonExtensionProcessSweep
{
    /// <summary>Kills owned <c>gortex</c> processes (daemon and proxies) under <paramref name="installRoot"/>. Returns the kill count.</summary>
    public static int KillOwnedOrphans(string installRoot, string processName = "gortex")
    {
        var killed = 0;
        Process[] candidates;
        try
        {
            candidates = Process.GetProcessesByName(processName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException)
        {
            return 0;
        }

        foreach (var process in candidates)
        {
            using (process)
            {
                string? modulePath;
                try
                {
                    modulePath = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    continue; // unreadable → not provably ours → leave it alone
                }

                if (!IsOwnedBinary(modulePath, installRoot))
                    continue;

                try
                {
                    process.Kill(entireProcessTree: true);
                    killed++;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // exited meanwhile or access denied
                }
            }
        }

        return killed;
    }

    /// <summary>
    /// True only when <paramref name="modulePath"/> is strictly under <paramref name="installRoot"/>
    /// (case-insensitive on Windows and macOS). Null, empty or unresolvable paths fail closed.
    /// </summary>
    public static bool IsOwnedBinary(string? modulePath, string? installRoot)
    {
        if (string.IsNullOrWhiteSpace(modulePath) || string.IsNullOrWhiteSpace(installRoot))
            return false;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot)) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(modulePath);
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return path.StartsWith(root, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
