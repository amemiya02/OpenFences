# OpenFences — Architecture

OpenFences groups desktop icons into translucent, Fluent-styled "fences" on Windows 10/11.
This document records the decisions that shape the code and the invariants it must keep.

## 1. Stack decision

| Option | Verdict |
|---|---|
| **C# 15 / .NET 11, raw Win32 + Direct2D, NativeAOT-ready** | **Chosen.** |
| WinUI 3 / Windows App SDK | Rejected. Each fence would be a top-level XAML island (≈60–100 MB working set, slow cold start), can't be a child of Explorer's desktop view, and DWM system backdrops fall back to a flat colour whenever the window is inactive, which a desktop fence always is. |
| WPF | Rejected. Airspace issues with layered child windows, no AOT, and a heavier runtime for what is a handful of quads and text. |
| C++/WinRT + Direct2D | Equivalent at runtime, but slower to evolve and harder for contributors. NativeAOT gives C# the same deployment story (one native exe, no runtime) with source-generated interop. |

The UI is roughly 30 rounded rectangles, some text and some bitmaps per fence, so a retained-mode
framework adds cost without adding anything. Direct2D and DirectWrite draw each text and shape once; a
frame is then put together from these pictures (§2).
P/Invoke uses `[LibraryImport]` and COM uses `[GeneratedComInterface]`/`[GeneratedComClass]`, so
the build has no runtime marshalling stubs and `IsAotCompatible` reports **zero warnings**.

## 2. How fences live on the desktop

```
Progman / WorkerW
└── SHELLDLL_DefView                 ← Explorer's desktop view
    ├── SysListView32 (FolderView)   ← the real desktop icons
    ├── OpenFences fence  (WS_CHILD | WS_EX_LAYERED)   ← ours, above the icons
    └── OpenFences fence
```

* Fences are **child windows of `SHELLDLL_DefView`**: they belong to the desktop, survive Win+D,
  never float above applications, and follow the view if Explorer re-parents it (the legacy
  WorkerW layout or a wallpaper engine).
* Each fence is a **per-pixel-alpha layered child** (Win8+ feature, enabled by the manifest's
  Win10 `supportedOS`): `UpdateLayeredWindow` presents a premultiplied bitmap. Rounded corners and the
  soft shadow are therefore real transparency.

### How a frame is painted

* **`FencePainter` puts a frame together from ready-made pictures** (`Renderer` keeps them as tiles: one
  per text, symbol or shape, keyed by everything that decides how it looks). Direct2D only draws a tile the
  first time it is needed. Binding its target to a bitmap costs about a millisecond before the first
  shape, because it copies the whole surface back and forth, so a frame without new tiles leaves it alone.
* `Canvas.Blend` lays the tiles over each other, four pixels at a time (`Vector128`), with the exact
  rounding of `x / 255`. All fences share one canvas, because they are painted one after another on the
  UI thread.
* **Software rasterisation**, not the GPU: a GPU target pays a readback for every layered window. It
  measured 2× slower at the median, 14× slower at p99, and took 3× the memory.
* `FenceView` holds everything a picture depends on, and `FenceMetrics` every distance in it. Hit testing
  uses the same metrics, so what is seen and what is clicked can't differ.
* **Colours come from `Theme` only**, by meaning (surface, hover, selected, stroke …). A test enforces it. The
  text colour is chosen for the wallpaper behind the fence: the theme's own if its contrast is at least
  4.5 : 1 everywhere on it, else black or white, with a halo where the background alone isn't enough.

### Acrylic without DWM

Layered child windows get no DWM blur, and the system backdrop for an inactive window is flat
anyway. `WallpaperComposer` reproduces what Explorer paints: wallpaper per monitor via
`IDesktopWallpaper`, Fill/Fit/Stretch/Center/Tile/Span, and the background colour. It builds this
at ¼ resolution, applies a 3-pass box blur (≈ Gaussian), and runs once per wallpaper change on a
background thread. `Glass` enlarges the part behind a fence, tints it and adds a barely visible grain, which
hides banding: the Fluent acrylic recipe, computed directly so that it keeps up with a fence that is
being dragged. **The result is opaque**, which is what makes icon parking (below) safe even in the fallback mode.

