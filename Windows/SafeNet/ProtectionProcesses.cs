using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SafeNet;

internal sealed record ProcessProtectionResult(int Matched = 0, int Frozen = 0, int Closed = 0,
    bool Closing = false, string? Error = null);

internal interface IProtectionProcesses : IDisposable
{
    ProcessProtectionResult Freeze(string path);
    ProcessProtectionResult Release(string path);
    ProcessProtectionResult Close(string path, int gracefulSeconds);
    ProcessProtectionResult CloseStatus(string path);
}

/// <summary>The watchdog owns every thread handle it suspended. Closing the parent pipe releases them.</summary>
internal sealed class ProtectionProcesses : IProtectionProcesses
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private Process? worker;
    private bool pipeClosed;
    private bool recoveryLost;

    public ProcessProtectionResult Freeze(string path) => Send(new Command("freeze", path));
    public ProcessProtectionResult Release(string path) =>
        worker is null && !recoveryLost ? new() : Send(new Command("release", path), false);
    public ProcessProtectionResult Close(string path, int gracefulSeconds) => Send(new Command("close", path, gracefulSeconds));
    public ProcessProtectionResult CloseStatus(string path) => Send(new Command("status", path), false);

    private ProcessProtectionResult Send(Command command, bool start = true)
    {
        try
        {
            if (recoveryLost)
                return new(Error: "Процесс восстановления SafeNet завершился неожиданно");
            if (worker?.HasExited == true)
            {
                worker.Dispose();
                worker = null;
                recoveryLost = !pipeClosed;
                pipeClosed = false;
                if (recoveryLost)
                    return new(Error: "Процесс восстановления SafeNet завершился неожиданно");
                if (command.Operation == "release")
                    return new();
            }
            if (pipeClosed)
                return new(Error: "Процесс восстановления SafeNet освобождает приложения");
            if (worker is null && (!start || !Start()))
                return new(Error: "Процесс восстановления SafeNet недоступен");

            worker!.StandardInput.WriteLine(JsonSerializer.Serialize(command));
            worker.StandardInput.Flush();
            var line = worker.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            if (line is not null && JsonSerializer.Deserialize<ProcessProtectionResult>(line) is { } result)
                return result;
            StopInput();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException
            or System.ComponentModel.Win32Exception or JsonException)
        {
            StopInput();
        }
        return new(Error: "Процесс восстановления SafeNet не ответил");
    }

    private bool Start()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
            return false;

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8
        };
        info.ArgumentList.Add("--protection-watchdog");
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        worker = Process.Start(info);
        return worker is not null;
    }

    private void StopInput()
    {
        if (worker is null || pipeClosed)
            return;

        pipeClosed = true;
        try { worker.StandardInput.Close(); }
        catch (IOException) { }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        StopInput();
        if (worker is not null)
        {
            worker.WaitForExit(2000);
            worker.Dispose();
            worker = null;
        }
    }

    internal static bool TryRunWatchdog(string[] args)
    {
        if (args.Length == 0 || args[0] != "--protection-watchdog")
            return false;

        if (!OperatingSystem.IsWindows() || args.Length != 2 ||
            !uint.TryParse(args[1], out uint parentPid) ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected)
            return true;

        try
        {
            var native = new ProtectionNative(parentPid);
            if (native.IsCompanionParent())
                RunWorkerAsync(native).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The parent pipe or user session disappeared.
        }
        return true;
    }

    private static async Task RunWorkerAsync(ProtectionNative native)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };
        using var protection = new Watchdog(native);
        var pendingRead = Task.Run(input.ReadLine);
        while (true)
        {
            if (protection.HasPendingClose)
            {
                await Task.WhenAny(pendingRead, Task.Delay(125)).ConfigureAwait(false);
                if (!pendingRead.IsCompleted)
                {
                    protection.AdvanceClosing();
                    continue;
                }
            }

            var line = await pendingRead.ConfigureAwait(false);
            if (line is null)
                return;

            ProcessProtectionResult result;
            try
            {
                var command = JsonSerializer.Deserialize<Command>(line);
                result = command is null ? new(Error: "Пустая команда защиты") : protection.Apply(command);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                result = new(Error: "Windows не выполнила операцию защиты");
            }
            await output.WriteLineAsync(JsonSerializer.Serialize(result)).ConfigureAwait(false);
            pendingRead = Task.Run(input.ReadLine);
        }
    }

    private sealed record Command(string Operation, string Path, int GracefulSeconds = 0);

    private sealed class Watchdog(ProtectionNative native) : IDisposable
    {
        private const long CloseScanInterval = 350;
        private readonly Dictionary<ProtectionNative.Identity, FrozenProcess> frozen = [];
        private readonly Dictionary<string, CloseBatch> closing = new(StringComparer.OrdinalIgnoreCase);
        internal bool HasPendingClose => closing.Values.Any(batch => batch.Items.Count != 0);

        internal ProcessProtectionResult Apply(Command command)
        {
            if (command.Operation is "freeze" or "close" && !native.IsSafePath(command.Path))
                return new(Error: "Системный процесс или SafeNet нельзя выбрать для защиты");
            if (command.Operation != "release")
                AdvanceClosing();
            PruneExited();
            return command.Operation switch
            {
                "freeze" => Freeze(command.Path),
                "release" => Release(command.Path),
                "close" => Close(command.Path, Math.Clamp(command.GracefulSeconds, 0, 120)),
                "status" => ReadCloseStatus(command.Path),
                _ => new(Error: "Неизвестная команда защиты")
            };
        }

        private ProcessProtectionResult Freeze(string path)
        {
            var known = frozen.Values.Where(state => state.Paths.Contains(path)).Select(state => state.Target);
            if (native.FindTargets(path, out bool inaccessible, known) is not { } candidates)
                return new(Error: "Не удалось получить список процессов Windows");

            foreach (var candidate in candidates)
            {
                if (IsClosing(candidate.Id))
                {
                    candidate.Dispose();
                    continue;
                }
                if (!frozen.TryGetValue(candidate.Id, out var state))
                {
                    state = new FrozenProcess(candidate);
                    frozen.Add(candidate.Id, state);
                }
                else
                {
                    candidate.Dispose();
                }
                state.Paths.Add(path);
            }

            var managed = frozen.Values.Where(state => state.Paths.Contains(path)).ToArray();
            if (managed.Length == 0)
                return new(Error: inaccessible ? "Windows не предоставила доступ к выбранному процессу" : null);

            // One system thread snapshot per pass for all children of the selected application.
            var owners = managed.Select(state => state.Target.Id.Pid).ToHashSet();
            if (ProtectionNative.ReadThreads(owners) is { } first)
                foreach (var state in managed)
                    ProtectionNative.SuspendNewThreads(state.Target, state.Threads, first.GetValueOrDefault(state.Target.Id.Pid) ?? []);

            // A second pass catches threads started during the original suspension.
            var second = ProtectionNative.ReadThreads(owners);
            int count = 0;
            foreach (var state in managed)
            {
                if (second is not null &&
                    ProtectionNative.SuspendNewThreads(state.Target, state.Threads, second.GetValueOrDefault(state.Target.Id.Pid) ?? []) &&
                    state.Threads.Count > 0 && ProtectionNative.IsAlive(state.Target.Handle))
                {
                    count++;
                }
                else
                {
                    inaccessible |= ProtectionNative.IsAlive(state.Target.Handle);
                }
            }
            var running = managed.Count(state => ProtectionNative.IsAlive(state.Target.Handle));
            return new(running, count, Error: inaccessible ? "Часть выбранных процессов Windows не удалось заморозить" : null);
        }

        private ProcessProtectionResult Release(string path)
        {
            int closed = 0;
            if (closing.Remove(path, out var batch))
            {
                closed = batch.Closed;
                foreach (var target in batch.Items)
                {
                    if (!ProtectionNative.IsAlive(target.Handle))
                        closed++;
                    target.Dispose();
                }
            }

            int resumed = 0;
            bool failed = false;
            foreach (var item in frozen.ToArray())
            {
                var state = item.Value;
                if (!state.Paths.Contains(path))
                    continue;
                if (state.Paths.Count > 1)
                {
                    state.Paths.Remove(path);
                    continue;
                }

                if (!ProtectionNative.ReleaseThreads(state.Threads))
                {
                    failed = true;
                    continue;
                }
                resumed++;
                state.Target.Dispose();
                frozen.Remove(item.Key);
            }
            return new(Matched: resumed, Closed: closed,
                Error: failed ? "Часть процессов Windows пока не удалось возобновить" : null);
        }

        private ProcessProtectionResult Close(string path, int gracefulSeconds)
        {
            if (closing.TryGetValue(path, out var existing) && existing.Items.Count > 0)
                return ReadCloseStatus(path);
            var known = frozen.Values.Where(state => state.Paths.Contains(path)).Select(state => state.Target).ToArray();
            if (native.FindTargets(path, out bool inaccessible, known) is not { } candidates)
                return new(Error: "Не удалось получить список процессов Windows");

            foreach (var target in known)
            {
                // If a protected parent exited, keep the previously matched descendant in the batch.
                if (candidates.All(candidate => candidate.Id != target.Id))
                    candidates.Add(target);
            }

            long now = Environment.TickCount64;
            var batch = new CloseBatch
            {
                Failure = inaccessible,
                Deadline = now + gracefulSeconds * 1000L,
                NextScan = now + CloseScanInterval
            };
            AddCloseTargets(batch, candidates, now);
            closing[path] = batch;
            AdvanceClosing();
            return ReadCloseStatus(path);
        }

        private void AddCloseTargets(CloseBatch batch, List<ProtectionNative.Target> candidates, long now)
        {
            foreach (var candidate in candidates)
            {
                if (IsClosing(candidate.Id))
                {
                    candidate.Dispose();
                    continue;
                }
                if (frozen.TryGetValue(candidate.Id, out var state))
                {
                    if (!ProtectionNative.ReleaseThreads(state.Threads))
                    {
                        batch.Failure = true;
                        if (!ReferenceEquals(candidate, state.Target))
                            candidate.Dispose();
                        continue;
                    }
                    frozen.Remove(candidate.Id);
                    if (!ReferenceEquals(candidate, state.Target))
                        state.Target.Dispose();
                }

                if (!ProtectionNative.IsAlive(candidate.Handle))
                {
                    candidate.Dispose();
                    continue;
                }
                if (now < batch.Deadline)
                    ProtectionNative.RequestClose(candidate);
                batch.Items.Add(candidate);
            }
        }

        internal void AdvanceClosing()
        {
            long now = Environment.TickCount64;
            foreach (var (path, batch) in closing)
            {
                // Apps can launch new workers after handling WM_CLOSE or while relaunching.
                // Keep discovery bounded by the original close deadline and wait budget.
                if (batch.Items.Count > 0 && now < batch.Deadline + 3000 &&
                    (now >= batch.NextScan || batch.Items.All(target => !ProtectionNative.IsAlive(target.Handle))))
                {
                    batch.NextScan = now + CloseScanInterval;
                    if (native.FindTargets(path, out bool inaccessible, batch.Items) is { } candidates)
                    {
                        batch.Failure |= inaccessible;
                        AddCloseTargets(batch, candidates, now);
                    }
                    else
                        batch.Failure = true;
                }

                for (int i = batch.Items.Count - 1; i >= 0; i--)
                {
                    var target = batch.Items[i];
                    if (!ProtectionNative.IsAlive(target.Handle))
                    {
                        batch.Closed++;
                        target.Dispose();
                        batch.Items.RemoveAt(i);
                    }
                    else if (now >= batch.Deadline && batch.TerminateRequested.Add(target.Id))
                    {
                        if (ProtectionNative.ForceClose(target))
                            continue;
                        batch.Failure = true;
                        target.Dispose();
                        batch.Items.RemoveAt(i);
                    }
                    else if (now >= batch.Deadline + 3000)
                    {
                        batch.Failure = true;
                        target.Dispose();
                        batch.Items.RemoveAt(i);
                    }
                }
            }
        }

        private ProcessProtectionResult ReadCloseStatus(string path)
        {
            if (!closing.TryGetValue(path, out var batch))
                return new();
            if (batch.Items.Count > 0)
                return new(Matched: batch.Items.Count, Closed: batch.Closed, Closing: true);
            closing.Remove(path);
            return new(Closed: batch.Closed, Error: batch.Failure ? "Не все процессы удалось закрыть" : null);
        }

        private bool IsClosing(ProtectionNative.Identity id) => closing.Values.Any(batch =>
            batch.Items.Any(target => target.Id == id));

        private void PruneExited()
        {
            foreach (var item in frozen.Where(item => !ProtectionNative.IsAlive(item.Value.Target.Handle)).ToArray())
            {
                foreach (var thread in item.Value.Threads.Values)
                    thread.Dispose();
                item.Value.Target.Dispose();
                frozen.Remove(item.Key);
            }
        }

        public void Dispose()
        {
            foreach (var state in frozen.Values)
            {
                // Retrying also clears handles to threads that exited during the first pass.
                for (int pass = 0; pass < 3 && !ProtectionNative.ReleaseThreads(state.Threads); pass++)
                    Thread.Sleep(30);
                foreach (var thread in state.Threads.Values)
                    thread.Dispose();
                state.Target.Dispose();
            }
            foreach (var batch in closing.Values)
            foreach (var target in batch.Items)
                target.Dispose();
        }

        private sealed class FrozenProcess(ProtectionNative.Target target)
        {
            internal ProtectionNative.Target Target { get; } = target;
            internal Dictionary<uint, SafeWaitHandle> Threads { get; } = [];
            internal HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class CloseBatch
        {
            internal List<ProtectionNative.Target> Items { get; } = [];
            internal HashSet<ProtectionNative.Identity> TerminateRequested { get; } = [];
            internal long Deadline { get; init; }
            internal long NextScan { get; set; }
            internal int Closed { get; set; }
            internal bool Failure { get; set; }
        }
    }
}
