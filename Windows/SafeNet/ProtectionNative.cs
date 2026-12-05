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
    private readonly string executable = NormalizePath(Environment.ProcessPath ?? "") ?? "";
    private readonly string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    private readonly string? finalExecutable;
    private readonly string? finalWindows;

    internal ProtectionNative(uint parentPid)
    {
        this.parentPid = parentPid;
        using var identity = WindowsIdentity.GetCurrent();
        user = identity.User;
        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out session))
            throw new InvalidOperationException("Windows did not identify the SafeNet session.");
        finalExecutable = FinalLocalPath(executable);
        var windowsPath = FinalLocalPath(windows.TrimEnd(Path.DirectorySeparatorChar));
        finalWindows = windowsPath is null ? null : windowsPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    internal bool IsCompanionParent()
    {
        var processes = ReadProcesses();
        if (processes is null || !processes.TryGetValue((uint)Environment.ProcessId, out var self) ||
            self.Parent != parentPid || user is null)
            return false;

        using var parent = OpenProcess(QueryProcess | Synchronize, false, parentPid);
        if (!IsOwnSession(parentPid) || !IsAlive(parent) || SameUserResult(parent) != true || ImagePath(parent) is not { } image)
            return false;
        return SamePath(NormalizePath(image), executable) || (finalExecutable is not null &&
            (SamePath(NormalizePath(image), finalExecutable) || SamePath(FinalLocalPath(image), finalExecutable)));
    }

    internal static IReadOnlyList<(int Pid, string Path)> ListOwnApplications()
    {
        var native = new ProtectionNative(0);
        var snapshot = ReadProcesses();
        if (snapshot is null || native.user is null)
            return [];

        var applications = new List<(int Pid, string Path)>();
        foreach (var entry in snapshot.Values)
        {
            if (entry.Pid == Environment.ProcessId || !native.IsOwnSession(entry.Pid))
                continue;

            using var target = native.TryOpenTarget(entry.Pid, null, null, out _);
            if (target is not null)
                applications.Add(((int)entry.Pid, target.Path));
        }
        return applications;
    }

    internal bool IsSafePath(string path) => NormalizePath(path) is { } normalized && IsSafeNormalizedPath(normalized)
        && (FinalLocalPath(normalized) is not { } resolved || IsSafeNormalizedPath(resolved));

    private bool IsSafeNormalizedPath(string path) =>
        !path.StartsWith(windows, StringComparison.OrdinalIgnoreCase) &&
        (finalWindows is null || !path.StartsWith(finalWindows, StringComparison.OrdinalIgnoreCase)) &&
        !SamePath(path, executable) && !SamePath(path, finalExecutable);

    internal List<Target>? FindTargets(string path, out bool inaccessible, IEnumerable<Target>? known = null)
    {
        inaccessible = false;
        var snapshot = ReadProcesses();
        if (snapshot is null || user is null || NormalizePath(path) is not { } selected)
            return null;

        var byParent = snapshot.Values.ToLookup(process => process.Parent);
        var targets = new List<Target>();
        string? resolved = FinalLocalPath(selected);
        if (resolved is not null && !IsSafeNormalizedPath(resolved))
        {
            inaccessible = true;
            return targets;
        }

        string filename = Path.GetFileName(selected);
        string? resolvedFilename = Path.GetFileName(resolved);
        foreach (var entry in snapshot.Values)
        {
            if ((!SamePath(entry.Name, filename) && !SamePath(entry.Name, resolvedFilename)) || !IsOwnSession(entry.Pid) ||
                entry.Pid == parentPid || entry.Pid == Environment.ProcessId)
                continue;

            if (TryOpenTarget(entry.Pid, selected, resolved, out bool denied) is { } root)
                targets.Add(root);
            inaccessible |= denied;
        }

        // Retained handles identify descendants even if the original app parent has just exited.
        var parents = new Queue<(Identity Id, long Exited)>(targets.Select(target => (target.Id, 0L)));
        foreach (var target in known ?? [])
        {
            if (IsAlive(target.Handle))
                parents.Enqueue((target.Id, 0));
            else if (!target.Handle.IsClosed && GetProcessTimes(target.Handle, out _, out long exited, out _, out _) && exited > 0)
                parents.Enqueue((target.Id, exited));
        }

        var visited = new HashSet<uint>(parents.Select(parent => parent.Id.Pid));
        while (parents.TryDequeue(out var parent))
        {
            foreach (var child in byParent[parent.Id.Pid])
            {
                if (!visited.Add(child.Pid) || !IsOwnSession(child.Pid) ||
                    child.Pid == parentPid || child.Pid == Environment.ProcessId)
                    continue;

                var target = TryOpenTarget(child.Pid, null, null, out bool denied, parent.Id.Created, parent.Exited);
                inaccessible |= denied;
                if (target is null)
                    continue;
                targets.Add(target);
                parents.Enqueue((target.Id, 0));
            }
        }
        return targets;
    }

    private Target? TryOpenTarget(uint pid, string? selected, string? resolved, out bool inaccessible,
        long parentCreated = 0, long parentExited = 0)
    {
        inaccessible = false;
        var handle = OpenProcess(QueryProcess | Synchronize, false, pid);
        bool retained = false;
        try
        {
            if (handle.IsInvalid)
            {
                inaccessible = Marshal.GetLastWin32Error() == 5; // ERROR_ACCESS_DENIED
                return null;
            }
            if (!IsAlive(handle))
                return null;

            string? queried = ImagePath(handle);
            var image = queried is null ? null : NormalizePath(queried);
            if (image is null)
            {
                inaccessible = IsAlive(handle);
                return null;
            }
            if (!IsSafeNormalizedPath(image))
                return null;

            var finalImage = FinalLocalPath(image);
            if (finalImage is not null && !IsSafeNormalizedPath(finalImage))
                return null;
            // Only Windows-resolved local aliases can match an alternate spelling of an app path.
            if (selected is not null && !SamePath(image, selected) && !SamePath(image, resolved) &&
                (finalImage is null || (!SamePath(finalImage, selected) && !SamePath(finalImage, resolved))))
                return null;

            var sameUser = SameUserResult(handle);
            if (sameUser == false)
                return null;
            if (sameUser is null || !IsProcessCritical(handle, out bool critical) || critical ||
                !GetProcessTimes(handle, out long created, out _, out _, out _))
            {
                inaccessible = IsAlive(handle);
                return null;
            }
            if (created < parentCreated || (parentExited > 0 && created > parentExited) || !IsAlive(handle))
                return null;

            retained = true;
            return new Target(new Identity(pid, created), handle, image);
        }
        finally
        {
            if (!retained)
                handle.Dispose();
        }
    }

    private static bool SamePath(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizePath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];

        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return null;
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static string? FinalLocalPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return null;

        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        using var file = CreateFile(path, 0, shareAll, 0, openExisting, backupSemantics, 0);
        if (file.IsInvalid)
            return null;

        var buffer = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(file, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity && length <= 32768)
        {
            buffer.EnsureCapacity((int)length);
            length = GetFinalPathNameByHandle(file, buffer, (uint)buffer.Capacity, 0);
        }
        return length > 0 && length < buffer.Capacity ? NormalizePath(buffer.ToString()) : null;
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
            if (thread.IsInvalid)
            {
                // A snapshot thread may have exited before it could be opened.
                complete &= Marshal.GetLastWin32Error() == 87; // ERROR_INVALID_PARAMETER
                thread.Dispose();
                continue;
            }
            if (GetProcessIdOfThread(thread) != target.Id.Pid || !IsAlive(thread) || !IsAlive(target.Handle))
            {
                thread.Dispose();
                continue;
            }
            if (SuspendThread(thread) == uint.MaxValue)
            {
                complete &= !IsAlive(thread);
                thread.Dispose();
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

    private bool? SameUserResult(SafeWaitHandle process)
    {
        if (process.IsInvalid || !OpenProcessToken(process, 0x0008, out var token)) // TOKEN_QUERY
            return null;
        using (token)
        {
            const int tokenUser = 1;
            _ = GetTokenInformation(token, tokenUser, 0, 0, out uint size);
            if (size == 0)
                return null;

            nint buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetTokenInformation(token, tokenUser, buffer, size, out _))
                    return null;
                // TOKEN_USER begins with the pointer to the account SID, followed by its attributes.
                var owner = new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
                return user?.Equals(owner);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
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

    internal sealed record Target(Identity Id, SafeWaitHandle Handle, string Path) : IDisposable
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

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(SafeWaitHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);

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

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeWaitHandle token, int informationClass, nint information,
        uint length, out uint requiredLength);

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