## 3. Keeping fenced items off the desktop

### 3.1 Storage folder (primary, since 0.1.4)

Explorer's desktop shows every item in the Desktop folder. Any icon that is only *positioned*
off-screen is pulled back into view by a refresh or by auto-arrange, before anything outside
Explorer can react. Parking therefore can't reach zero flashes (v0.1.3 measured 126–229 ms).
Since 0.1.4, a fenced **file** leaves the Desktop folder instead.

* `DesktopStorage.MoveIn` uses `MoveFileExW` **without** `MOVEFILE_COPY_ALLOWED`, so it is a
  rename on one volume and never a copy. The storage folder is `%USERPROFILE%\OpenFences Storage`,
  visible so users can find their files. When that is on another volume than the Desktop, or the
  Desktop is OneDrive-synced, it is a Hidden+System `Desktop\.OpenFences` instead.
* An explicit `SHChangeNotify` (DELETE + CREATE, `SHCNF_FLUSHNOWAIT`) tells Explorer. File-system
  notifications are not reliable on every machine (measured); explicit ones are.
* **Identity follows the file.** A fence entry is the desktop path while the item is on the
  desktop, and the storage path while it is stored. A new desktop file that shares a name with a
  stored one is therefore never mistaken for it.
* Never silently overwrite: background moves pick `name (2).ext` on a clash. Interactive drops from
  the desktop into a fence prompt **Replace** (old item recycled reversibly) / **Keep both** / **Skip**.
* Exit moves everything back, rewrites fence entries to desktop paths, then lays the icons out
  where the fence was. On log-off with *Start with Windows* enabled (sign-in task or legacy Run
  key for this exe, not disabled, and not a Restart Manager `ENDSESSION_CLOSEAPP`), items stay
  stored, so there is no flash at the next sign-in.
* A file open in another program can't be renamed. Membership only changes for items that
  really moved, so nothing is ever left stored without a fence entry. At log-off a stuck file is
  retried on `WM_ENDSESSION`; if it is still stuck, a `RunOnce` entry runs `--restore-storage` at
  the next sign-in.
* Startup reconciles storage. An unclaimed file whose desktop-path entry still exists (a crash
  between the move and the save) is re-attached to that entry. Anything else unclaimed goes back
  to the desktop. Names claimed by any fence entry are never reused for a new item.
* While OpenFences runs, a file in storage that no fence claims can't be seen anywhere: a drop whose
  Replace/Skip question stayed open for longer than the drop is followed, or an export saved next to a
  fenced document. Once it is closed and unchanged for about 10 s (`LostFiles`, `StrayFinder`), it is **added to a
  fence where it lies**: the fence of its drop, else one with an item it belongs to (`app.db-wal` beside
  `app.db`), else the first one. It is never moved, because the program that wrote it may save to the
  same path again. Only without any normal fence does it go to the desktop (a folder with more than 300
  entries not even then, it waits for the exit). Partial downloads, hidden files and `~$` files
  are skipped, and in synced storage so is everything that wasn't dropped in this session: another PC may
  have it in a fence.
* A rename is followed only if the old path is gone, or if only upper and lower case change.
  Programs that keep a backup by renaming (`x.blend` → `x.blend1`) would otherwise pull the fence entry
  away from the document. If the old path comes back within 3 s, the entry returns to it.
* A new file in storage belongs to the newest waiting drop that predicted its name (or its
  "Keep both" name), else to the newest drop. A drop that has waited for more than 30 s, or is over,
  takes only names it predicted. A drop that couldn't predict any (a mail attachment) takes what is new
  until 3 minutes after it stopped waiting. Lock and temp files are only taken if they were predicted.
