# Borderless Gaming — CPU / performance review

_Date: 2026-12-19 · Scope: everything in `BorderlessGaming/` and `BorderlessGaming.Logic/` at commit `d6a541a` (v9.6.0)_

## How this review was done (and its limits)

- Every source file on the runtime path was read: the background watcher, window
  enumeration, the process model, the borderless routine, the foreground/mute hook, the
  UI callbacks and the helper utilities.
- **Nothing has been measured yet.** The app is .NET Framework 4.8 + WinForms + Win32 and
  can't run in the Linux environment this review was done in. Costs below come from reading
  the code and from how the .NET Framework `Process` class and Win32 APIs behave. They are
  ranked by expected impact, but each one should be confirmed with a profiler on Windows
  (see [Measurement plan](#measurement-plan)) before and after any fix.

## Summary

The app doesn't do one big expensive thing. It does a lot of medium-cost work **every 3
seconds, forever**, even when minimized to the tray and nothing has changed. The five
biggest problems:

| # | Problem | Where | Expected impact |
|---|---------|-------|-----------------|
| 1 | Windows of hidden or system processes (Explorer, Chrome, Firefox, Steam, …) are re-examined from scratch on every tick, and each one takes a **full snapshot of every process and thread on the system** | `Native.QueryProcessesWithWindows`, `ProcessWatcher.UpdateProcesses` | **High.** This is most likely the main steady CPU cost |
| 2 | Reading each window's title starts 2 thread-pool tasks and a 15 ms polling loop; a hung window **permanently ties up a thread** on each tick (it sends `WM_GETTEXT` with no timeout) | `TaskUtilities.StartTaskAndWait`, `Native.GetWindowTitle` | **High.** Constant scheduling churn, plus a growing thread leak when a game stops responding |
| 3 | Any window whose title changes (FPS counters, browsers, media players) is removed and re-added on each tick. For a favorite, this **re-runs the whole borderless routine** and flickers the taskbar and cursor | `ProcessWatcher.UpdateProcesses` | **High** for affected games, plus a visible behaviour bug |
| 4 | `O(n²)` loops where each step makes kernel calls (`OpenProcess`, `IsWindow`) | `ProcessWatcher.UpdateProcesses`, `ProcessDetails.WindowHandle` | Medium. Grows quickly with the number of open windows |
| 5 | The whole design is polling. Windows can send us an event when a window is created, shown, renamed or destroyed | `ProcessWatcher.Watch` | Structural. Fixing it brings idle CPU down to about zero |

Several correctness bugs turned up along the way. They make the CPU cost worse or less
predictable (see [Correctness issues found along the way](#correctness-issues-found-along-the-way)).

---

## What happens on every tick today

`ProcessWatcher.Watch` (`BorderlessGaming.Logic/Core/ProcessWatcher.cs:57`) loops every 3 s
(10 s with "slow window detection"). It runs even when the app is minimized to the tray. The
only exception is when the user has picked **Pause automatic processing** and the window is
hidden (`ProcessWatcher.cs:172-181`).

For each tick, with **N** tracked windows, **H** visible windows belonging to hidden/system
processes, and **F** favorites:

1. **For each tracked window** (`ProcessWatcher.cs:182-205`):
   - `Processes.FindIndex(x => x.WindowHandle == …)` calls the `WindowHandle` getter on up to N
     items. Each getter call runs `Process.HasExited`, which does
     `OpenProcess`+`GetExitCodeProcess`+`CloseHandle`, and then `IsWindow`.
     **That makes N² kernel round trips.**
   - It reads the window title through `TaskUtilities.StartTaskAndWait`: one `Task.Run`, one
     `Task.Factory.StartNew`, and a `Task.Delay(15)` polling loop. These are awaited one at a
     time, so a single pass takes **at least ~16 ms per window** of wall time (the timer's
     resolution) and schedules 2+ thread-pool work items per window.
2. **Enumerating windows** (`Native.cs:418-449`):
   - `EnumWindows` runs **twice**. Every window the first pass (lParam 0) accepts, the second
     pass (lParam 1) accepts too, so pass 0 is redundant and every normal window ends up in
     `ptrList` twice.
   - `windowPtrSet` is a `List<IntPtr>` and `Contains` is O(N). Building it calls the
     `WindowHandle` getter N more times (`ProcessWatcher.cs:229`).
   - **For every candidate window that isn't already tracked, which includes every hidden or
     system-process window on every tick** (`Native.cs:443`):
     - `Process.GetProcessById` calls `EnumProcesses` (lists all PIDs).
     - `new ProcessDetails(...)` sends `WM_GETTEXT` synchronously to the window
       (`ProcessDetails.cs:32`). This **can block forever** if the window is hung.
     - Then `ProcessWatcher.cs:210-212` reads `Proc.ProcessName`. In .NET Framework, the first
       `ProcessName` read on a `Process` object calls `NtQuerySystemInformation(SystemProcessInformation)`
       and parses **every process and every thread on the machine** into managed objects
       (often thousands of objects and hundreds of KB).
     - Only *after* all of that does `Config.IsHidden` say "skip it". The result is thrown
       away, so the same thing happens again 3 s later.
     - The pid+title duplicate check (`ProcessWatcher.cs:216-217`) is two more O(N) LINQ
       scans per candidate.
     - Each discarded `Process` object is a finalizable `Component`, which adds GC pressure.

   The always-hidden list (`HiddenProcess.cs`) includes `explorer`, `chrome`, `firefox`,
   `steam`, `origin`, `uplay`, `dwm`, `svchost`… On a normal gaming PC that means **dozens of
   windows × 2 (the duplicate pass) × a full system snapshot, every 3 seconds**. This is
   finding #1.
3. **Matching favorites** (`ProcessWatcher.cs:62-85`): for each of the N tracked windows ×
   F favorites, `Favorite.Matches` runs. On every match, `RemoveBorder` runs **on each tick,
   indefinitely**, even after the window is already borderless:
   - `Manipulation.NeedsDelay` → `GetClassName` twice (`Manipulation.cs:388-394`)
   - `WindowHasTargetableStyles()` → one more `StartTaskAndWait` (2 tasks + a 15 ms poll)
   - Regex favorites run `Regex.IsMatch(title, pattern)`, which is parsed again each time it
     falls out of the regex cache.
   - If the favorite has **Delay borderless** turned on, `new Task(...).Wait(10s)` runs on a
     task that is **never started**. It blocks a thread-pool thread for 10 s **on every tick**,
     then applies the borderless change anyway (`ProcessWatcher.cs:95-100`, also `118-123`
     and `135-139`).
4. **UI updates**: each add or remove does **two synchronous** `Control.Invoke` calls (the
   list update plus the status label with `DateTime.Now`), so the worker thread waits on the
   UI thread (`MainWindow.cs:208-222`).

## Findings in detail

### 1. Hidden and system windows are rebuilt with full system snapshots on every tick — **High**

**Evidence:** `Native.QueryProcessesWithWindows` (`Native.cs:418-449`) skips only handles
already in `Processes`. Hidden processes are never added to `Processes` (`ProcessWatcher.cs:212`),
so they are never skipped. Each one costs `GetProcessById`, `WM_GETTEXT` and
`Process.ProcessName` (a whole-system snapshot).

**Fix:**
- Before building a `ProcessDetails`, get the process name cheaply from the PID:
  `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageName`. Cache the
  result in a `Dictionary<int pid, string name>` and drop entries when a PID disappears.
- Keep a `HashSet<IntPtr>` of handles already rejected (hidden, duplicate or empty). Check it
  before doing any work, and clear entries when the window is destroyed or the hidden list
  changes.
- Drop the redundant `EnumWindows(…, 0)` pass, or de-duplicate `ptrList` with a `HashSet`.
- Dispose `Process` objects that are thrown away.

**Risk:** Low. The behaviour stays the same: the same windows are shown or hidden.

### 2. Getting a window title is very expensive and can leak threads — **High**

**Evidence:** `TaskUtilities.StartTaskAndWait` (`TaskUtilities.cs:28-71`) wraps a
microsecond Win32 call in `Task.Run` → `StartNew` → `while(!done) await Task.Delay(15)`. The
"timeout" cancels only the *token*; the already-running action keeps going. The action is
`Native.GetWindowTitle` (`Native.cs:217-231`), which uses `SendMessage(WM_GETTEXT)`. That
**blocks until the target window responds**, so it waits forever on a hung or "Not
Responding" window. Each tick then strands another thread-pool thread. The pool keeps adding
threads (about 1 MB of stack each), and CPU and memory climb for as long as the hung game
stays open.

**Fix:** Read the title with `InternalGetWindowText`. It copies the window's stored text
**without sending any message**, so it can't hang. `GetWindowText` behaves the same way for
other processes' windows, but its docs say "if the window has a caption", which is ambiguous
once we've removed `WS_CAPTION`. **Check on a real game** that the title still comes back
after the window is made borderless. If it doesn't, the fallback is
`SendMessageTimeout(WM_GETTEXT, SMTO_ABORTIFHUNG | SMTO_BLOCK, 100 ms)`, which is bounded
and needs no extra thread. Then delete
the `StartTaskAndWait` wrappers around title and style reads
(`ProcessWatcher.cs:192`, `ProcessDetails.cs:122-132`, `Native.cs:370`). These are cheap,
non-blocking `user32` calls and can run inline.

**Risk:** Low. Some apps draw a custom title that differs from the caption text. Those apps
would see the same value they see in Task Manager, which is the value the favorite matcher
should be using anyway.

### 3. A title change looks like the window was closed — **High (for affected games)**

**Evidence:** `ProcessWatcher.cs:193`: `shouldBePruned = process.WindowTitle != currentTitle`.
When a title changes, the entry is removed, `HandlePrunedProcess` restores the taskbar and
cursor (if the favorite hides them), and the window is rediscovered as a *new* `ProcessDetails` with
`MadeBorderless = false`. The favorites loop then runs the full borderless routine again
(`SetWindowLong` ×2, `SetWindowPos`, `ShowWindow(Maximize)`, hide taskbar, hide cursor). Many
older games, emulators and engines put FPS or level names in their title, so this can happen
**on every tick**. The result is wasted CPU, window flicker and taskbar flashes.

**Fix:** Treat a title change as an *update*. Change `WindowTitle` in place and refresh that
one list item (or re-insert it at the same index). Prune only when the process has exited or
`IsWindow(hwnd)` is false. If a *Title*/*Regex* favorite stops matching after a rename,
handle that explicitly.

**Risk:** Medium. This changes behaviour, so it needs testing with a game whose title changes.

### 4. A favorite is re-applied on every tick — **Medium**

**Evidence:** `ProcessWatcher.cs:72-77` calls `RemoveBorder` for every match on every tick.
The "already done" guard inside `MakeWindowBorderless` (`Manipulation.cs:47-53`) runs only
*after* `NeedsDelay` (2× `GetClassName`) and costs a `StartTaskAndWait` round trip. Also,
once `MadeBorderlessAttempts > 3`, the code never re-applies for that window, even if the
game legitimately resets its styles later. The cap was meant to stop rapid flip-flopping,
but it also blocks legitimate re-applies.

**Fix:** Skip right away when `pd.MadeBorderless && !styles have come back`. Do the style
check inline with two `GetWindowLong` calls. Once the event-driven design (#7) is in place,
re-apply on `EVENT_OBJECT_LOCATIONCHANGE`/style change for that hwnd instead of polling.

### 5. `O(n²)` scans with a syscall in each step — **Medium**

**Evidence:**
- `ProcessWatcher.cs:184`: `FindIndex` inside `foreach`, and every comparison calls the
  `WindowHandle` getter (`ProcessDetails.cs:45-68`), which runs `HasExited` (OpenProcess) and
  `IsWindow`.
- `Native.cs:437`: `List<IntPtr>.Contains`.
- `ProcessWatcher.cs:216-217`: two LINQ `Select(...).Contains(...)` per candidate.

**Fix:** Key the tracked set by `Dictionary<IntPtr hwnd, ProcessDetails>`. Iterate backwards
or build a removal list. Keep a raw `Hwnd` field for comparisons, and save the "self-healing"
getter for the few places that actually need it. Cache `HasExited`: after it returns true it
can never change. You can also hold one `SafeProcessHandle` per tracked process and use
`WaitForSingleObject(h, 0)` instead of `OpenProcess` on each check.

### 6. The foreground hook does heavy work on the UI thread — **Medium/Low**

**Evidence:** `ForegroundManager.WinEventProc` (`ForegroundManager.cs:27`) runs on **the UI
thread** for every focus change, because the hook is `WINEVENT_OUTOFCONTEXT` and was
registered from `Main`. On each focus change it:
- Builds a `ProcessDetails`: `GetProcessById` and a blocking `WM_GETTEXT`. A hung foreground
  window can **freeze the Borderless Gaming UI**.
- Calls `fav.Matches` → `ProcessName` → a whole-system snapshot. This happens only when a
  *MuteInBackground* favorite is running.
- Calls `IsMuted`/`MuteProcess`, and each call rebuilds `MMDeviceEnumerator`, the default
  endpoint and the session manager, and lists every audio session
  (`VolumeMixer.cs:64`). One focus change can build this COM chain **3–4 times**
  (`IsMuted` → `UnMuteProcess` → `IsMuted` → `SetApplicationMute`).

**Fix:** Return early when no running favorite has `MuteInBackground`. Use the cached
pid→name lookup. Get the title with `GetWindowText`. Look up the audio session once per
event, and cache `IAudioSessionManager2` (refresh it when the default device changes).

### 7. Polling where events are available — **Structural**

`SetWinEventHook` is already used for focus changes. The same API can send
`EVENT_OBJECT_CREATE`, `EVENT_OBJECT_SHOW`, `EVENT_OBJECT_DESTROY`, `EVENT_OBJECT_NAMECHANGE`
(filter to `idObject == OBJID_WINDOW` and top-level `hwnd`). A process-exit
`WaitHandle` (`Process.EnableRaisingEvents`/`Exited`) covers exits.

**Proposed design:**
- Do one full `EnumWindows` at startup and on **Full application refresh**.
- After that, react to window events: add on create/show, update the title on name change,
  remove on destroy, and check favorites only for the affected hwnd.
- Keep a **slow fallback sweep** (for example every 30–60 s) in case an event is missed.
- Coalesce bursts of events (a debounce of about 100–250 ms) so a game opening 20 windows at
  launch causes one pass instead of 20.

**Effect:** Idle CPU goes to effectively zero. Favorites also apply *faster* (milliseconds
after the window appears, instead of up to 3–10 s later). The 10-second "slow window
detection" setting becomes mostly unnecessary.

**Risk:** Medium/High. This is the largest change, and some old games create their main
window in unusual ways, which is why the fallback sweep stays.

### 8. Smaller items — **Low**

- `ProcessDetails.ToString()` runs every time the ListBox repaints. With "view all process
  details" turned on, it calls `GetWindowLong` ×2 and the `WindowHandle` getter (OpenProcess)
  per item per paint. Compute the display string when the data changes.
- `Config.IsHidden` (`Config.cs:96-99`) calls `ToLower()` and runs two linear scans on every
  call. Use a `HashSet<string>(StringComparer.OrdinalIgnoreCase)` and rebuild it when the
  hidden list changes.
- `HandleProcessChange` uses two synchronous `Invoke`s per change. Use one `BeginInvoke` and
  batch the changes from each pass into one `BeginUpdate`/`EndUpdate`.
- `Watch` is `async void` started with `TaskCreationOptions.LongRunning`. The dedicated
  thread exits at the first `await`, so the option does nothing, and any exception that
  escapes would crash the process. Use `async Task` and actually observe cancellation.
- **Dead code:** `Windows/Windows.cs` (an unused copy of `QueryProcessesWithWindows`) and
  `Extensions/ProcessExtensions.cs` (a `PerformanceCounter`-based `Parent()`, which is very
  slow and never called). Both can be deleted.

## Correctness issues found along the way

These aren't pure CPU issues, but they interact with the fixes above.

1. **Thread-unsafe `List<ProcessDetails>`.** `Refresh()` clears and refills `Processes` from
   the UI thread while `Watch` is iterating it on a pool thread. `_updateLock` is declared and
   never used. Exceptions this causes are swallowed by `catch { }`.
2. **"Delay borderless" doesn't delay; it blocks.** The `new Task(...)` is never started, so
   the 10 s `Wait` always times out and blocks the thread, and the border is then removed
   anyway (`ProcessWatcher.cs:95-100`).
3. **Pause automatic processing can't be undone** without restarting the app. Nothing sets
   `AutoHandleFavorites` back to `true` (`MainWindow.cs:161-164`).
4. **Static shared state in `GetMainWindowForProcess`.** `GetMainWindowForProcess_Value` is
   a static written from multiple threads, and `GetMainWindowForProcess_Locker` is never
   used (`Native.cs:55-57`, `361-…`).
5. **The hotkey handler blocks the UI thread.** `Task.WaitAll(_watcher.Refresh())` and
   `.GetAwaiter().GetResult()` run inside `WndProc` (`MainWindow.cs:1124`, `1139`). Combined
   with the blocking `WM_GETTEXT`, the UI can freeze, or deadlock if a continuation needs the
   UI thread.

## Recommended plan

Ordered so each phase can be shipped and measured on its own, cheapest and safest first.

| Phase | Changes | Findings | Risk |
|-------|---------|----------|------|
| **0. Baseline** | Profile the current build (see below) and record idle CPU %, thread count, and allocations per minute | — | None |
| **1. Quick wins** | `GetWindowText` instead of `WM_GETTEXT`; remove `StartTaskAndWait` around Win32 reads; cheap pid→name lookup and cache; rejected-hwnd cache; single `EnumWindows` pass; `HashSet`/`Dictionary` lookups; skip favorites already applied; dispose discarded `Process` objects; delete dead code | #1, #2, #4, #5, #8 | Low |
| **2. Correctness** | Title change updates in place; one lock (or single-thread ownership) for `Processes`; fix Delay borderless with a real `await Task.Delay`; make pause reversible; `async Task Watch` | #3, correctness 1–5 | Medium |
| **3. Foreground/mute** | Early exit, cached audio session manager, one lookup per event | #6 | Low |
| **4. Event-driven watcher** | WinEvent hooks + debounce + slow fallback sweep | #7 | Medium/High |

Expected result after phase 1 (to be confirmed by measurement): per-tick work goes from
"several full system snapshots + dozens of thread-pool tasks" to "one `EnumWindows` and a
handful of cheap `user32` calls." Phase 4 removes the periodic work almost entirely.

## Measurement plan

Run these on Windows with a typical setup: the game running as a favorite, a browser and
Steam open, and Borderless Gaming minimized to the tray. Run them before and after each phase.

1. **Process Explorer / Task Manager:** average CPU % over 5 minutes, thread count, and
   handle count. Thread count rising over time is the hung-window leak from #2.
2. **PerfView** (`PerfView collect /CircularMB=500 /ThreadTime`) for 60 s. Look at CPU
   stacks under `ProcessWatcher.UpdateProcesses` and `NtProcessInfoHelper.GetProcessInfos`,
   and at the GC heap allocation view.
3. **Hung-window test:** open a small test app that blocks its UI thread with
   `Thread.Sleep(Infinite)` after showing a window. Watch the Borderless Gaming thread count
   for 2 minutes.
4. **Title-change test:** add a favorite for a window whose title updates every second (a
   test app or a game with an FPS title). Count how often the taskbar or window flickers.
