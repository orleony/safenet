using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace SafeNet;

internal sealed record RunningApplication(string Name, string Path, bool HasWindow, int ProcessCount)
{
    public string Group => HasWindow ? "Приложения" : "Фоновые процессы";
    public string AccessibleName => $"{Name} · {Path}";
}

internal static class AppCatalog
{
    private static readonly Dictionary<string, string> KnownApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Claude.exe"] = "Claude",
        ["ChatGPT.exe"] = "ChatGPT",
        ["Codex.exe"] = "Codex",
        ["Cursor.exe"] = "Cursor",
        ["Discord.exe"] = "Discord",
        ["chrome.exe"] = "Google Chrome",
        ["msedge.exe"] = "Microsoft Edge",
        ["firefox.exe"] = "Mozilla Firefox",
        ["Telegram.exe"] = "Telegram",
        ["Code.exe"] = "Visual Studio Code"
    };

    internal static RunningApplication[] Running() =>
    [
        .. ProtectionNative.ListOwnApplications()
            .Where(item => item.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => new RunningApplication(DisplayName(group.Key), group.Key,
                group.Any(item => HasMainWindow(item.Pid)), group.Count()))
            .OrderByDescending(app => app.HasWindow)
            .ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.Path, StringComparer.OrdinalIgnoreCase)
    ];

    internal static string DisplayName(string path) =>
        KnownApps.GetValueOrDefault(Path.GetFileName(path)) ?? Path.GetFileNameWithoutExtension(path);

    internal static string? SelectablePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            string fullPath = Path.GetFullPath(path);
            return new ProtectionNative(0).IsSafePath(fullPath) ? fullPath : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HasMainWindow(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.MainWindowHandle != nint.Zero;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The process may exit after we take the snapshot.
            return false;
        }
    }
}