* An exit sets `returningFiles` in the layout before the first file moves and clears it with the last
  save. If the process is killed in between, the next start follows each file to where it is now.
* All storage moves and their fence-entry updates run under one lock, which they share with
  `EmergencyRestore`, so a crash on another thread can't interleave with them. The layout is saved
  right after every move.
* The fence resolves stored items itself (`SHParseDisplayName` on the storage path). Shell
  operations on them (context menu, drag data object, rename) bind the item's parent folder
  (`ShellOps.WithFolder`), because a stored item is not a child of the desktop root.
* External drops are forwarded to the **storage folder's** own drop target
  (`IShellFolder.CreateViewObject(IID_IDropTarget)`), so dropped items never touch the desktop.
* A shortcut (`.lnk`/`.url`) recreated on the User or Public Desktop by an installer or updater
  replaces its matching fenced shortcut (by name, version-bumped name, or resolved target + args,
  recycling the old stored copy).
* Measured with a script on Windows 11 26200 (0.1.4): across three refreshes (F5) the fenced file
  appeared 0 times, polling the list-view item count continuously. A forced kill left the file in
  storage, and the next start resumed it. A drop from a folder landed in storage without ever
  appearing on the desktop.
* **Portals are outside all of this.** A portal owns no files (§3.3). Entries found in a portal's
  item list (an edited or damaged layout) are dropped before reconciling.

### 3.2 Icon parking (fallback)

Items that can't be moved are parked off-screen: Public Desktop shortcuts (admin rights
needed), virtual items such as This PC or the Recycle Bin, and files in use (retried by the
audit). Parking talks to Explorer's live view through the documented route:

```
IShellWindows.FindWindowSW(SWC_DESKTOP) → IServiceProvider(SID_STopLevelBrowser)
  → IShellBrowser.QueryActiveShellView → IFolderView2
```

* `SelectAndPositionItems(SVSI_POSITIONITEM)` moves the real icon **off-screen**. This was
  measured on Windows 11 26200. With auto-arrange and align-to-grid **off**,
  Explorer keeps any off-screen position indefinitely: (5920,5080), (−1000,−1000) and
  (30000,30000) all held. With align-to-grid **on**, it snaps the icon to the nearest free cell
  instead, so (5920,5080) lands in the bottom-right row.
* Auto-arrange and align-to-grid are therefore switched off while icons are parked. The original
  flags are persisted *before* the change (`LayoutDocument.OriginalFolderFlags`) and restored on
  exit.
* **A desktop refresh (F5, or one Explorer does itself) moves every off-screen icon back into
  view**, whatever the flags (measured). The list view raises a burst of WinEvents while it
  rebuilds (CREATE ×n, DESTROY, REORDER). An out-of-context `SetWinEventHook`, filtered to the
  desktop list view and debounced by 120 ms, triggers an immediate refresh and re-park. Measured
  over three refreshes on a 12-icon fence: icons were visible for 126–229 ms.
* **Parking is enforced, not assumed.** The user or another program can switch alignment back on
  at any time, and moving an icon raises no WinEvent (also measured). So, as a safety net, a
  **3 s audit** reads the flags and every fenced icon's position (one cross-process call each).
  If alignment is back on, it switches it off again; any icon that escaped is parked again.
  Measured cost: about 0.1 % of one core with 12 fenced icons. Recovery after alignment was
  switched on externally took 1.6 s.
* Every park is read back and retried up to three times. There is deliberately **no** "hide
  beneath the fence" fallback: v0.1.1 had one, and it stacked icons visibly on the desktop.
* Icons restored to the desktop (on exit, fence removal or drag-out) go into free slots only,
  never on top of a visible icon (`IconSlots` with an occupancy test).
* All IFolderView calls run on a **dedicated STA thread** (`DesktopBridge`). Every call is a
  cross-process round-trip into Explorer, and a busy Explorer must never stall rendering or input.
  The view is re-acquired automatically after Explorer restarts.
