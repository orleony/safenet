using System.IO;
using Microsoft.Win32;

namespace SafeNet;

internal static class AppCatalog
{
    private sealed record Entry(string Name, string Executable, params string[] RelativePaths);

    private static readonly Entry[] CommonApps =
    [
        new("Claude", "Claude.exe", @"Anthropic\Claude\Claude.exe"),
        new("ChatGPT", "ChatGPT.exe", @"OpenAI\ChatGPT\ChatGPT.exe"),
        new("Codex", "Codex.exe", @"OpenAI\Codex\Codex.exe"),
        new("Cursor", "Cursor.exe", @"Programs\cursor\Cursor.exe", @"Cursor\Cursor.exe"),
        new("Discord", "Discord.exe", @"Discord\Discord.exe"),
        new("Google Chrome", "chrome.exe", @"Google\Chrome\Application\chrome.exe"),
        new("Microsoft Edge", "msedge.exe", @"Microsoft\Edge\Application\msedge.exe"),
        new("Mozilla Firefox", "firefox.exe", @"Mozilla Firefox\firefox.exe"),
        new("Telegram", "Telegram.exe", @"Telegram Desktop\Telegram.exe"),
        new("Visual Studio Code", "Code.exe", @"Programs\Microsoft VS Code\Code.exe", @"Microsoft VS Code\Code.exe")
    ];

    internal static string? KnownName(string path) => CommonApps.FirstOrDefault(app =>
        string.Equals(Path.GetFileName(path), app.Executable, StringComparison.OrdinalIgnoreCase))?.Name;

    internal static IEnumerable<(string Name, string Path)> Installed()
    {
        string[] roots = [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        foreach (var app in CommonApps)
        {
            string key = @"Software\Microsoft\Windows\CurrentVersion\App Paths\" + app.Executable;
            var registered = new[] { Registry.CurrentUser, Registry.LocalMachine }
                .SelectMany(hive => ReadRegisteredPath(hive, key));
            var conventional = roots.Where(root => root.Length > 0)
                .SelectMany(root => app.RelativePaths.Select(relative => Path.Combine(root, relative)));
            foreach (string path in registered.Concat(conventional).Distinct(StringComparer.OrdinalIgnoreCase))
                if (Path.IsPathFullyQualified(path) && File.Exists(path) &&
                    Path.GetFileName(path).Equals(app.Executable, StringComparison.OrdinalIgnoreCase))
                    yield return (app.Name, path);
        }
    }

    private static string[] ReadRegisteredPath(RegistryKey hive, string path)
    {
        try
        {
            using var key = hive.OpenSubKey(path);
            if (key?.GetValue(null) is string value)
                return [value.Trim().Trim('"')];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Access to an App Paths entry is optional.
        }
        return [];
    }
}
