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
framework adds cost without adding anything. Everything is drawn with Direct2D/DirectWrite.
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
  Win10 `supportedOS`). Direct2D renders into a premultiplied DIB that `UpdateLayeredWindow`
  presents. Antialiased corners and the soft shadow are therefore real transparency.
* The render target uses **software rasterisation by default**. It measured 2× faster p50,
  14× better p99, about 3× less memory and zero idle CPU compared with a GPU target, which pays a
  GPU→CPU readback every frame. Set `OPENFENCES_RENDER=hardware` to compare.
* **One `ID2D1DCRenderTarget` is shared by every fence.** Fences render one after another on the UI
  thread by rebinding the target to their own DIB, so icon bitmaps, the wallpaper backdrop, brushes
  and text formats exist once in total, not once per fence.

### Acrylic without DWM

Layered child windows get no DWM blur, and the system backdrop for an inactive window is flat
anyway. `WallpaperComposer` reproduces what Explorer paints: wallpaper per monitor via
`IDesktopWallpaper`, Fill/Fit/Stretch/Center/Tile/Span, and the background colour. It builds this
at ¼ resolution, applies a 3-pass box blur (≈ Gaussian), and runs once per wallpaper change in
about 80 ms on a background thread. Each fence paints that image through a screen-aligned bitmap
brush, then adds tint, luminosity noise and a hairline stroke: the Fluent acrylic recipe.
**The result is opaque**, which is what makes icon parking (below) safe even in the fallback mode.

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
* Measured with `storetest.ps1` on Windows 11 26200: across three refreshes (F5) the fenced file
  appeared 0 times, polling the list-view item count continuously. A forced kill left the file in
  storage, and the next start resumed it. A drop from a folder landed in storage without ever
  appearing on the desktop.

### 3.2 Icon parking (fallback)

Items that can't be moved are parked off-screen: Public Desktop shortcuts (admin rights
needed), virtual items such as This PC or the Recycle Bin, and files in use (retried by the
audit). Parking talks to Explorer's live view through the documented route:

```
IShellWindows.FindWindowSW(SWC_DESKTOP) → IServiceProvider(SID_STopLevelBrowser)
  → IShellBrowser.QueryActiveShellView → IFolderView2
```

* `SelectAndPositionItems(SVSI_POSITIONITEM)` moves the real icon **off-screen**. This was
  measured on Windows 11 26200 with `--probe-park`. With auto-arrange and align-to-grid **off**,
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
5. Test, benchmark and diagnostic modes never write the user's layout or change Explorer
   settings, and `OPENFENCES_DATA_DIR` isolates them completely.
6. Deleted items are **not** removed from their fence. Apps that save via delete+rename would
   otherwise lose fence membership. Missing items are simply not drawn.
7. Never let an exception unwind through `WndProc`. It runs on a thread whose input queue is
   attached to Explorer's.
8. **Never copy, never overwrite.** Moves into and out of storage are same-volume renames
   (`MoveFileExW` without `MOVEFILE_COPY_ALLOWED`). A clash gets `name (2)`. The only deletion
   is an updated shortcut replacing its predecessor, and that one goes to the Recycle Bin.

## 4. Threads

| Thread | Apartment | Work |
|---|---|---|
| UI | STA (OLE) | message loop, all windows, D2D rendering, in-proc shell calls, drag & drop |
| `DesktopBridge` | STA | every IFolderView2 call (cross-process into Explorer) |
| `IconLoader` ×2–4 | STA, normal priority | `IShellItemImageFactory` (thumbnails can be slow). Shared LIFO queue, so visible icons load first and one slow provider doesn't block the rest |
| `Wallpaper` | STA, below-normal priority | `IDesktopWallpaper` + WIC decode + blur |

Async results come back to the UI thread through `Win32SyncContext`, a `SynchronizationContext`
that posts to the host window, so UI code uses plain `await`.

## 5. Performance budget

* **Start-up (measured, 33 fenced items, NativeAOT):** process start → fence windows 0.17 s →
  stored items with cached icons painted 0.27 s → Explorer's desktop read 0.30 s → all icons
  re-extracted 0.55 s. Stored items and the icon cache (`iconcache.bin`) need no answer from
  Explorer, so the fences are complete even while Explorer is still busy after sign-in.
* **Start with Windows is a sign-in task**, not a Run entry. Explorer launches Run entries late and
  serially (measured: 37 s after the desktop appeared, 11th of 12 user entries). A per-user
  `LogonTrigger` task starts at once and needs no admin rights. Because it can run before
  Explorer has a desktop, start-up waits for the desktop window and retries the first snapshot.

* **Idle: effectively zero** when every fenced item is stored. The 3 s audit returns at once when
  nothing is parked; measured 0–16 ms of CPU over 30 s, with about 21–26 MB private memory.
  With parked items (Public Desktop shortcuts, virtual items, files in use) the audit costs about
  0.1 % of one core.
* **Rendering** (`--bench`, software render target): 0.8 ms per frame to rasterise, about 0.4 ms
  of managed draw calls, 120 B allocated per frame and no garbage collection. Rendering happens only on change. The animation timer runs only while a
  scroll or roll-up animation is moving, and stops as soon as it settles.
* Rendering cost scales with *visible* items: off-screen cells are culled before any draw call.
* Saves are debounced (600 ms) and atomic (temp file + replace). Refreshes are debounced
  (200 ms) and coalesced.
* Shell change notifications (`SHChangeNotifyRegister`) drive item refreshes. Note that Explorer's
  file-system notifications can stop working machine-wide (observed during testing, in every
  folder, with or without OpenFences running). `--probe-notify` detects that state; restarting
  Explorer clears it.

## 6. Where OpenFences already goes beyond Fences

* **Hover-peek**: rest the cursor on a rolled-up fence and it expands, then collapses when the
  cursor leaves. Drag-over expands it too, so you can drop into a rolled-up fence.
* **Magnetic layout**: fences snap to work-area edges and dock beside each other with a consistent
  gap. Hold Alt to place freely.
* **Topology-aware placement**: fences remember their monitor and anchored edges. Docking,
  undocking or changing DPI keeps a right-hugging fence on the right, scaled correctly.
* **Graceful degradation**: quitting leaves the icons arranged as the fences were, instead of
  hiding them or piling them up.
* **Native everything**: the real Explorer context menu (including IContextMenu3 submenus),
  recycle-bin delete with undo, shell rename, cut/copy, thumbnails, keyboard navigation.
* **Read-only self-check**: `OpenFences.exe --diagnose`.

## 7. Roadmap (next slices)

1. Draw a new fence by right-dragging on the desktop. Needs a `WH_MOUSE_LL` hook on its own
   thread; the hit test against cached icon rects keeps the hook callback O(1).
2. Double-click the desktop to hide or show all icons (same hook).
3. Rules: auto-sort new desktop items into fences by type, name pattern or date.
4. Folder portals: a fence that mirrors any folder (`IShellFolder` enumeration + change notify).
5. Desktop pages: swipe between whole fence layouts.
6. Per-fence appearance beyond transparency (shipped in 0.1.1): tint, title alignment. Settings
   window.
7. DirectComposition presenter to replace `UpdateLayeredWindow` copies, for 120 Hz animation.
8. Installer (MSIX), code signing, and win-arm64 builds.