* PIDL identity: desktop children are root-level items, so a desktop-relative child PIDL is also
  a valid absolute PIDL. One byte-copied `Pidl` value is shared by Explorer's view, the in-process
  `IShellFolder`, `ShellExecuteEx`, the image factory and the context menu. Fence membership
  is persisted by **desktop-absolute parsing name** (`C:\Users\…\Desktop\x.lnk`,
  `::{645FF040-…}` for the Recycle Bin), which survives reboots and covers both the user's and
  the public desktop.

### 3.3 Folder portals

A portal is a fence with `FolderPath` set. It shows that folder live and keeps `Items` empty.

* `FolderPortal` only reads the folder. Nothing in it knows about storage or the layout.
* Listing, resolving and watching run on the portal's own STA thread, and its icons come from its
  own `IconLoader`: any of these calls can hang for half a minute on an unreachable server.
* **No handle is kept inside the folder.** A `FileSystemWatcher` on `A\B\C` makes Windows refuse to
  rename `A` or `A\B` (measured). Changes come from `SHChangeNotifyRegister` instead: Explorer holds
  the handle and lets go when the rename goes through the shell. Programs that don't use the shell
  (`ren`, scripts, git) still can't rename a folder above an open portal on a fixed drive. The price is
  speed: a change made outside Explorer shows up after 1-2 s (measured), not at once.
* Changes made in the first few milliseconds after registering are lost (measured), so the portal
  lists once more 2 s later. Every 15 s it also compares the folder's own time, because nobody reports
  a renamed parent, a vanished drive or an Explorer restart.
* Removable and CD drives get no registration, only a new listing every 15 s, so that nothing is in
  the way of "Safely remove".
* A missing folder is reported in the fence and retried every 15 s. While a server hasn't answered for
  20 s, drops, *Open folder* and item commands are refused: each would hang the UI thread.
* Icons of about four screens (at least 100) stay in memory, the least recently drawn go first.
* Up to 2,000 items, folders first, in the fence's sort order. Hidden and system entries are
  skipped, and at most 50,000 entries are considered.
* Drops go to the folder's own drop target, and a drag out is a plain shell drag, so Explorer's
  move and copy rules apply.
* A folder that is, or lies inside, a storage folder can't be shown: a file moved or deleted there
  would vanish from its fence. A portal of a folder above the storage folder doesn't list it.
* A folder that a portal shows, or that contains one, can't be put into a fence: the move would break
  the portal.

### 3.4 Collecting new desktop items

A fence may have a rule: kinds (`ItemKinds`) and/or a name pattern. `AutoCollector` (Core, no file
access) decides; `DesktopCollector` runs it off the UI thread and feeds it what names can't tell.

* Only **new** items are collected. **In doubt an item counts as known and stays on the desktop.**
* Start-up and an Explorer restart disarm the collector. For 15 s, and one more pass, everything on
  the desktop just becomes known.
* `ItemHistory` follows files by volume and file id, so a renamed desktop item, or a file cut from a
  fence and pasted on the desktop, is not new. An item that arrived within the last minute stays new
  when renamed. A file gone for less than 10 s (save by delete and rewrite) is not forgotten.
  The history is kept only while some rule is active.
* Items that OpenFences itself puts on the desktop are marked as known.
* A new item must be unchanged and openable for 2 s (files) or 10 s (folders). Incomplete downloads,
  Office lock files and files with a partial sibling (`x.zip` beside `x.zip.part`) wait. While an item
  stays blocked it is looked at less and less often, from every second to every 30 s.
* A folder with more than 300 entries is never collected: there is no cheap way to tell whether it is
  still being written.
* A name that storage already holds stays on the desktop. An editor that saves to the old desktop path
  would otherwise pile up `notes (2).txt`, `notes (3).txt`.
* Until the collector is armed it also reads the Desktop folders directly, because Explorer's first
  list can be incomplete. While the Desktop folder can't be reached, a pass does nothing.
* Nothing moves while fences are hidden, a mouse button is down or a desktop label is being edited.
* A name-pattern match beats a kind match, then the first fence wins. A folder that a portal shows,
  or that contains one, is never collected.
