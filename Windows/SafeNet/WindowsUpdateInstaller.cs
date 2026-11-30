using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace SafeNet;

internal static partial class WindowsUpdates
{
    private const string ApplySwitch = "--apply-update";
    private const string ReadySwitch = "--update-ready";
    private const string HelperReady = "installer.ready";
    private const string ApplicationReady = "application.ready";
    private const string OutcomeFile = "outcome.txt";
    private const string GuiExecutable = "SafeNet.exe";
    private static readonly string[] GuiFiles = ["SafeNet.dll", "SafeNet.deps.json", "SafeNet.runtimeconfig.json", GuiExecutable];
    private static readonly string[] CliFiles = ["safenet-cli.dll", "safenet-cli.deps.json", "safenet-cli.runtimeconfig.json", "safenet-cli.exe"];
    private static readonly string[] PackageFiles = [.. CliFiles, .. GuiFiles];
    private static readonly HashSet<string> FileNames = new(PackageFiles, StringComparer.OrdinalIgnoreCase);

    internal static void StartInstaller(string stage)
    {
        if (ReadConfiguration() is null || !TryGetStage(stage, out stage))
            throw new InvalidOperationException("Обновление Windows не подготовлено.");

        var install = DirectoryPath(AppContext.BaseDirectory);
        var app = Path.Combine(install, GuiExecutable);
        if (!SamePath(Environment.ProcessPath, app))
            throw new InvalidOperationException("Установка обновлений работает с распакованной сборкой SafeNet.exe.");
        EnsureNoLinks(app);

        var runner = Path.Combine(stage, "runner");
        EnsureNoLinks(runner);
        Directory.CreateDirectory(runner);
        foreach (var name in GuiFiles)
        {
            var from = Path.Combine(install, name);
            var to = Path.Combine(runner, name);
            EnsureNoLinks(from);
            EnsureNoLinks(to);
            File.Copy(from, to);
        }

        using var parent = Process.GetCurrentProcess();
        using var helper = StartProcess(Path.Combine(runner, GuiExecutable), ApplySwitch, stage,
            parent.Id.ToString(CultureInfo.InvariantCulture), parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), install);
        if (!WaitForMarker(Path.Combine(stage, HelperReady), helper, TimeSpan.FromSeconds(8)))
        {
            StopProcess(helper);
            throw new IOException("Помощник обновления не подтвердил запуск.");
        }
    }

    internal static bool TryRunInstaller(string[] args)
    {
        if (args.Length == 0 || args[0] != ApplySwitch)
            return false;

        string? validated = null;
        try
        {
            if (args is not [_, var requestedStage, var pidText, var startText, var installText]
                || !TryGetStage(requestedStage, out var stage) || ReadConfiguration() is not { } config
                || !int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid < 2
                || !long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || !SamePath(Environment.ProcessPath, Path.Combine(stage, "runner", GuiExecutable)))
            {
                return true;
            }

            validated = stage;
            var install = DirectoryPath(installText);
            EnsureNoLinks(install);
            var app = Path.Combine(install, GuiExecutable);
            EnsureNoLinks(app);
            using var parent = Process.GetProcessById(pid);
            // Keep an open handle through validation and the wait, so the PID cannot be recycled.
            _ = parent.Handle;
            if (parent.StartTime.ToUniversalTime().Ticks != ticks || !SamePath(parent.MainModule?.FileName, app))
                return true;

            using var mutex = OpenInstallMutex(install);
            bool owns = WaitForMutex(mutex);
            if (!owns)
                return true;

            try
            {
                var release = ReadStagedRelease(stage, config.Key);
                CreateMarker(Path.Combine(stage, HelperReady));
                if (!parent.WaitForExit(45000))
                    throw new IOException("Предыдущий SafeNet не завершился.");

                ApplyUpdate(stage, install, release);
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                                      or ArgumentException or InvalidOperationException or Win32Exception
                                      or System.Text.Json.JsonException)
        {
            if (validated is not null)
                WriteOutcome(validated, "Не удалось установить обновление.");
        }

        return true;
    }

    internal static bool IsInstallInProgress(string[] args)
    {
        if (GetReadyStage(args) is not null || ReadConfiguration() is null)
            return false;

        using var mutex = OpenInstallMutex(DirectoryPath(AppContext.BaseDirectory));
        if (!WaitForMutex(mutex))
            return true;
        mutex.ReleaseMutex();
        return false;
    }

    internal static void SignalReady(string[] args)
    {
        if (GetReadyStage(args) is not { } stage)
            return;
        try
        {
            CreateMarker(Path.Combine(stage, ApplicationReady));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The helper will roll back if the application cannot record successful initialization.
        }
    }

    private static string? GetReadyStage(string[] args)
    {
        try
        {
            return args is [ReadySwitch, var path] && TryGetStage(path, out var stage)
                && File.Exists(Path.Combine(stage, HelperReady)) ? stage : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static WindowsRelease ReadStagedRelease(string stage, string key)
    {
        var manifest = ReadStagedBytes(Path.Combine(stage, ManifestFile), MaxManifestBytes);
        var signature = ReadStagedBytes(Path.Combine(stage, SignatureFile), MaxSignatureBytes);
        var release = VerifyManifest(manifest, Encoding.ASCII.GetString(signature), key);
        if (ParseVersion(release.Version) <= CurrentVersion)
            throw new InvalidDataException("Обновление должно быть новее установленной версии.");
        return release;
    }

    private static byte[] ReadStagedBytes(string path, int maxSize)
    {
        EnsureNoLinks(path);
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 || file.Length > maxSize)
            throw new InvalidDataException("Манифест или подпись обновления имеют неверный размер.");

        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static void ApplyUpdate(string stage, string install, WindowsRelease release)
    {
        var working = Path.Combine(install, ".safenet-update-" + Path.GetFileName(stage));
        EnsureNoLinks(working);
        if (Directory.Exists(working) || File.Exists(working))
            throw new IOException("Уже существует рабочая папка этого обновления.");

        var incoming = Path.Combine(working, "incoming");
        var backup = Path.Combine(working, "backup");
        Directory.CreateDirectory(incoming);
        Directory.CreateDirectory(backup);
        var replaced = new List<string>();
        Process? child = null;
        bool clean = false;
        try
        {
            var archive = Path.Combine(stage, ArchiveFile);
            EnsureNoLinks(archive);
            using (var source = File.OpenRead(archive))
            {
                VerifyArchiveHash(source, release);
                ExtractPackage(source, incoming);
            }
            var identity = AssemblyName.GetAssemblyName(Path.Combine(incoming, "SafeNet.dll"));
            if (identity.Name != "SafeNet" || identity.Version != ParseVersion(release.Version))
                throw new InvalidDataException("Версия программы в архиве не соответствует манифесту.");

            var files = PackageFiles.Where(name => File.Exists(Path.Combine(incoming, name))).ToArray();
            if (CliFiles.Any(name => File.Exists(Path.Combine(install, name))) && !CliFiles.All(files.Contains))
                throw new InvalidDataException("В архиве обновления отсутствует установленный CLI.");

            foreach (string name in files)
            {
                var installed = Path.Combine(install, name);
                EnsureNoLinks(installed);
                if (File.Exists(installed))
                    File.Copy(installed, Path.Combine(backup, name));
                else if (Directory.Exists(installed))
                    throw new IOException("Путь файла обновления занят папкой.");
            }

            // The executable moves last. All replacements and backups are on its volume.
            foreach (string name in files)
            {
                File.Move(Path.Combine(incoming, name), Path.Combine(install, name), overwrite: true);
                replaced.Add(name);
            }

            child = StartProcess(Path.Combine(install, GuiExecutable), ReadySwitch, stage);
            if (!WaitForMarker(Path.Combine(stage, ApplicationReady), child, TimeSpan.FromSeconds(45)))
                throw new IOException("Новая версия не подтвердила запуск.");

            WriteOutcome(stage, $"Установлена версия {release.Version}.");
            clean = true;
        }
        catch
        {
            if (child is not null)
                StopProcess(child);

            for (var index = replaced.Count - 1; index >= 0; index--)
            {
                var name = replaced[index];
                var original = Path.Combine(backup, name);
                var target = Path.Combine(install, name);
                EnsureNoLinks(target);
                EnsureNoLinks(original);
                if (File.Exists(original))
                    File.Move(original, target, overwrite: true);
                else
                    File.Delete(target); // A newly installed, allow-listed file that did not exist before.
            }

            clean = true;
            // Keep the ready argument to let the previous version launch while this helper owns the mutex.
            using var previous = StartProcess(Path.Combine(install, GuiExecutable), ReadySwitch, stage);
            throw;
        }
        finally
        {
            child?.Dispose();
            if (clean)
            {
                DeleteNamedFiles(incoming, PackageFiles);
                DeleteNamedFiles(backup, PackageFiles);
                DeleteEmptyDirectory(working);
            }
        }
    }

    internal static void ExtractPackage(Stream input, string output)
    {
        EnsureNoLinks(output);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName is "SafeNet/" or "SafeNet-Windows/")
                continue;

            var name = entry.FullName;
            if (name.StartsWith("SafeNet/", StringComparison.Ordinal))
                name = name["SafeNet/".Length..];
            else if (name.StartsWith("SafeNet-Windows/", StringComparison.Ordinal))
                name = name["SafeNet-Windows/".Length..];

            if (!FileNames.Contains(name) || !found.Add(name) || entry.Length <= 0 || entry.Length > MaxArchiveBytes - total)
                throw new InvalidDataException("Архив Windows содержит неожиданные, повторяющиеся или слишком большие файлы.");

            total += entry.Length;
            var canonical = PackageFiles.First(item => item.Equals(name, StringComparison.OrdinalIgnoreCase));
            var path = Path.Combine(output, canonical);
            EnsureNoLinks(path);
            using var source = entry.Open();
            using var dest = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            CopyBoundedAsync(source, dest, entry.Length, CancellationToken.None).GetAwaiter().GetResult();
            if (dest.Length != entry.Length)
                throw new InvalidDataException("Архив обновления повреждён.");
        }

        if (!GuiFiles.All(found.Contains) || (CliFiles.Any(found.Contains) && !CliFiles.All(found.Contains)))
            throw new InvalidDataException("Архив обновления неполный.");
    }

    private static Process StartProcess(string executable, params string[] arguments)
    {
        EnsureNoLinks(executable);
        var launch = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in arguments)
            launch.ArgumentList.Add(argument);
        return Process.Start(launch) ?? throw new IOException("Не удалось запустить SafeNet.");
    }

    private static bool WaitForMarker(string path, Process process, TimeSpan delay)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < delay)
        {
            if (File.Exists(path))
                return true;
            if (process.WaitForExit(50))
                break;
        }

        return File.Exists(path);
    }

    private static void StopProcess(Process process)
    {
        if (process.HasExited)
            return;

        try
        {
            process.Kill();
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return;
        }

        if (!process.WaitForExit(5000))
            throw new IOException("Не удалось закрыть запущенный процесс обновления.");
    }

    private static void CreateMarker(string path)
    {
        EnsureNoLinks(path);
        using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    private static Mutex OpenInstallMutex(string install)
    {
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install.ToUpperInvariant())))[..24];
        return new Mutex(false, @"Local\SafeNet.WindowsUpdate." + suffix);
    }

    private static bool WaitForMutex(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static bool TryGetStage(string path, out string stage)
    {
        stage = DirectoryPath(path);
        var root = StageRoot();
        if (!Guid.TryParseExact(Path.GetFileName(stage), "N", out _)
            || !SamePath(Path.GetDirectoryName(stage), root) || !Directory.Exists(stage))
        {
            return false;
        }

        EnsureNoLinks(stage);
        return true;
    }

    private static string StageRoot() =>
        DirectoryPath(Path.Combine(CommandPipe.DefaultDirectory, "updates", "windows"));

    private static string DirectoryPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string? first, string second) =>
        first is not null && string.Equals(DirectoryPath(first), DirectoryPath(second), StringComparison.OrdinalIgnoreCase);

    private static void EnsureNoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Обновление не может использовать путь через символическую ссылку.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void WriteOutcome(string stage, string message)
    {
        try
        {
            var path = Path.Combine(stage, OutcomeFile);
            EnsureNoLinks(path);
            File.WriteAllText(path, message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void DeleteStageFiles(string stage) =>
        DeleteNamedFiles(stage, [ManifestFile, SignatureFile, ArchiveFile]);

    private static void DeleteNamedFiles(string directory, IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            try
            {
                var path = Path.Combine(directory, name);
                EnsureNoLinks(path);
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        DeleteEmptyDirectory(directory);
    }

    private static void DeleteEmptyDirectory(string path)
    {
        try
        {
            EnsureNoLinks(path);
            Directory.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
