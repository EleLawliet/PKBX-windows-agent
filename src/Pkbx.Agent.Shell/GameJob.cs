using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Pkbx.Ipc;

namespace Pkbx.Agent.Shell;

/// <summary>
/// Starts the player's games and closes them at lock. Executables run inside a Job Object with
/// KILL_ON_JOB_CLOSE, so their child processes are tracked and nothing survives the shell. Store
/// URIs (steam://…) start the store client outside the job; for those the catalog names the
/// executables to close (<c>closeOnLock</c>), only in the player's own Windows session.
/// </summary>
internal sealed partial class GameJob : IDisposable
{
    public static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly HashSet<string> _closeOnLock = new(StringComparer.OrdinalIgnoreCase);
    private nint _job;

    /// <summary>Starts <paramref name="game"/>; false when it could not be started.</summary>
    public bool Launch(GameItem game)
    {
        if (game.Launch is not { } launch) return false;
        lock (_gate)
            foreach (var name in game.CloseOnLock ?? []) _closeOnLock.Add(name);

        try
        {
            if (Path.IsPathFullyQualified(launch))
            {
                var process = Process.Start(new ProcessStartInfo(launch, game.Args ?? "")
                {
                    UseShellExecute = false,
                    WorkingDirectory = game.WorkingDir ?? Path.GetDirectoryName(launch) ?? "",
                });
                if (process is null) return false;
                if (!AssignProcessToJobObject(Job(), process.Handle))
                    Trace.TraceWarning($"Game {game.Id} not in the job (error {Marshal.GetLastPInvokeError()})");
                return true;
            }
            Process.Start(new ProcessStartInfo(launch) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            Trace.TraceWarning($"Game {game.Id} did not start: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Asks every game to close, waits <see cref="GracePeriod"/>, then kills what is left.
    /// Call it after the lock windows cover the screens: the lock never waits for a game.
    /// </summary>
    public async Task CloseAllAsync()
    {
        List<Process> games;
        nint job;
        lock (_gate)
        {
            games = [.. JobProcesses(), .. StoreProcesses()];
            _closeOnLock.Clear();
            job = _job;
        }
        if (games.Count == 0) return;

        foreach (var p in games)
        {
            try { p.CloseMainWindow(); } catch (InvalidOperationException) { }
        }
        var deadline = Task.Delay(GracePeriod);
        await Task.WhenAny(Task.WhenAll(games.Select(p => p.WaitForExitAsync())), deadline).ConfigureAwait(true);

        if (job != 0) TerminateJobObject(job, 1);
        foreach (var p in games)
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone, or not ours to kill
            }
            p.Dispose();
        }
    }

    private IEnumerable<Process> StoreProcesses()
    {
        var session = Process.GetCurrentProcess().SessionId;
        foreach (var exe in _closeOnLock)
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            {
                if (p.SessionId == session) yield return p;
                else p.Dispose();
            }
    }

    private IEnumerable<Process> JobProcesses()
    {
        if (_job == 0) yield break;
        var buffer = new byte[8 + 8 * 1024]; // JOBOBJECT_BASIC_PROCESS_ID_LIST for up to 1024 processes
        if (!QueryInformationJobObject(_job, JobObjectBasicProcessIdList, buffer, buffer.Length, out _)) yield break;
        var count = BitConverter.ToInt32(buffer, 4);
        for (var i = 0; i < count; i++)
        {
            var pid = (int)BitConverter.ToInt64(buffer, 8 + 8 * i);
            Process? p = null;
            try { p = Process.GetProcessById(pid); } catch (ArgumentException) { }
            if (p is not null) yield return p;
        }
    }

    private nint Job()
    {
        lock (_gate)
        {
            if (_job != 0) return _job;
            var job = CreateJobObjectW(0, null);
            var info = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose } };
            SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, Marshal.SizeOf<JobObjectExtendedLimitInformation>());
            _job = job;
            return job;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_job != 0) CloseHandle(_job); // KILL_ON_JOB_CLOSE: the games go with the shell
            _job = 0;
        }
    }

    // ---------------------------------------------------------------- Win32

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectBasicProcessIdList = 3;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, ref JobObjectExtendedLimitInformation info, int length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(nint job, int infoClass, [Out] byte[] info, int length, out int returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
