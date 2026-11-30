using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SafeNet;

internal sealed class ProtectionNative
{
    private const uint Synchronize = 0x00100000;
    private const uint QueryProcess = 0x1000;
    private const uint TerminateAccess = 0x0001;
    private const uint SuspendResumeThread = 0x0002;
    private const uint QueryThread = 0x0800;
    private const uint WaitTimeout = 258;
    private const uint SnapshotProcesses = 0x00000002;
    private const uint SnapshotThreads = 0x00000004;

    private readonly SecurityIdentifier? user;
    private readonly uint session;
    private readonly uint parentPid;
    private readonly string executable = Environment.ProcessPath ?? "";
    private readonly string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    internal ProtectionNative(uint parentPid)
    {
        this.parentPid = parentPid;
        using var identity = WindowsIdentity.GetCurrent();
        user = identity.User;
        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out session))
            throw new InvalidOperationException("Windows did not identify the SafeNet session.");
    }

    internal bool IsCompanionParent()
    {
        var processes = ReadProcesses();
        if (processes is null || !processes.TryGetValue((uint)Environment.ProcessId, out var self) ||
            self.Parent != parentPid || user is null)
            return false;

        using var parent = OpenProcess(QueryProcess | Synchronize, false, parentPid);
        return IsOwnSession(parentPid) && IsAlive(parent) && SameUser(parent) &&
               string.Equals(ImagePath(parent), executable, StringComparison.OrdinalIgnoreCase);
    }

    internal bool IsSafePath(string path) =>
        Path.IsPathFullyQualified(path) &&
        !path.StartsWith(windows, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(path, executable, StringComparison.OrdinalIgnoreCase);

    internal List<Target>? FindTargets(string path, out bool inaccessible)
    {
        inaccessible = false;
        var snapshot = ReadProcesses();
        if (snapshot is null || user is null)
            return null;

        var byParent = snapshot.Values.ToLookup(process => process.Parent);
        var targets = new List<Target>();
        var filename = Path.GetFileName(path);
        foreach (var entry in snapshot.Values)
        {
            if (!string.Equals(entry.Name, filename, StringComparison.OrdinalIgnoreCase) || !IsOwnSession(entry.Pid) ||
                entry.Pid == parentPid || entry.Pid == Environment.ProcessId)
                continue;

            using var probe = OpenProcess(QueryProcess | Synchronize, false, entry.Pid);
            var image = ImagePath(probe);
            if (image is null)
            {
                inaccessible |= IsAlive(probe) || probe.IsInvalid;
                continue;
            }
            if (!string.Equals(image, path, StringComparison.OrdinalIgnoreCase))
                continue;

            var root = TryOpen(entry.Pid, image);
            if (root is null)
            {
                inaccessible |= IsAlive(probe);
                continue;
            }
            targets.Add(root);
        }

        // A child's creation time must be compatible with the retained parent handle.
        var visited = new HashSet<uint>(targets.Select(target => target.Id.Pid));
        for (int i = 0; i < targets.Count; i++)
        {
            var parent = targets[i];
            foreach (var child in byParent[parent.Id.Pid])
            {
                if (!visited.Add(child.Pid) || !IsOwnSession(child.Pid) ||
                    child.Pid == parentPid || child.Pid == Environment.ProcessId)
                    continue;

                var target = TryOpen(child.Pid);
                if (target is null)
                    continue;
                if (target.Id.Created < parent.Id.Created)
                    target.Dispose();
                else
                    targets.Add(target);
            }
        }
        return targets;
    }

    private Target? TryOpen(uint pid, string? expectedPath = null)
    {
        var handle = OpenProcess(QueryProcess | Synchronize, false, pid);
        var path = ImagePath(handle);
        if (path is not null && IsSafePath(path) &&
            (expectedPath is null || string.Equals(expectedPath, path, StringComparison.OrdinalIgnoreCase))
            && SameUser(handle) && IsAlive(handle)
            && GetProcessTimes(handle, out long created, out _, out _, out _))
        {
            return new Target(new Identity(pid, created), handle);
        }
        handle.Dispose();
        return null;
    }

    internal static bool SuspendNewThreads(Target target, Dictionary<uint, SafeWaitHandle> held, IReadOnlyList<uint> ids)
    {
        bool complete = true;
        if (!IsAlive(target.Handle))
            return true;

        // Reconcile threads that exited (their native IDs can later be reused).
        foreach (var stale in held.Where(item => !IsAlive(item.Value)).ToArray())
        {
            stale.Value.Dispose();
            held.Remove(stale.Key);
        }

        foreach (var threadId in ids)
        {
            if (held.ContainsKey(threadId))
                continue;

            var thread = OpenThread(SuspendResumeThread | QueryThread | Synchronize, false, threadId);
            if (thread.IsInvalid || GetProcessIdOfThread(thread) != target.Id.Pid || !IsAlive(target.Handle) ||
                SuspendThread(thread) == uint.MaxValue)
            {
                thread.Dispose();
                complete = false;
                continue;
            }
            held.Add(threadId, thread);
        }
        return (complete && ids.Count > 0) || !IsAlive(target.Handle);
    }

    internal static bool ReleaseThreads(Dictionary<uint, SafeWaitHandle> threads)
    {
        foreach (var item in threads.ToArray())
        {
            if (IsAlive(item.Value) && ResumeThread(item.Value) == uint.MaxValue && IsAlive(item.Value))
                continue;
            item.Value.Dispose();
            threads.Remove(item.Key);
        }
        return threads.Count == 0;
    }

    internal static void RequestClose(Target target)
    {
        if (!IsAlive(target.Handle))
            return;
        EnumWindows((window, data) =>
        {
            GetWindowThreadProcessId(window, out uint pid);
            if (pid == target.Id.Pid && IsAlive(target.Handle))
                _ = PostMessage(window, 0x0010, 0, 0); // WM_CLOSE
            return true;
        }, 0);
    }

    internal static bool ForceClose(Target target)
    {
        if (!IsAlive(target.Handle))
            return true;
        using var handle = OpenProcess(TerminateAccess | QueryProcess, false, target.Id.Pid);
        return !handle.IsInvalid &&
               GetProcessTimes(handle, out long born, out _, out _, out _) && born == target.Id.Created &&
               (TerminateProcess(handle, 1) || !IsAlive(target.Handle));
    }

    internal static bool IsAlive(SafeWaitHandle handle) => !handle.IsInvalid &&
        !handle.IsClosed && WaitForSingleObject(handle, 0) == WaitTimeout;

    private bool IsOwnSession(uint pid) => ProcessIdToSessionId(pid, out uint candidate) && candidate == session;

    private bool SameUser(SafeWaitHandle process)
    {
        if (process.IsInvalid || !OpenProcessToken(process, 0x0008, out var token)) // TOKEN_QUERY
            return false;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User is { } owner && user?.Equals(owner) == true;
    }

    private static string? ImagePath(SafeWaitHandle process)
    {
        if (process.IsInvalid)
            return null;
        var path = new StringBuilder(512);
        uint size = (uint)path.Capacity;
        if (QueryFullProcessImageName(process, 0, path, ref size))
            return path.ToString();
        if (Marshal.GetLastWin32Error() != 122) // ERROR_INSUFFICIENT_BUFFER
            return null;
        path.EnsureCapacity(32768);
        size = (uint)path.Capacity;
        return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
    }

    private static Dictionary<uint, ProcessEntry>? ReadProcesses()
    {
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid)
            return null;
        var current = new NativeProcess { Size = (uint)Marshal.SizeOf<NativeProcess>() };
        if (!Process32First(snapshot, ref current))
            return null;
        var result = new Dictionary<uint, ProcessEntry>();
        do
        {
            result[current.Pid] = new ProcessEntry(current.Pid, current.Parent, current.Name);
        } while (Process32Next(snapshot, ref current));
        return Marshal.GetLastWin32Error() == 18 ? result : null; // ERROR_NO_MORE_FILES
    }

    internal static Dictionary<uint, List<uint>>? ReadThreads(HashSet<uint> owners)
    {
        using var snapshot = CreateToolhelp32Snapshot(SnapshotThreads, 0);
        if (snapshot.IsInvalid)
            return null;
        var current = new NativeThread { Size = (uint)Marshal.SizeOf<NativeThread>() };
        if (!Thread32First(snapshot, ref current))
            return null;
        var result = new Dictionary<uint, List<uint>>();
        do
        {
            if (owners.Contains(current.Parent))
            {
                if (!result.TryGetValue(current.Parent, out var threads))
                {
                    threads = [];
                    result.Add(current.Parent, threads);
                }
                threads.Add(current.Id);
            }
            current.Size = (uint)Marshal.SizeOf<NativeThread>();
        } while (Thread32Next(snapshot, ref current));
        return Marshal.GetLastWin32Error() == 18 ? result : null;
    }

    internal readonly record struct Identity(uint Pid, long Created);

    internal sealed record Target(Identity Id, SafeWaitHandle Handle) : IDisposable
    {
        public void Dispose() => Handle.Dispose();
    }

    private sealed record ProcessEntry(uint Pid, uint Parent, string Name);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeProcess
    {
        internal uint Size, Usage, Pid;
        internal nuint Heap;
        internal uint Module, Threads, Parent;
        internal int Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        internal string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeThread
    {
        internal uint Size, Usage, Id, Parent;
        internal int Priority, Delta;
        internal uint Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32First(SafeWaitHandle snapshot, ref NativeProcess entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32Next(SafeWaitHandle snapshot, ref NativeProcess entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32First(SafeWaitHandle snapshot, ref NativeThread entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32Next(SafeWaitHandle snapshot, ref NativeThread entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessIdOfThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SuspendThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint session);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeWaitHandle process, uint access, out SafeWaitHandle token);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeWaitHandle process, uint flags, StringBuilder path, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeWaitHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);

    private delegate bool EnumWindow(nint window, nint data);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindow callback, nint data);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