* Collected items join the fence the same way as dragged ones, so §3.1 and §3.2 apply. On a
  OneDrive-synced Desktop that means the hidden `Desktop\.OpenFences`, which syncs as well: the item
  also leaves the visible desktop of the user's other PCs.
* **Collect matching items now** skips the new-item test, but not the incomplete-file one.

### 3.5 Layout backup

An empty layout makes start-up reconciliation return every stored file to the desktop, so the
layout must not be lost quietly.

* `Save` writes a temp file, flushes it to disk, then replaces `layout.json`.
* Before that, the current `layout.json` gets a second name, `layout.json.bak` (a hard link, so nothing
  is written twice). The backup is therefore the layout before the last save, and there is never a
  moment without a good file. A damaged layout, or one without fences, never becomes the backup.
* A damaged `layout.json` is kept as `layout.json.corrupt` and the backup is loaded instead. A
  missing one is also recovered from the backup. The recovered layout is saved at once.
* The backup may name files in storage that a normal exit has since returned to the desktop. After a
  recovery, such an entry follows its file.
* A `layout.json` that another program has locked is retried for 3 s. If it stays locked, OpenFences
  says so and doesn't start: starting without fences would be worse.

### 3.6 Sandbox mode

Active when both `OPENFENCES_DATA_DIR` and `OPENFENCES_DESKTOP_DIR` are set, so a build can be run
next to a real instance without touching real files.

* The second folder is the Desktop: the snapshot is a listing of it, watched by a
  `FileSystemWatcher`. There is no Public Desktop.
* No parking, folder flags, icon positioning, orphan recovery or WinEvent hook. No registry, sign-in
  task or update check. Storage is inside the data folder unless `OPENFENCES_STORAGE_DIR` is set.
* The single-instance mutex carries a hash of the data folder.
* `SandboxGuard` refuses to start (exit code 3) if a sandbox folder is, contains or lies inside the
  real Desktop, Public Desktop, storage folder or `%LOCALAPPDATA%\OpenFences`, compared after links
  are resolved. The only other argument accepted is `--restore-storage`.

### Invariants (do not break)

1. **No OpenFences process means a normal desktop.** On exit, stored files are moved back,
   every fenced icon is laid out where its fence was, and Explorer's folder flags are restored.
   The one exception is log-off with *Start with Windows* on, where files stay stored until the
   next start. Folder flags are only changed while something is parked, and are restored as
   soon as nothing is. Fence windows are destroyed
   *before* the shutdown blocks on Explorer, so there is no cross-process wait cycle.
2. **Never hand `DROPEFFECT_MOVE` back to Explorer for an adopted icon.** As drag source, Explorer
   would treat it as an unoptimised move and delete the originals. `Drop` reports `DROPEFFECT_NONE`.
3. **Dragging out of a fence onto the bare desktop cancels the OLE drop** (`FenceDropSource`) and
   repositions the icon itself. Letting Explorer's desktop drop target handle it could move a
   Public-Desktop shortcut into the user's Desktop (a UAC prompt) or create "- Copy" duplicates.
   Releases over a desktop drop target (Recycle Bin, desktop folder, or app shortcut — detected via
   `LVNI_DROPHILITED` and `CFSTR_DROPDESCRIPTION`) are not cancelled so Explorer completes the drop
   in one gesture.
4. **Accept whatever drop effect the source allows** for items the fence re-files itself. Special
   shell folders only allow LINK. External drops are forwarded to the storage folder's own drop
   target, then adopted by what *arrives* (`ArrivalMatcher`), never by a guessed file name.
5. Tests, benchmarks and `--diagnose` never write the user's layout or change Explorer
   settings. `OPENFENCES_DATA_DIR` alone redirects OpenFences' own files (layout, log, reports,
   storage), but a normal run still works on the real Desktop. Only sandbox mode (§3.6) isolates
   a run completely.
