using System.Collections.Generic;
using System.Diagnostics;
using BorderlessGaming.Logic.Windows;
using Microsoft.Win32.SafeHandles;

namespace BorderlessGaming.Logic.Core
{
    /// <summary>
    ///     Remembers process names between watcher passes.
    ///
    ///     Why: reading Process.ProcessName on a fresh Process object makes .NET Framework take a snapshot of every
    ///     process and thread on the machine. The watcher used to do that for every window of a hidden process
    ///     (Explorer, browsers, Steam, ...) on every tick, only to discard the result. With this cache it happens
    ///     once per process, and at most once per pass for all new processes together.
    ///
    ///     Names come from the same source as before (Process.ProcessName via Process.GetProcesses()), so they
    ///     are character-for-character identical, and saved Process favorites keep matching.
    ///
    ///     PID reuse: each cached entry holds a SYNCHRONIZE handle to its process. Windows doesn't reuse a PID
    ///     while a handle to the process is open, so a cached name can't end up attached to a different process.
    ///     Entries are dropped as soon as their process exits or stops showing candidate windows, which also
    ///     closes the handle.
    ///
    ///     If a process refuses even a SYNCHRONIZE handle (rare; some protected processes), its name is still
    ///     resolved but only kept for the current pass.
    ///
    ///     Not thread-safe: only used inside a ProcessWatcher pass, which is serialized.
    /// </summary>
    internal sealed class ProcessNameCache
    {
        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();

        // Names of processes we couldn't open a handle to: valid for the current pass only.
        private readonly Dictionary<int, string> _passOnly = new Dictionary<int, string>();

        /// <summary>
        ///     Number of full process snapshots taken so far (for diagnostics and measurement).
        /// </summary>
        public int SnapshotsTaken { get; private set; }

        /// <summary>
        ///     Call once per pass with the PIDs whose names this pass needs. Drops entries that are no longer
        ///     needed or whose process exited, then resolves any unknown PIDs with a single snapshot.
        /// </summary>
        public void Update(HashSet<int> neededPids)
        {
            _passOnly.Clear();

            var stale = new List<int>();
            foreach (var entry in _entries)
            {
                if (!neededPids.Contains(entry.Key) ||
                    Native.WaitForSingleObject(entry.Value.Handle, 0) == Native.WAIT_OBJECT_0)
                {
                    stale.Add(entry.Key);
                }
            }

            foreach (var pid in stale)
            {
                _entries[pid].Handle.Dispose();
                _entries.Remove(pid);
            }

            var unknown = new List<int>();
            foreach (var pid in neededPids)
            {
                if (!_entries.ContainsKey(pid))
                {
                    unknown.Add(pid);
                }
            }

            if (unknown.Count == 0)
            {
                return;
            }

            // Open the handles BEFORE taking the snapshot. Once we hold a handle, the PID can't be reused, so the
            // name the snapshot reports for that PID belongs to the process the handle refers to.
            var handles = new Dictionary<int, SafeProcessHandle>();
            foreach (var pid in unknown)
            {
                var handle = Native.OpenProcess(Native.SYNCHRONIZE, false, pid);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    handle = null;
                }

                handles[pid] = handle;
            }

            Process[] snapshot;
            try
            {
                snapshot = Process.GetProcesses();
                SnapshotsTaken++;
            }
            catch
            {
                snapshot = new Process[0];
            }

            try
            {
                foreach (var process in snapshot)
                {
                    if (!handles.TryGetValue(process.Id, out var handle))
                    {
                        continue;
                    }

                    string name;
                    try
                    {
                        // Free here: GetProcesses() already filled in the process info from its snapshot.
                        name = process.ProcessName;
                    }
                    catch
                    {
                        continue;
                    }

                    handles.Remove(process.Id);
                    if (handle != null)
                    {
                        _entries[process.Id] = new Entry {Name = name, Handle = handle};
                    }
                    else
                    {
                        _passOnly[process.Id] = name;
                    }
                }
            }
            finally
            {
                foreach (var process in snapshot)
                {
                    process.Dispose();
                }

                // Handles left over belong to processes that weren't in the snapshot (they exited).
                foreach (var handle in handles.Values)
                {
                    handle?.Dispose();
                }
            }
        }

        /// <summary>
        ///     The process name for a PID passed to the last Update call, or null if it couldn't be resolved
        ///     (for example, the process exited).
        /// </summary>
        public string GetName(int pid)
        {
            if (_entries.TryGetValue(pid, out var entry))
            {
                return entry.Name;
            }

            return _passOnly.TryGetValue(pid, out var name) ? name : null;
        }

        private sealed class Entry
        {
            public SafeProcessHandle Handle; // held open so the PID can't be reused while the name is cached
            public string Name;
        }
    }
}
