# Borderless Gaming — CPU / performance review

_Date: 2026-12-19 · Scope: everything in `BorderlessGaming/` and `BorderlessGaming.Logic/` at commit `d6a541a` (v9.6.0) · Revision 2: see the [change log](#change-log) for what the second pass corrected_

## How this review was done (and its limits)

- Every source file on the runtime path was read: the background watcher, window
  enumeration, the process model, the borderless routine, the foreground/mute hook, the
  UI callbacks and the helper utilities. Each claim below was then checked again against
  the code in a second pass.
- **Nothing has been measured yet.** The app is .NET Framework 4.8 + WinForms + Win32 and
  can't run in the Linux environment this review was done in. Costs below come from reading
  the code and from how the .NET Framework `Process` class and Win32 APIs behave. They are
  ranked by expected impact, but each one should be confirmed with a profiler on Windows
  (see [Measurement plan](#measurement-plan)) before and after any fix.

## Summary

The app doesn't do one big expensive thing. It does a lot of medium-cost work **every 3
seconds, forever**, even when minimized to the tray and nothing has changed.

| # | Problem | Where | Expected impact |
|---|---------|-------|-----------------|
| 1 | Windows of hidden or system processes (Explorer, Chrome, Firefox, Steam, …) are re-examined from scratch on every tick, and each one takes a **full snapshot of every process and thread on the system** | `Native.QueryProcessesWithWindows`, `ProcessWatcher.UpdateProcesses` | **High.** Most likely the main steady CPU cost |
| 2 | Any window whose title changes (FPS counters, browsers, media players) is removed and re-added on each tick. For a favorite, this **re-runs the whole borderless routine**. With "hide taskbar" on, it also **broadcasts a settings-change message to every window on the system** twice per tick | `ProcessWatcher.UpdateProcesses`, `Manipulation.ToggleWindowsTaskbarVisibility` | **High** for affected games: CPU in *other* processes too, plus visible flicker |
| 3 | Titles are read with `WM_GETTEXT`, which has no timeout. Each read is wrapped in 2 thread-pool tasks and a 15 ms polling loop. A hung window **ties up one more thread on each tick** | `TaskUtilities.StartTaskAndWait`, `Native.GetWindowTitle` | **High when a window hangs** (thread leak that keeps growing). Low steady CPU otherwise |
| 4 | Favorites are re-checked on every tick, and "Delay borderless" blocks a thread for 10 s each time | `ProcessWatcher.Watch`, `ProcessWatcher.RemoveBorder` | Medium |
| 5 | `O(n²)` loops in which each step makes kernel calls (`OpenProcess`, `IsWindow`) | `ProcessWatcher.UpdateProcesses`, `ProcessDetails.WindowHandle` | Low–Medium. Grows with the number of open windows |
| 6 | The whole design is polling. Windows can send us an event when a window is shown, renamed or destroyed | `ProcessWatcher.Watch` | Structural. Fixing it brings idle CPU down to about zero |

The second pass also found **two likely permanent freezes of the app** triggered by the
Win+F6 hotkey (see [Correctness issues](#correctness-issues-found-along-the-way)).

---

## What happens on every tick today

`ProcessWatcher.Watch` (`BorderlessGaming.Logic/Core/ProcessWatcher.cs:57`) loops every 3 s
(10 s with "slow window detection"), counting from the *end* of each pass. It runs even
when the app is minimized to the tray. The only exception is when the user has picked
**Pause automatic processing** and the window is hidden (`ProcessWatcher.cs:172-181`).

For each tick, with **N** tracked windows, **H** visible windows belonging to hidden/system
processes, and **F** favorites:

1. **For each tracked window** (`ProcessWatcher.cs:182-205`):
   - `Processes.FindIndex(x => x.WindowHandle == …)` calls the `WindowHandle` getter on up to N
     items. Each getter call runs `Process.HasExited` (`OpenProcess`+`GetExitCodeProcess`+`CloseHandle`,
     because a `Process` from `GetProcessById` keeps no handle) and then `IsWindow`.
     **That's about N²/2 kernel round trips.**
   - It reads the window title through `TaskUtilities.StartTaskAndWait`: one `Task.Run`, one
     `Task.Factory.StartNew`, and a `Task.Delay(15)` polling loop, awaited one window at a
     time. That's **wall-clock** time (about 16 ms per window at the default timer
     resolution, less while a game raises it). The CPU cost is small unless a window hangs
     (finding #3).
2. **Enumerating windows** (`Native.cs:418-449`):
   - `EnumWindows` runs **twice**. Every window the first pass (lParam 0) accepts, the second
     pass (lParam 1) accepts too, so pass 0 is redundant and every captioned window ends up
     in `ptrList` twice.
   - `windowPtrSet` is a `List<IntPtr>` and `Contains` is O(N). Building it calls the
     `WindowHandle` getter N more times (`ProcessWatcher.cs:229`).
   - **For every candidate window that isn't already tracked, which includes every hidden or
     system-process window on every tick** (`Native.cs:443`):
     - `Process.GetProcessById` calls `EnumProcesses` (lists all PIDs).
     - `new ProcessDetails(...)` sends `WM_GETTEXT` to the window with no timeout
       (`ProcessDetails.cs:32`). This **can block the watcher forever** if that window is hung.
     - Then `ProcessWatcher.cs:210-212` reads `Proc.ProcessName`. In .NET Framework, the first
       `ProcessName` read on a `Process` object calls `NtQuerySystemInformation(SystemProcessInformation)`
       and parses **every process and every thread on the machine** into managed objects.
     - Only *after* all of that does `Config.IsHidden` say "skip it". The result is thrown
       away, so the same thing happens again 3 s later.
     - The pid+title duplicate check (`ProcessWatcher.cs:216-217`) is two more O(N) LINQ
       scans per candidate.
     - Each discarded `Process` object is a finalizable `Component`, which adds GC pressure.

   The always-hidden list (`HiddenProcess.cs`) includes `explorer` (taskbar, desktop, folder
   windows), `chrome`, `firefox`, `steam`, `origin`, `uplay`, `dwm`… On a typical gaming PC,
   H is probably **somewhere from 5 to 20+ windows**, and each counts **twice**. Every one
   costs a full system snapshot, every 3 seconds. This is finding #1.
3. **Matching favorites** (`ProcessWatcher.cs:62-85`): N × F `Favorite.Matches` calls. On
   every match, `RemoveBorder` runs on each tick, even after the window is already borderless
   (finding #4).
4. **UI updates**: each add or remove does **two synchronous** `Control.Invoke` calls (the
   list update plus the status label), so the worker thread waits on the UI thread
   (`MainWindow.cs:208-222`).

## Findings in detail

### 1. Hidden and system windows are rebuilt with full system snapshots on every tick — **High**

**Evidence:** `Native.QueryProcessesWithWindows` (`Native.cs:418-449`) skips only handles
already in `Processes`. Hidden processes are never added to `Processes` (`ProcessWatcher.cs:212`),
so they are never skipped. Each one costs `GetProcessById`, `WM_GETTEXT` and
`Process.ProcessName` (a whole-system snapshot).

**Fix:**
- Before building a `ProcessDetails`, get the process name cheaply from the PID:
  `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageName` →
  `Path.GetFileNameWithoutExtension`. Cache the result.
- Keep a set of windows already rejected (hidden, duplicate or empty) and check it before
  doing any work.
- Drop the redundant `EnumWindows(…, 0)` pass, or de-duplicate `ptrList` with a `HashSet`.
- Dispose `Process` objects that are thrown away.

**Details to get right (added in revision 2):**
- **PIDs and window handles get reused.** Key the name cache by *(pid, process creation
  time)* (`GetProcessTimes`), not by pid alone. Key the rejected-window set by
  *(hwnd, pid)*. Clear the rejected set when the hidden list changes ("Hide this process",
  "Reset hidden processes").
- **Some processes refuse `OpenProcess`** (anti-cheat-protected games, some system
  processes). In that case, fall back to today's `Process.ProcessName` **once** for that
  process and cache the result.
- **The name must match exactly as before.** *Process* favorites use an exact,
  case-sensitive comparison (`Favorite.cs:115`). The new lookup must return the same text as
  `Process.ProcessName`, including letter case. Test this before shipping. Otherwise a
  saved favorite could silently stop matching. (Switching to case-insensitive matching would
  hide the problem, but it changes behaviour, so it would be a separate decision.)

**Risk:** Low, once the details above are handled. The same windows are shown or hidden.

### 2. A title change looks like the window closed — **High (for affected games)**

**Evidence:** `ProcessWatcher.cs:193`: `shouldBePruned = process.WindowTitle != currentTitle`.
`WindowTitle` is set only once, when the entry is created, so any title change after that
makes the entry look like a new window. When that happens:

1. The entry is removed. If it was made borderless, `HandlePrunedProcess` shows the taskbar
   and cursor again (if the favorite hides them).
2. The same window is discovered again in the same tick as a *new* `ProcessDetails` with
   `MadeBorderless = false` and the attempt counter reset.
3. The favorites loop runs the full borderless routine again: `SetWindowLong` ×2,
   `SetWindowPos`, `ShowWindow(Maximize)`, hide taskbar, hide cursor. For Unreal and
   GameMaker windows, the delayed path also waits 4 s.

With **Hide Windows taskbar** turned on, steps 1 and 3 each call
`SystemParametersInfo(SPI_SETWORKAREA, …, SPIF_SENDCHANGE)` once per monitor
(`Manipulation.cs:467-475` and the hide branch). That **sends `WM_SETTINGCHANGE` to every
top-level window on the system**. Showing the taskbar again also sends a few hundred
`WM_MOUSEMOVE` messages to the tray (`RedrawWindowsSystemTrayArea`). Many older games,
emulators and engines show FPS or level names in their title, so this can happen **on every
tick**. The cost lands on other programs and on the game itself, not only on Borderless
Gaming, and the taskbar flickers.

**Fix:** Treat a title change as an *update*. Change `WindowTitle` in place and refresh that
one list item. Prune only when the process has exited or `IsWindow(hwnd)` is false. If a
*Title*/*Regex* favorite stops matching after a rename, handle that explicitly. Simplest:
keep the borderless state, because the window hasn't changed.

**Risk:** Medium. This changes behaviour, so it needs testing with a game whose title changes.

### 3. Window titles: no timeout, overbuilt wrapper, thread leak — **High when a window hangs**

**Evidence:** `TaskUtilities.StartTaskAndWait` (`TaskUtilities.cs:28-71`) wraps a
microsecond Win32 call in `Task.Run` → `StartNew` → `while(!done) await Task.Delay(15)`. The
"timeout" cancels only the *token*; the already-running action keeps going. The action is
`Native.GetWindowTitle` (`Native.cs:217-231`), which uses `SendMessage(WM_GETTEXT)`. That
**blocks until the target window's thread responds**. If a game stops responding, each tick
strands another thread-pool thread (about 1 MB of stack each) for as long as the hang lasts,
and adds 2 s to each pass.

**Fix (changed in revision 2):** Replace `SendMessage` with
`SendMessageTimeout(hwnd, WM_GETTEXT, …, SMTO_ABORTIFHUNG, 200 ms)`. With `SMTO_ABORTIFHUNG`,
the call returns **immediately** for a window that Windows already considers hung, and never
waits longer than 200 ms otherwise. It still returns **exactly the same text as today**, so
saved *Title*/*Regex* favorites keep matching. Then delete the `StartTaskAndWait` wrappers
around title and style reads (`ProcessWatcher.cs:192`, `ProcessDetails.cs:122-132`,
`Native.cs:370`). They protect nothing once the call has a timeout.

_Considered and not recommended for this step:_ `GetWindowText`/`InternalGetWindowText` never
send a message at all, which makes them cheaper. But some programs handle `WM_GETTEXT`
themselves and return a different title than the stored caption, so switching could break
existing Title favorites. `InternalGetWindowText` is also documented by Microsoft as not for
general use. These could be an optional later step, after testing against real favorites.

**Risk:** Low.

### 4. Favorites are re-checked on every tick — **Medium**

**Evidence:** `ProcessWatcher.cs:72-77` calls `RemoveBorder` for every match on every tick:
- If the favorite has **Delay borderless** turned on, `new Task(...).Wait(10s)` waits on a
  task that is **never started**, so it always times out. It blocks a thread-pool thread for
  10 s **on every tick, before** the "already done" check runs. The intended delayed call never
  runs. Instead, the border is removed right after the timeout, so users still see a 10 s
  delay, but it comes from blocking a thread, and it repeats on every tick
  (`ProcessWatcher.cs:95-100`, also `118-123` and `135-139`). _(Wording corrected in phase 2:
  earlier revisions said it applied "without any delay".)_
- The "already done" guard inside `MakeWindowBorderless` (`Manipulation.cs:47-53`) runs only
  *after* `NeedsDelay` (2× `GetClassName`) and costs another `StartTaskAndWait` round trip.
- Once `MadeBorderlessAttempts > 3`, the code never re-applies for that window, even if the
  game legitimately resets its styles later. The cap was meant to stop rapid flip-flopping,
  but it also blocks legitimate re-applies.

**Fix:** At the top of the favorites loop, skip right away when `pd.MadeBorderless` and the
window's styles haven't come back (two inline `GetWindowLong` calls). Make Delay borderless
an actual `await Task.Delay(10 s)`, applied once per window rather than on every tick.

_Corrected in revision 2:_ the first version suggested re-applying on
`EVENT_OBJECT_LOCATIONCHANGE`. That was wrong. A global hook for that event fires on **every
mouse-cursor and caret movement**, which is the last thing to do on a gaming PC, and there's
no WinEvent for style changes. Keep the cheap style check instead, or (in phase 4) hook only
the favorite's process (see #6).

### 5. `O(n²)` scans with a syscall in each step — **Low–Medium**

**Evidence:**
- `ProcessWatcher.cs:184`: `FindIndex` inside `foreach`, and every comparison calls the
  `WindowHandle` getter (`ProcessDetails.cs:45-68`), which runs `HasExited` (OpenProcess) and
  `IsWindow`.
- `Native.cs:437`: `List<IntPtr>.Contains`.
- `ProcessWatcher.cs:216-217`: two LINQ `Select(...).Contains(...)` per candidate.

At 30 windows that's a few hundred cheap syscalls per tick, which is small next to #1. It
matters more on machines with many windows open.

**Fix:** Index tracked windows with a dictionary and cache `HasExited` (it can never go from
true back to false).

**Detail to get right:** `WindowHandle` heals itself. If the original window is gone, it
switches to another window of the same process, so a dictionary keyed by handle would go
stale. Key by the handle the entry was discovered with, and re-key when the getter switches.

### 6. Polling where events are available — **Structural**

`SetWinEventHook` is already used for focus changes. The same API can report
`EVENT_OBJECT_SHOW`, `EVENT_OBJECT_DESTROY` and `EVENT_OBJECT_NAMECHANGE`.

**Proposed design:**
- Do one full `EnumWindows` at startup and on **Full application refresh**.
- After that, react to window events: add on show, update the title on name change, remove
  on destroy, and check favorites only for the affected window.
- Keep a **slow fallback sweep** (for example every 30–60 s) in case an event is missed.
- Coalesce bursts of events (about 100–250 ms) so a game opening 20 windows at launch causes
  one pass instead of 20.

**Details to get right (added in revision 2):**
- **Name-change events are chatty.** System-wide, they fire for every child control and
  every clock or tab title. In the callback, drop anything that isn't
  `idObject == OBJID_WINDOW && idChild == CHILDID_SELF` for a top-level window
  (`GetAncestor(hwnd, GA_ROOT) == hwnd`), as cheaply as possible.
- **Never hook `EVENT_OBJECT_LOCATIONCHANGE` system-wide** (it fires on every mouse move).
  For per-favorite monitoring, `SetWinEventHook` accepts a process ID, so a hook can be
  limited to just the running game.
- **These callbacks run on the UI thread** (hooks are delivered to the thread that
  registered them). Keep the handler tiny and queue the real work.
- **Process exit:** `Process.Exited` needs a process handle, which a protected game may
  refuse. Window-destroy events plus the fallback sweep cover that case.
- **Measure the hooks themselves.** The goal is lower total cost than polling.

**Effect:** Idle CPU goes to effectively zero, and favorites apply in milliseconds instead of
up to 3–10 s later.

**Risk:** Medium/High. This is the largest change, and some old games create their main
window in unusual ways, which is why the fallback sweep stays.

### 7. The foreground hook does heavy work on the UI thread — **Medium/Low**

**Evidence:** `ForegroundManager.WinEventProc` (`ForegroundManager.cs:27`) runs on **the UI
thread** for every focus change, because the hook was registered from `Main`. On each focus
change it:
- Builds a `ProcessDetails`: `GetProcessById` and a `WM_GETTEXT` with no timeout. A hung
  foreground window can **freeze the Borderless Gaming UI**.
- Calls `fav.Matches` → `ProcessName` → a whole-system snapshot. This happens only when a
  *MuteInBackground* favorite is running.
- Calls `IsMuted`/`MuteProcess`. Each call rebuilds `MMDeviceEnumerator`, the default
  endpoint and the session manager, and lists every audio session (`VolumeMixer.cs:64`).
  When the mute state changes, that happens **3 times per favorite**
  (`IsMuted` → `Mute/UnMuteProcess` → `IsMuted` → `SetApplicationMute`).

**Fix:** Return immediately when no running favorite has `MuteInBackground`. Reuse the cheap
name lookup from #1 and the timeout title read from #3. Look up the audio session once per
event.

### 8. Smaller items — **Low**

- `ProcessDetails.ToString()` runs every time the ListBox repaints. With "view all process
  details" turned on, it calls `GetWindowLong` ×2 and the `WindowHandle` getter per item per
  paint. Compute the display string when the data changes.
- `Config.IsHidden` (`Config.cs:96-99`) calls `ToLower()` and runs two linear scans on every
  call. Use a `HashSet<string>` and rebuild it when the hidden list changes.
- `HandleProcessChange` uses two synchronous `Invoke`s per change. Use `BeginInvoke` and batch
  each pass's changes into one `BeginUpdate`/`EndUpdate`.
- `Watch` is `async void` started with `TaskCreationOptions.LongRunning`. The dedicated
  thread exits at the first `await`, so the option does nothing, and any exception that
  escapes would crash the process.
- **Dead code:** `Windows/Windows.cs` (an unused copy of `QueryProcessesWithWindows`) and
  `Extensions/ProcessExtensions.cs` (a `PerformanceCounter`-based `Parent()`, which is very
  slow and never called).

## Correctness issues found along the way

1. **Likely freeze: Win+F6 on a window that isn't in the list.** The hotkey handler runs on
   the UI thread and calls `Task.WaitAll(_watcher.Refresh())` (`MainWindow.cs:1124`).
   `Refresh()` empties the list, so `UpdateProcesses` treats every window as new, and the
   callback for each one calls `Control.Invoke` (`CrossThreadExtensions.cs:28`). `Invoke`
   waits for the UI thread, and the UI thread is waiting for `UpdateProcesses`, so neither
   can continue. _Repro to confirm:_ focus a window of a hidden program (Chrome, for example)
   and press Win+F6.
2. **Likely freeze: Win+F6 on an Unreal or GameMaker game.** `_watcher.RemoveBorder(pd).GetAwaiter().GetResult()`
   blocks the UI thread (`MainWindow.cs:1139`). For those engines it reaches
   `await TaskUtilities.WaitAndStartTaskAsync(...)` (`Manipulation.cs:370`). That `await`
   tries to resume on the UI thread, which is blocked waiting for it. The codebase uses
   `ConfigureAwait(false)` nowhere. The same pattern exists in the `WindowHandle` getter
   (`ProcessDetails.cs:58`) when "slow window detection" is on and the getter runs on the UI
   thread.
3. **Thread-unsafe `List<ProcessDetails>`.** `Refresh()` clears and refills `Processes` from
   the UI thread while `Watch` is iterating it on a pool thread. `_updateLock` is declared and
   never used. Exceptions this causes are swallowed by `catch { }`.
4. **"Delay borderless" delays by blocking a thread**, and repeats that on every tick. See #4.
5. **Pause automatic processing can't be undone** without restarting the app
   (`MainWindow.cs:161-164`).
6. **Static shared state in `GetMainWindowForProcess`.** `GetMainWindowForProcess_Value` is
   a static written from multiple threads, and `GetMainWindowForProcess_Locker` is never
   used (`Native.cs:55-57`).

## Recommended plan

Ordered so each phase can be shipped and measured on its own, cheapest and safest first.
_Revision 2 moved thread-safety into phase 1, because the new caches would otherwise be
shared between threads without protection. It also moved the hotkey freezes earlier._

| Phase | Changes | Findings | Risk |
|-------|---------|----------|------|
| **0. Baseline** | Profile the current build. Optionally add a few counters (time per tick, number of windows examined, snapshots taken) written to the existing log, so improvements show up without a profiler | — | None |
| **1. Quick wins + safe foundation** | Make the watcher the **only** code that changes `Processes` (Refresh asks it instead of clearing the list directly) · cheap name lookup + caches (#1, with its details) · one `EnumWindows` pass · `SendMessageTimeout` for titles, and remove `StartTaskAndWait` around Win32 reads (#3) · skip favorites already applied (#4) · dictionary/`HashSet` lookups (#5) · dispose discarded `Process` objects · delete dead code | #1, #3, #4, #5, #8, correctness 3 | Low |
| **2. Behaviour fixes** | Title change updates in place (#2) · hotkey stops blocking the UI thread (correctness 1–2) · real Delay borderless · reversible pause · `async Task Watch` | #2, correctness 1, 2, 4–6 | Medium |
| **3. Foreground/mute** | Early exit, one audio lookup per event | #7 | Low |
| **4. Event-driven watcher** | WinEvent hooks with filtering and debounce + slow fallback sweep | #6 | Medium/High |

If anyone you know uses "Hide Windows taskbar" with a game whose title changes, the
title-change fix (#2) can be pulled into phase 1 because it has the biggest payoff for them.
It's in phase 2 only because it changes behaviour.

Expected result after phase 1 (to be confirmed by measurement): per-tick work goes from
"several full system snapshots + dozens of thread-pool tasks" to "one `EnumWindows` and a
handful of cheap `user32` calls."

## Phase 1 — implementation notes

**Status: implemented, compiles, not yet run.** The code compiles against the .NET Framework 4.8
reference assemblies, both projects, C# 7.3: 0 errors, and no new warnings compared with the
unmodified code. It has **not been run**. Win32 behaviour can only be tested on Windows; see the
[Phase 1 test checklist](#phase-1-test-checklist).

### What changed

| Change | Files | Finding |
|--------|-------|---------|
| Process names come from a cache (`ProcessNameCache`). The cache takes **one** snapshot per pass, and only when a new process appears. Windows of hidden processes are rejected with a dictionary lookup, without building a `Process`/`ProcessDetails` or sending `WM_GETTEXT` | `Core/ProcessNameCache.cs` (new), `Core/ProcessWatcher.cs` | #1 |
| One `EnumWindows` pass instead of two. Same windows, same order, no duplicates | `Windows/Native.cs` (`GetCandidateWindows`) | #1 |
| Titles are read with `SendMessageTimeout(SMTO_ABORTIFHUNG)`: same text as before, but it can't block forever | `Windows/Native.cs` (`TryGetWindowTitle`, `GetWindowTitle`) | #3 |
| `StartTaskAndWait` removed. Title, style and main-window reads run inline | `ProcessWatcher.cs`, `ProcessDetails.cs`, `Native.cs`, `TaskUtilities.cs` | #3 |
| A favorite that is already borderless is skipped before `RemoveBorder` (same check `MakeWindowBorderless` makes), so no more 10 s "Delay borderless" wait per tick for a finished window | `ProcessWatcher.cs` (`ApplyFavorites`, `IsAlreadyBorderless`) | #4 |
| Hash sets instead of `FindIndex`/`List.Contains`/LINQ scans. Removal by reference. `HasExited` cached once true. Style checks use a precomputed bit mask instead of boxing `HasFlag` | `ProcessWatcher.cs`, `ProcessDetails.cs`, `Native.cs` | #5 |
| `IsHidden`: lower-cases once, built-in list is a `HashSet` | `Config.cs`, `HiddenProcess.cs` | #8 |
| One pass at a time (`SemaphoreSlim`). Only a pass modifies the list (under a short lock). The UI only reads it | `ProcessWatcher.cs` | Correctness 3 |
| `GetMainWindowForProcess` is synchronous with local state (no shared static) | `Native.cs`, `ProcessDetails.cs` | Correctness 6; also removes the `.GetResult()` freeze in the `WindowHandle` getter (part of correctness 2) |
| `Watch` is `async Task`, and a failed pass no longer kills the loop | `ProcessWatcher.cs` | #8 |
| Dead code deleted | `Windows/Windows.cs`, `Extensions/ProcessExtensions.cs`, csproj | #8 |

### Decisions that differ from the plan

1. **Process names come from `Process.ProcessName` as before, not from
   `QueryFullProcessImageName`.** The cache stores the same value the old code read, so a
   letter-case difference can't break saved Process favorites. That removes the riskiest
   detail of finding #1. The cost: one snapshot per pass *when a new process appears*,
   instead of zero. That's still a large reduction from one snapshot per hidden window per
   tick.
2. **No separate set of rejected windows.** The name cache already makes rejecting a hidden
   window cheap. A separate set would have needed its own invalidation rules (hidden-list
   changes, handle reuse) for little gain.
3. **PID reuse is handled by holding a `SYNCHRONIZE` handle** to each cached process.
   Windows can't reuse a PID while a handle is open. The handle is opened *before* the
   snapshot is read and closed as soon as the process exits or stops showing windows. If a
   process refuses even that handle, its name is used for the current pass only.
4. **A window that doesn't answer the title request is kept, not dropped.** Before, the read
   blocked a thread forever, and the window was then dropped and re-added. Re-adding blocked
   the watcher itself, because the constructor's read had no timeout.
5. **A window that no longer exists is always dropped.** Before, it stayed if its old title
   was empty.
6. **`Refresh()` now reports removals for the entries it clears.** With passes serialized, a
   pass that was already running could add items to the UI list after the UI cleared it, and
   they would then show up twice. Removing an item the list doesn't contain is a no-op.
7. **`Process` objects of pruned windows are not disposed.** The UI or a running
   `RemoveBorder` may still hold them. Hidden windows no longer create `Process` objects at
   all, and the cache's snapshot objects are disposed, which covers the volume that mattered.
8. **The per-tick counters (optional in phase 0) weren't added.** `ProcessNameCache.SnapshotsTaken`
   exists so this can be logged later.

### Not changed in phase 1 (still planned)

- **Title change re-applies the borderless routine** (#2). This changes behaviour, so it's in
  phase 2.
- **The Win+F6 hotkey can still freeze the app** (correctness 1 and 2): it still blocks the UI
  thread on `Refresh()` and on `RemoveBorder` for Unreal/GameMaker windows. Phase 1 doesn't
  make this worse. Before, the same path called `Invoke` while the UI thread waited, which is
  the same deadlock. The fix is planned for phase 2.
- **"Delay borderless" still blocks instead of delaying** on the *first* application (#4).
  Phase 1 only removes the per-tick repeat.
- **Pause automatic processing still can't be undone.**
- The foreground/mute hook (#7). It does get the title timeout for free. _(Done in phase 3.)_

### Phase 1 test checklist

Run on Windows, with Borderless Gaming built from this branch:

1. **List contents:** the process list shows the same windows as the old version: no hidden
   programs (Explorer, Chrome, Steam), no duplicates, new windows appear within a tick, and
   closed ones disappear.
2. **Favorites:** a *Process*, a *Title* and a *Regex* favorite each still apply
   automatically when the game starts. If you have one, include a favorite with "Delay
   borderless" and one for an Unreal or GameMaker game.
3. **Hide this process / Reset hidden processes / Full application refresh:** the list
   updates correctly, with no duplicates.
4. **Hung window:** with the test app from the measurement plan, the Borderless Gaming
   thread count stays flat and the list keeps updating.
5. **CPU:** compare idle CPU % (minimized to tray, game and browser running) with the
   previous version over 5 minutes.
6. **Slow window detection on:** repeat 1 and 2.

## Phase 2 — implementation notes

**Status: implemented, compiles, not yet run.** Both projects compile against the .NET
Framework 4.8 reference assemblies with 0 errors and no new warnings. The Windows CI build
produces a test zip. Not run on Windows yet; see the
[Phase 2 test checklist](#phase-2-test-checklist).

### What changed

| Change | Files | Finding |
|--------|-------|---------|
| **A title change updates the entry in place.** The watcher reports `ProcessChange.Updated`, and the UI re-sorts that one item and keeps it selected. The borderless state, the taskbar and the cursor are left alone. Before, the entry was removed and re-created, which re-ran the borderless routine and toggled the taskbar on every tick | `Core/ProcessWatcher.cs` (`CheckTrackedWindow`, `ProcessChange`), `Forms/MainWindow.cs` (`HandleProcessChange`) | #2 |
| The watcher remembers which favorite it applied (`ProcessDetails.AppliedFavorite`). When the window closes, that favorite's taskbar and cursor changes are undone even if the title no longer matches a *Title*/*Regex* favorite | `ProcessWatcher.cs` (`HandlePrunedProcess`), `Models/ProcessDetails.cs` | #2 |
| **Win+F6 no longer blocks the UI thread.** It runs asynchronously, and presses are queued in order. Fixes both freezes: a window not in the list, and Unreal/GameMaker windows | `Forms/MainWindow.cs` (`ToggleBorderlessForWindow`, `WndProc`) | Correctness 1, 2 |
| **"Delay borderless" no longer blocks.** The watcher applies such a favorite once the window has been known for 10 s, and skips it on earlier ticks. The `RemoveBorder*` methods use `await Task.Delay` instead of `Wait()` on a task that was never started | `ProcessWatcher.cs` (`ApplyFavorites`, `RemoveBorder*`) | #4, correctness 4 |
| **"Pause automatic processing" can be undone.** Unchecking the menu item resumes automatic processing. The flag is `volatile`, because the UI sets it and the watcher thread reads it | `Forms/MainWindow.cs`, `ProcessWatcher.cs` | Correctness 5 |

### Decisions and behaviour changes

1. **"Same window" means the original window handle still exists.** A title change counts as
   an update only if `WindowHandle` is still the handle the entry was created for. If the
   original window was destroyed and the entry had switched to another window of the same
   process (the existing self-healing in `ProcessDetails.WindowHandle`), a title change is
   treated as a new window, as before. That avoids carrying the "already borderless" state
   over to a window that never had its border removed.
2. **The timing of "Delay borderless" changes slightly.** It's now measured from when the
   window was first seen, and checked on each tick: the favorite applies **10–13 s** after
   the window appears (10–20 s with slow window detection) instead of exactly 10 s. In
   exchange, the loop no longer stalls for 10 s, so other favorites and list updates keep
   running during the delay. A **Full application refresh** restarts the 10 s for windows
   that haven't been made borderless yet.
3. **The UI keeps the item selected across a title change.** Before, the selection was lost
   because the item was removed. The list is sorted, so the item is removed and re-added
   rather than replaced in place, which keeps it in sorted order.
4. **Window title favorites:** a window that matched a *Title* favorite and was then renamed
   stays borderless, with its taskbar and cursor settings, until it closes. Before, the
   rename showed the taskbar and cursor again while the border stayed removed. A window that
   is renamed *to* a favorite's title is picked up on the next tick, as before.
5. **Hotkey errors are swallowed.** Before, an exception in the hotkey handler surfaced as
   the WinForms unhandled-exception dialog, because it was thrown inside `WndProc`. Now it's
   ignored, like the rest of the watcher code.
6. **Version stays 9.7.0.** Nothing has been released, so the Phase 2 build is still 9.7.0.
   Each CI zip is named with its commit (`BorderlessGaming-9.7.0-<commit>`), so builds can be
   told apart.

### Phase 2 test checklist

1. **Title-change game:** add a favorite (ideally with "Hide Windows taskbar") for a game or
   test app whose title changes every second. The window should stay borderless, the
   taskbar should stay hidden without flickering, and the list entry should update its text
   in place. When the game closes, the taskbar should come back.
2. **Win+F6 on a window that isn't listed** (for example Chrome): the app should not freeze.
   For a hidden program, nothing happens, as before.
3. **Win+F6 on an Unreal or GameMaker game:** the border is removed after about 4 s and the
   app stays responsive. Pressing Win+F6 again restores it.
4. **Delay borderless:** a favorite with this option applies about 10–13 s after the game
   window appears. Other windows keep updating in the list meanwhile.
5. **Pause automatic processing:** check it, start a favorite game, and it is *not* made
   borderless. Uncheck it, and it is made borderless within a tick.
6. **Regression check:** repeat the Phase 1 checklist.

## Phase 3 — implementation notes

**Status: implemented, compiles, not yet run.** Both projects compile against the .NET
Framework 4.8 reference assemblies with 0 errors and no new warnings. Not run on Windows yet;
see the [Phase 3 test checklist](#phase-3-test-checklist).

### What changed

| Change | Files | Finding |
|--------|-------|---------|
| **The foreground hook returns immediately when no running favorite uses "Mute in background".** That's the usual case. Before, every focus change built a `ProcessDetails` (`GetProcessById` plus a title read) before checking | `Windows/ForegroundManager.cs` | #7 |
| **The process name and title are read only when a favorite needs them.** The name is read only if some running mute favorite is a *Process* favorite; the title only if one is a *Title* or *Regex* favorite. The name comes from a small cache (one snapshot the first time a process comes to the foreground, then free while it runs) instead of `ProcessName` on a new `Process` object (one snapshot on **every** focus change). The title uses the phase 1 timeout read | `ForegroundManager.cs`, `Core/ProcessNameCache.cs` (`GetOrResolve`, `Clear`), `Models/Favorite.cs` (`Matches(name, title)`) | #7, #1 |
| **The audio sessions are walked once per focus change.** `VolumeMixer.ApplyMuteStates` takes the wanted state for every process and sets it in a single pass over the sessions. Before, each favorite cost 1–3 full lookups (device enumerator, endpoint, session manager, session walk) | `Windows/Audio/VolumeMixer.cs`, `ForegroundManager.cs` | #7 |
| The "Mute in background" menu item uses the same single pass (`Native.MuteProcess` / `UnMuteProcess` did 2 lookups each) | `Windows/Native.cs` | #7 |
| **The watcher passes the cached process name to each new list entry** (`ProcessDetails.KnownBinaryName`). Before, the first `Favorite.Matches` call on a new entry read `ProcessName`, which cost one snapshot per new window | `Core/ProcessWatcher.cs`, `Models/ProcessDetails.cs` | #1 (follow-up) |

### Decisions and behaviour changes

1. **Same outcome, same order.** Favorites are checked in the same order with the same
   matching rules. A matching favorite unmutes the foreground process; a non-matching one
   mutes its own game. The wanted states go into a dictionary, so if two favorites disagree
   about one process, the later favorite wins. The old code ran the calls one after another,
   so the later call won there too.
2. **The same audio rules.** Only the default playback device (multimedia role), and only the
   first audio session of each process, are touched, as before. `SetMute` is called only when
   the state actually differs, as before. A process with no audio session is skipped quietly.
3. **No separate name lookup type.** `ForegroundManager` uses its own `ProcessNameCache`
   instance; the watcher keeps its own. They run on different threads (UI vs. watcher), and
   the cache isn't thread-safe, so each has one owner. This needed one small API
   (`GetOrResolve`) rather than a second cache class.
4. **Handles held by the foreground cache.** Like the watcher's cache, each name is held with
   a `SYNCHRONIZE` handle so the PID can't be reused. The cache drops processes that exited on
   each focus change. It's emptied when it reaches 64 entries, and whenever no "Mute in
   background" favorite is running. A process that refuses even a `SYNCHRONIZE` handle (rare)
   isn't cached, so it costs one snapshot each time it comes to the foreground, the same cost
   as before.
5. **No `Process` object for the foreground window.** The hook now matches on the name and
   title directly (`Favorite.Matches(name, title)`), so it no longer calls `GetProcessById`.
   One edge case changes: if the foreground process exits in the instant between the focus
   change and the check, the old code gave up (GetProcessById threw). The new code also gives
   up when it needs the name. With only *Title*/*Regex* favorites it goes on with an empty
   title, which matches nothing, so the running games are muted. In practice that's what
   should happen anyway, since that window isn't the game.
6. **`Matches(ProcessDetails)` is unchanged** and still reads the name only for *Process*
   favorites. The new overload copies its three lines rather than calling into it, because
   building both values up front would cost a name lookup even for *Title* favorites.

### Phase 3 test checklist

1. **Mute in background:** set a favorite to "Mute in background" and start the game with
   sound playing. Alt-Tab to another window: the game goes silent in the Windows volume
   mixer. Alt-Tab back: the sound comes back. Try it with a *Process* favorite and with a
   *Title* favorite.
2. **Two favorites:** with two muted-in-background games running, focusing one mutes the
   other.
3. **Menu item:** toggling "Mute in background" from a favorite's context menu mutes and
   unmutes a running game immediately, as before.
4. **No favorites with the option:** focus changes should cost nothing. In Process Explorer,
   Borderless Gaming's CPU should stay at about 0 while you switch windows quickly.
5. **Handle count:** with a mute favorite running, switch between a dozen apps and close some
   of them. Borderless Gaming's handle count should settle, not keep growing.
6. **Regression check:** repeat the Phase 1 and Phase 2 checklists.

## Phase 4 — implementation notes

**Status: implemented, compiles, not yet run.** Both projects compile against the .NET
Framework 4.8 reference assemblies with 0 errors and no new warnings. Not run on Windows yet.
This is the riskiest phase, so the
[Phase 4 test checklist](#phase-4-test-checklist) matters most.

### What changed

The watcher no longer runs a full pass every 3 seconds (10 with slow window detection). It
now sleeps until something happens:

| Trigger | When the pass runs | Why |
|---------|--------------------|-----|
| A top-level window is shown or uncloaked (system-wide hook) | After a 250 ms debounce, at most once a second | A new game window. The debounce turns a burst of windows at launch into one pass |
| A tracked window is destroyed (hook per tracked process) | Same | A window closed; its favorite's taskbar/cursor changes are undone |
| A tracked process exits (thread-pool wait on a `SYNCHRONIZE` handle) | Same | Backup for the destroy event; no CPU while waiting |
| A favorite is added or edited (`Config.FavoritesChanged`), or "Pause automatic processing" is unchecked | Same | There's no tick to pick these up any more |
| A tracked window is renamed (hook per tracked process) | No sooner than 3 s (10 s) after the previous pass | Games that show FPS in the title rename it constantly; this costs no more than before |
| After any event pass | One follow-up pass 3 s (10 s) later | For windows that set their size or style after they're shown |
| Nothing happens | A fallback sweep every 30 s | In case an event was missed |

Separately, **windows that match a favorite are re-checked every 3 s (10 s)**. That's only the
favorite check (`ApplyFavorites`: a match test and two `GetWindowLong` calls per window), not a
pass. A game that puts its border back is still fixed as quickly as before.

| Change | Files |
|--------|-------|
| New: window event hooks with the filtering below | `Core/WindowEventSource.cs` |
| New: process exit notification | `Core/ProcessExitNotifier.cs` |
| New scheduling loop: `Watch`, `NextPassDue`; `ApplyFavorites` returns when to check again; `UpdateProcesses` publishes what's tracked | `Core/ProcessWatcher.cs` |
| `Config.FavoritesChanged` event, raised by `AddFavorite` | `Models/Config.cs` |
| `UnhookWinEvent` and an `OpenProcess` overload that returns a waitable handle | `Windows/Native.cs` |

### Decisions and behaviour changes

1. **Event filtering, cheapest first.** System-wide events are noisy. The callback drops
   anything that isn't a whole window (`OBJID_WINDOW`, `CHILDID_SELF`). Destroy and rename
   events then need a hash-set hit on a tracked window handle. Show events then need a
   top-level window (`GetAncestor`) whose class isn't tooltips, menus, menu shadows, combo-box
   lists or XAML popups. Borderless Gaming's own windows are skipped by the system
   (`WINEVENT_SKIPOWNPROCESS`). The callback only sets a flag; all real work stays on the
   watcher thread.
2. **Destroy and rename hooks are per tracked process, not system-wide.** System-wide, every
   renamed or destroyed control in every program (clocks, progress bars, browsers, Task
   Manager) would be delivered to Borderless Gaming only to be thrown away, which could cost
   more than the polling it replaces. Show events have to be system-wide, because a new window
   can come from any process. The per-process hooks are registered on the UI thread (hooks are
   delivered to the registering thread), posted there after a pass when the set of tracked
   processes changes.
3. **Not hooked: `EVENT_OBJECT_LOCATIONCHANGE`** (it fires on every mouse move). That's why the
   favorite re-check keeps the old 3-second interval rather than reacting to style changes.
4. **No regression in the worst case:**
   - Event passes are limited to one per second.
   - Rename-driven passes are limited to the old interval.
   - If the hooks can't be registered, the watcher polls exactly as before.
   - A pass itself is cheap since phase 1: one `EnumWindows` and a few calls per new window.
5. **Delay borderless now fires at 10 s.** The watcher wakes up exactly when the delay ends,
   instead of on the next tick (10–13 s since phase 2).
6. **Windows found only by the sweep.** A window that appears without a show event (unusual),
   or that's filtered as noise, is found by the follow-up pass or the 30-second sweep, instead
   of within 3 s. Tooltips and menus are the expected cases, and they're never games.
7. **Paused with the window hidden.** The pass returns early, as before. While it does, the
   watcher keeps checking at the old interval, so the list fills in as soon as the window is
   shown.
8. **Constants** (in `ProcessWatcher`): sweep 30 s, debounce 250 ms, minimum gap between event
   passes 1 s. They're easy to tune once measured.

### Phase 4 test checklist

1. **Launch a favorite game:** it should go borderless almost immediately (well under 3 s),
   unless it uses "Delay borderless", which should now be about 10 s.
2. **Close the game:** with "Hide Windows taskbar", the taskbar should come back within about
   a second.
3. **Idle CPU:** with Borderless Gaming in the tray and no game running, CPU should be about 0
   in Process Explorer, with no periodic spikes every 3 s. Leave it for 5 minutes and check
   that the thread and handle counts stay flat.
4. **While gaming:** CPU should stay at about 0, with a tiny favorite re-check every 3 s.
5. **Window list:** open and close a few normal programs with the main window visible. They
   should appear and disappear in the list within about a second. Renaming (for example,
   switching browser tabs) should update the list entry within about 3 s.
6. **Add a favorite** for a running game: it applies right away. Toggle an option on a favorite
   (for example "Hide mouse cursor") and check that nothing breaks.
7. **Pause automatic processing**, start a favorite game (not made borderless), then uncheck
   it: the game is made borderless right away.
8. **A game that resets its border** (for example after changing resolution in its options):
   the border is removed again within about 3 s, as before.
9. **Old or unusual games** (the reason the sweep exists): check that they're still picked up,
   even if it takes up to 30 s. If one takes that long, tell me which game. It probably shows
   its window in a way that doesn't fire a show event, and the filter can be adjusted.
10. **Regression check:** repeat the Phase 1–3 checklists.

## Measurement plan

Run these on Windows with a typical setup: the game running as a favorite, a browser and
Steam open, and Borderless Gaming minimized to the tray. Run them before and after each phase.

1. **Process Explorer / Task Manager:** average CPU % over 5 minutes, thread count, and
   handle count. Thread count rising over time is the hung-window leak from #3.
2. **PerfView** (`PerfView collect /CircularMB=500 /ThreadTime`) for 60 s. Look at CPU
   stacks under `ProcessWatcher.UpdateProcesses` and `NtProcessInfoHelper.GetProcessInfos`,
   and at the GC heap allocation view.
3. **Hung-window test:** open a small test app that blocks its UI thread with
   `Thread.Sleep(Infinite)` after showing a window. Watch the Borderless Gaming thread count
   for 2 minutes.
4. **Title-change test:** add a favorite with "Hide Windows taskbar" for a window whose
   title updates every second (a test app or a game with an FPS title). Watch for taskbar
   flicker, and check CPU in *other* processes (Explorer in particular).
5. **Hotkey freezes:** press Win+F6 on (a) a Chrome window and (b) an Unreal or GameMaker
   game. Check whether the Borderless Gaming window still responds.

## Change log

**Revision 2 (second pass over every claim):**
- **New:** two likely UI freezes from the Win+F6 hotkey (correctness 1–2), and the
  system-wide `WM_SETTINGCHANGE` broadcast caused by the title-change bug with "Hide taskbar"
  (now #2, moved above the title-read issue).
- **Severity corrected:** the title-read wrapper (now #3) costs little CPU in steady state.
  It's high-severity only because of the thread leak when a window hangs. The `O(n²)` scans
  (#5) went from Medium to Low–Medium. "Dozens" of hidden windows was softened to an
  estimate of 5–20+.
- **Fix changed:** titles are now read with `SendMessageTimeout(SMTO_ABORTIFHUNG)` instead of
  `GetWindowText`/`InternalGetWindowText`, so existing Title/Regex favorites keep matching.
- **Fix retracted:** re-applying on `EVENT_OBJECT_LOCATIONCHANGE` (it fires on every mouse
  move).
- **Risks added:** PID and window-handle reuse, processes that refuse `OpenProcess`, exact
  letter case in process names, the self-healing `WindowHandle` vs. a handle-keyed
  dictionary, chatty name-change events, and hook callbacks running on the UI thread.
- **Plan reordered:** a single owner for the process list moves into phase 1, ahead of the
  caches. The hotkey freezes join phase 2. A freeze test was added to the measurement plan.