6. Deleted items are **not** removed from their fence. Apps that save via delete+rename would
   otherwise lose fence membership. Missing items are simply not drawn. (A portal is different: it
   mirrors its folder.)
7. Never let an exception unwind through `WndProc`. It runs on a thread whose input queue is
   attached to Explorer's.
8. **Never copy, never overwrite.** Moves into and out of storage are same-volume renames
   (`MoveFileExW` without `MOVEFILE_COPY_ALLOWED`). A clash gets `name (2)`. The only deletion
   is an updated shortcut replacing its predecessor, and that one goes to the Recycle Bin.
9. **A portal's files are never OpenFences' files.** They are never moved into storage on the
   portal's account, parked, or touched on exit or fence removal. Only the user's own actions
   (drop, drag, rename, delete) change them.
10. **Auto-collect never takes an item that was already there.** In doubt it stays on the desktop.

## 4. Threads

| Thread | Apartment | Work |
|---|---|---|
| UI | STA (OLE) | message loop, all windows, painting, in-proc shell calls, drag & drop |
| `DesktopBridge` | STA | every IFolderView2 call (cross-process into Explorer) |
| `IconLoader` ×2–4 | STA, normal priority | `IShellItemImageFactory` (thumbnails can be slow). Shared LIFO queue, so visible icons load first and one slow provider doesn't block the rest |
| `Wallpaper` | STA, below-normal priority | `IDesktopWallpaper` + WIC decode + blur |
| `OpenFences.Start …` | STA, short-lived | start-up only: layout, fonts and renderer warm-up, storage, icon cache, resolving stored items, and up to 8 `Check` threads for items and shortcut targets |
| `OpenFences.Portal`, one per portal | STA | lists, resolves and watches that portal's folder |
| `IconLoader` ×2, one set per portal | STA | that portal's icons, so a slow folder holds up no other fence |
| thread pool | MTA | the auto-collect pass (opens desktop files), shortcut and icon change checks, cache saves |

Async results come back to the UI thread through `Win32SyncContext`, a `SynchronizationContext`
that posts to the host window, so UI code uses plain `await`.

## 5. Who does what

`FenceManager` starts everything and passes events on; it holds no logic of the parts below. All of them
live on the UI thread unless §4 says otherwise.

| Part | Its one job |
|---|---|
| `Desktop/Workspace` | which item is in which fence and where its file is; every move into or out of storage |
| `Desktop/Adoption`, `DropArrivals` | putting files into fences, with the Replace/Keep both/Skip question; what a drop still has to deliver |
| `Desktop/StorageRecovery`, `LostFiles` | files whose fence entry went missing, at start and while running |
| `Desktop/IconParking`, `DesktopRefreshHook` | everything that moves an icon in Explorer (§3.2) |
| `Desktop/ShortcutUpdates`, `Collecting` | new shortcuts that replace fenced ones; the auto-collect rules |
| `Model/LayoutHistory` | undo: which items were in which fence before an action |
| `Shell/ItemIcons` | the pictures of items: which are wanted, loaded, outdated |
| `Fences/FenceWindow` | one fence's window: mouse, keyboard, menus, drag and drop |
| `Core/*` | rules without Windows: grid, selection, snapping, refresh timing, matching |

**Undo** (`LayoutHistory`) covers moving items into, out of and between fences, sorting, and removing a
fence, for 30 steps of this session. Files that were renamed or moved meanwhile are followed. What the
shell does (deleting, renaming, pasting, dropping files from elsewhere) can't be taken back here; after it,
<kbd>Ctrl</kbd>+<kbd>Z</kbd> does nothing until the next step is recorded, so that it can't take back something
else by surprise. The menu entry, which names the step, still works.

**Questions come before changes.** A message box lets messages in, so anything can happen while it is open,
the end of the session included. `Adoption` therefore asks everything first and then moves the files in one
go, and messages about files in use come after the step that they belong to is recorded.

## 6. Performance budget

