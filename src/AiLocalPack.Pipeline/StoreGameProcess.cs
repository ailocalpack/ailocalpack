using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using AiLocalPack.Agents.Processes;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Pipeline;

/// <summary>What the app may do with a process it didn't start itself (a store started it); behind an interface for tests.</summary>
public interface IForeignProcesses
{
    /// <summary>Kills one process; nothing when it is gone or can't be killed.</summary>
    void Kill(int processId);

    /// <summary>Keeps hold of a process so its exit code can be read once it ended: the returned function gives it, or <c>null</c> when this OS doesn't tell.</summary>
    Func<int?> Watch(int processId);
}

public sealed class SystemForeignProcesses : IForeignProcesses
{
    public void Kill(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    public Func<int?> Watch(int processId)
    {
        // Only Windows keeps the exit code of a process this app isn't the parent of, while a handle to it is open.
        if (!OperatingSystem.IsWindows())
        {
            return static () => null;
        }

        try
        {
            var process = Process.GetProcessById(processId);
            _ = process.SafeHandle;
            return () =>
            {
                try
                {
                    return process.HasExited ? process.ExitCode : null;
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    return null;
                }
                finally
                {
                    process.Dispose();
                }
            };
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return static () => null;
        }
    }
}

/// <summary>
/// A game a store started (<c>steam://rungameid/…</c>; _Test run_ in <c>docs/generation.md</c>), as a running process:
/// the programs running from its folder (<see cref="GameProcessMatcher"/>). It ended once none was seen for
/// <see cref="Grace"/>, so a launcher handing over to the game isn't the end. It has no output to read. Killing it kills
/// only those programs, never the store.
/// </summary>
internal sealed class StoreGameProcess : IRunningProcess
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan KillLimit = TimeSpan.FromSeconds(20);

    private readonly IProcessList _processes;
    private readonly IForeignProcesses _foreign;
    private readonly string _folder;
    private readonly OsKind _os;
    private readonly TimeProvider _time;
    private readonly CancellationToken _stop;
    private readonly Lock _gate = new();
    private readonly List<int> _alive = [];
    private Func<int?> _exitCode;
    private int _main;
    private bool _killed;

    private StoreGameProcess(IProcessList processes, IForeignProcesses foreign, string folder, OsKind os, TimeProvider time, IReadOnlyList<RunningProcess> found, CancellationToken stop)
    {
        _processes = processes;
        _foreign = foreign;
        _folder = folder;
        _os = os;
        _time = time;
        _stop = stop;
        _alive.AddRange(found.Select(p => p.Id));
        _main = _alive[0];
        _exitCode = foreign.Watch(_main);
        Exit = Task.Run(FollowAsync, CancellationToken.None);
    }

    /// <summary>None of the game's programs seen for this long = it ended.</summary>
    public static TimeSpan Grace { get; } = TimeSpan.FromSeconds(5);

    /// <summary>The first of the game's programs that still runs (what it starts itself belongs to its tree).</summary>
    public int Id
    {
        get
        {
            lock (_gate)
            {
                return _main;
            }
        }
    }

    public Task<ProcessExit> Exit { get; }

    /// <summary>
    /// Hands <paramref name="url"/> to the OS and waits until a program of the game runs. The store may have to start,
    /// update the game or ask something first, so this may take minutes.
    /// </summary>
    /// <exception cref="ProcessStartException">The OS doesn't know the store, or nothing of the game ran within <paramref name="timeout"/>.</exception>
    public static async Task<StoreGameProcess> StartAsync(
        Uri url,
        IProcessStarter starter,
        IProcessList processes,
        IForeignProcesses foreign,
        string gameFolder,
        OsKind os,
        TimeSpan timeout,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var folder = PathNames.RealPath(gameFolder);
        try
        {
            starter.OpenUrl(url);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            throw new ProcessStartException($"{url.Scheme}:// can't be opened: {e.Message}", e);
        }

        var asked = time.GetTimestamp();
        while (true)
        {
            var found = GameProcessMatcher.Find(processes.Snapshot(), folder, os);
            if (found.Count > 0)
            {
                return new StoreGameProcess(processes, foreign, folder, os, time, found, cancellationToken);
            }

            if (time.GetElapsedTime(asked) >= timeout)
            {
                throw new ProcessStartException($"no program of the game showed up within {timeout.TotalSeconds:0} s of asking the store ({url.Scheme}) to start it: it may be showing a dialog, updating the game or waiting for a sign-in");
            }

            await Task.Delay(Poll, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Kills whatever runs from the game's folder and waits until it is gone (a game that restarted itself through its store).</summary>
    public static async Task EndAllAsync(IProcessList processes, IForeignProcesses foreign, string gameFolder, OsKind os, TimeSpan watch, TimeProvider time, CancellationToken cancellationToken)
    {
        var folder = PathNames.RealPath(gameFolder);
        var started = time.GetTimestamp();
        var calm = time.GetTimestamp();
        while (time.GetElapsedTime(calm) < watch && time.GetElapsedTime(started) < watch * 4)
        {
            var found = GameProcessMatcher.Find(processes.Snapshot(), folder, os);
            foreach (var process in found)
            {
                foreign.Kill(process.Id);
            }

            if (found.Count > 0)
            {
                calm = time.GetTimestamp();
            }

            await Task.Delay(Poll, time, cancellationToken).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<ProcessLine> ReadLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Exit.WaitAsync(cancellationToken).ConfigureAwait(false);
        yield break;
    }

    public void Kill()
    {
        int[] alive;
        lock (_gate)
        {
            if (Exit is { IsCompleted: true })
            {
                return;
            }

            _killed = true;
            alive = [.. _alive];
        }

        foreach (var id in alive.Concat(GameProcessMatcher.Find(_processes.Snapshot(), _folder, _os).Select(p => p.Id)).Distinct())
        {
            _foreign.Kill(id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Kill();
        await Exit.ConfigureAwait(false);
    }

    private async Task<ProcessExit> FollowAsync()
    {
        var seen = _time.GetTimestamp();
        long? killedAt = null;
        while (true)
        {
            if (_stop.IsCancellationRequested)
            {
                Kill();
            }

            var found = GameProcessMatcher.Find(_processes.Snapshot(), _folder, _os).Select(p => p.Id).ToList();
            bool killed;
            lock (_gate)
            {
                killed = _killed;
                _alive.RemoveAll(id => !found.Contains(id));
                _alive.AddRange(found.Where(id => !_alive.Contains(id)));
                if (_alive.Count > 0 && _alive[0] != _main)
                {
                    _main = _alive[0];
                    _exitCode = _foreign.Watch(_main);
                }
            }

            if (killed && _time.GetElapsedTime(killedAt ??= _time.GetTimestamp()) >= KillLimit)
            {
                // It can't be killed (it runs as administrator): don't hold everything up for it.
                return new ProcessExit(0, true);
            }

            if (found.Count > 0)
            {
                seen = _time.GetTimestamp();
            }
            else if (killed || _time.GetElapsedTime(seen) >= Grace)
            {
                return new ProcessExit(_exitCode() ?? 0, killed);
            }

            // Asked to stop: look again at once, so the folder is free when the caller goes on.
            try
            {
                await Task.Delay(killed ? TimeSpan.FromMilliseconds(100) : Poll, _time, killed ? CancellationToken.None : _stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
