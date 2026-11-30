using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace SafeNet;

internal sealed class JournalStore
{
    private const int Limit = 1000;
    private readonly string path;
    private readonly List<ProtectionJournalRow> rows = [];

    internal JournalStore(string directory)
    {
        path = Path.Combine(directory, "events.jsonl");
        try
        {
            if (!File.Exists(path))
                return;
            foreach (var line in File.ReadLines(path).TakeLast(Limit))
            {
                try
                {
                    if (JsonSerializer.Deserialize<ProtectionJournalRow>(line) is { } entry)
                        rows.Add(entry);
                }
                catch (JsonException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal IReadOnlyList<ProtectionJournalRow> Rows => rows;

    internal void Append(ProtectionJournalRow entry)
    {
        rows.Add(entry);
        if (rows.Count > Limit)
            rows.RemoveAt(0);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
            if (new FileInfo(path).Length > 1_000_000)
            {
                string temporary = path + ".tmp";
                File.WriteAllLines(temporary, rows.Select(row => JsonSerializer.Serialize(row)));
                File.Move(temporary, path, overwrite: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal string? Clear()
    {
        try
        {
            File.Delete(path);
            rows.Clear();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "Не удалось очистить журнал. Проверьте доступ к папке SafeNet.";
        }
    }
}

internal static class WindowsAutostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "SafeNet";

    internal static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return Command is { } command
                    && string.Equals(key?.GetValue(Name) as string, command, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException) { return false; }
        }
    }

    internal static string? Set(bool enabled)
    {
        if (Command is not string command)
            return "Автозапуск доступен из установленной папки SafeNet.";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            if (enabled)
                key.SetValue(Name, command);
            else
                key.DeleteValue(Name, throwOnMissingValue: false);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "Windows не разрешила изменить автозапуск.";
        }
    }

    private static string? Command => Environment.ProcessPath is { } path
        && Path.GetFileName(path).Equals("SafeNet.exe", StringComparison.OrdinalIgnoreCase)
        ? $"\"{path}\" --background"
        : null;
}