* **Start-up runs in parallel.** `StartupPrefetch` begins in `Program.Main`, before the UI exists.
  Right after sign-in nothing is in the file cache, and loading one thing after another on the UI
  thread was slow. Fonts, layout, icon cache, storage, stored items, shortcut checks and wallpaper
  now load side by side, and the UI thread waits only for what it needs next (at most 2 s for the
  shortcut checks, so a dead network share can't hold it). The `Startup:` log line shows when each
  step was ready. Items in the storage folder are parsed relative to their folder, which is much
  cheaper than parsing full paths.
* **Warm start (measured, 33 fenced shortcuts, NativeAOT, sandbox mode, median of 15):** process start →
  fence windows 0.23 s → stored items with cached icons painted 0.24 s → all icons re-extracted
  0.31 s. The build before the parallel start, run alternately on the same PC: 0.29, 0.36 and 0.42 s.
  The first start after sign-in took 4–12 s with the 0.1 versions; 0.2.0 has not been measured there yet. Stored items and the icon cache (`iconcache.bin`) need no answer from
  Explorer, so the fences are complete even while Explorer is still busy after sign-in.
* **Start with Windows is a sign-in task**, not a Run entry. Explorer launches Run entries late and
  serially (measured: 37 s after the desktop appeared, 11th of 12 user entries). A per-user
  `LogonTrigger` task starts at once and needs no admin rights. Because it can run before
  Explorer has a desktop, start-up waits for the desktop window and retries the first snapshot.

* **Idle: effectively zero** when every fenced item is stored. The 3 s audit costs one file system call:
  a file can only get lost when the storage folder changes. Measured with 3,000 fenced files: 2 system
  calls every 3 s (0.2.0: 106), no CPU time. With parked items (Public Desktop shortcuts, virtual items,
  files in use) the audit costs about 0.1 % of one core.
* **Painting a frame** (`tests/OpenFences.Bench`, 560 × 700 px fence, median): 0.30 ms with 12 items,
  0.45 ms with 300, no garbage collection. 0.2.0 needed 3.2 and 3.5 ms on the same PC. Painting happens
  only on change. The animation timer runs only while a scroll or roll-up animation is moving, and stops
  as soon as it settles.
* Only visible items are painted.
* Saves are debounced (600 ms) and atomic (temp file, flush to disk, replace). Refreshes wait for 200 ms
  of quiet, but for no more than 1 s (`RefreshClock`).
* Shell change notifications (`SHChangeNotifyRegister`) drive item refreshes. Note that Explorer's
  file-system notifications can stop working machine-wide (observed during testing, in every
  folder, with or without OpenFences running). Restarting Explorer clears it.

## 7. Where OpenFences already goes beyond Fences

* **Hover-peek**: rest the cursor on a rolled-up fence and it expands, then collapses when the
  cursor leaves. Drag-over expands it too, so you can drop into a rolled-up fence.
* **Magnetic layout**: fences snap to work-area edges and dock beside each other with a consistent
  gap. Hold Alt to place freely.
* **Topology-aware placement**: fences remember their monitor and anchored edges. Docking,
  undocking or changing DPI keeps a right-hugging fence on the right, scaled correctly.
* **Graceful degradation**: quitting leaves the icons arranged as the fences were, instead of
  hiding them or piling them up.
* **Native everything**: the real Explorer context menu (including IContextMenu3 submenus),
  recycle-bin delete with undo, shell rename, cut/copy/paste, thumbnails, keyboard navigation.
* **Read-only self-check**: `OpenFences.exe --diagnose`.

## 8. Roadmap (next slices)

1. Draw a new fence by right-dragging on the desktop. Needs a `WH_MOUSE_LL` hook on its own
   thread; the hit test against cached icon rects keeps the hook callback O(1).
2. Double-click the desktop to hide or show all icons (same hook).
3. Desktop pages: swipe between whole fence layouts.
4. UI Automation, so that screen readers can read fences.
5. Installer (MSIX), code signing, and win-arm64 builds.
