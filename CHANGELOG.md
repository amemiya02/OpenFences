# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

## [0.2.1] - 2026-12-23

### Added
- **Undo.** <kbd>Ctrl</kbd>+<kbd>Z</kbd>, or *Undo: …* in the fence and tray menus, takes back moving items
  into, out of and between fences, sorting, and removing a fence with everything in it: 30 steps, until
  OpenFences exits. Deleted files come back from the Recycle Bin, as before.
- **Paste** (<kbd>Ctrl</kbd>+<kbd>V</kbd>, or the fence menu) puts copied or cut files into a fence.
- **Selection rectangle.** Drag from an empty spot in a fence, as on the desktop.
- Fences scroll while you drag a selection or files to their upper or lower edge.
- **More keys:** <kbd>Tab</kbd> goes to the next fence, <kbd>PgUp</kbd>/<kbd>PgDn</kbd>, <kbd>Ctrl</kbd>+<kbd>Space</kbd>,
  <kbd>Alt</kbd>+<kbd>Enter</kbd> for properties, and <kbd>F2</kbd> renames the fence if no item is selected.
- A portal whose folder is missing shows its path and a *Change folder…* button. A rolled-up fence shows how
  many items it holds.
- **Windows' contrast themes** are followed.

### Changed
- **A fence moves by its title bar.** Its empty space now starts a selection. An empty fence can still be
  dragged anywhere.
- **Shorter menus.** *Appearance* has transparency, colour and icon size, and *Apply to all fences* for all
  three at once. The tray menu's options are under *Settings*.
- **Names stay readable on any wallpaper.** The text turns black or white where the theme's own colour
  has too little contrast, with a halo in transparent fences.
- **Painting a fence takes 0.3 to 0.45 ms instead of 3.2 to 3.5 ms.** Texts and symbols are drawn once and
  then reused.
- **Less work while idle.** With 3,000 fenced files, 2 system calls every 3 s instead of 106.
- **About 20 % less private memory.**
- The names of new files that appear all the time (a sync, an unpacking archive) are shown after 1 s at the
  latest. Every change used to put it off again.
- `openfences.log` starts anew above 1 MB. The previous part is kept as `openfences.log.old`.

### Fixed
- **An arrow key after <kbd>Ctrl</kbd>+<kbd>A</kbd> left everything selected,** so <kbd>Del</kbd> deleted all items instead of one.
- **A name typed for an item or a fence was lost when you clicked in a fence.** It counts now, as in Explorer.
- **Fences shrank a little each time the display scaling changed** and changed back.
- **Replacing a file could leave a copy named `(old)` behind** if OpenFences exited, or the fence was removed,
  while the question was open. No file moves now until all questions are answered.
- **Dragging a selected item with <kbd>Ctrl</kbd> copies it.** It was deselected instead, and nothing was dragged.
- **<kbd>Del</kbd> and other keys worked on the selected items of a rolled-up fence,** where nobody sees them.
- <kbd>AltGr</kbd> + <kbd>A</kbd>, <kbd>C</kbd> or <kbd>X</kbd> type letters on some keyboards, and no longer select, copy or cut.
- Holding <kbd>Enter</kbd> down opened the selected items again and again.
- **<kbd>Ctrl</kbd> + mouse wheel did nothing on touchpads and mice with fine scrolling.**
- <kbd>↑</kbd> in the first row no longer jumps to the first item.

### Removed
- `--bench` and `OPENFENCES_RENDER`. Measuring is in `tests/OpenFences.Bench`, which also makes the README's
  screenshots.
- The undocumented switches `--probe-…` and `--update-now`.

## [0.2.0] - 2026-12-22

### Added
- **Folder portals: a fence that shows any folder, live.**
  - Tray or fence menu → *New folder portal…*. The title has a small folder glyph.
  - The files stay in their folder. OpenFences never moves them into its storage folder, and
    exiting or removing the fence leaves them as they are.
  - Files dropped on a portal go into that folder, with Explorer's usual move and copy rules.
  - Shows up to 2,000 items, folders first. Hidden and system files are left out.
  - If the folder is missing (drive unplugged, server offline), the fence says so and tries again
    every 15 s. Folders on removable drives are read again every 15 s instead of being watched.
  - Its menu has *Open folder* and *Change folder…*. The storage folder can't be shown.
  - Known limit: while a portal is open, Explorer can rename the folders above it, but programs that
    don't go through the Windows shell (`ren`, scripts, git) can't.
- **Fences can collect new desktop items.** Off by default.
  - Fence menu → *Collect new desktop items*: tick kinds (apps and shortcuts, folders, documents,
    pictures, videos, music, archives, other files) or set a *Name pattern…*, for example
    `*.pdf; invoice`.
  - Only new items are collected. What was already on the desktop, or what you take out of a fence,
    stays put. *Collect matching items now* does it once for the existing ones.
  - A name-pattern match beats a kind match.
  - Unfinished downloads and files still open in another program are left alone. Files must be
    unchanged for 2 s and folders for 10 s. Folders with more than 300 entries are never collected.
  - An item whose name is already in a fence stays on the desktop, so saving a collected file to the
    desktop again doesn't pile up `notes (2).txt`.
  - Nothing is collected in the first 15 s after start or an Explorer restart, while fences are
    hidden, while a mouse button is down, or while you are typing a desktop item's name.
- **Type to select:** type a name in a fence, as in Explorer.
- **Sort by name, type or date modified.** A portal remembers the order. An ordinary fence is sorted
  once.
- **Fence colours:** fence menu → *Color*, 8 colours and the default.
- **Simplified Chinese UI.** Follows the Windows language; tray → *Language* switches it.

### Changed
- **Start-up reads from disk in parallel, aimed at slow starts after sign-in.**
  - Fonts, layout, icon cache, storage, items, shortcut checks and wallpaper load side by side from
    process start, instead of one after another on the UI thread.
  - A shortcut to an unreachable server no longer freezes the UI at start.
  - The `Startup:` log line now shows every step.
  - Warm start with 33 shortcuts: items appear after 0.24 s instead of 0.36 s. The gain at a real
    sign-in, where the 0.1 versions took 4 to 12 s, has not been measured yet.
- **The layout file is better protected.**
  - `layout.json` is flushed to disk before it replaces the old one.
  - The version before the last save is kept as `layout.json.bak`. If `layout.json` is damaged or
    missing, OpenFences uses that copy and keeps the damaged file as `.corrupt`.
  - If another program keeps the layout locked at start, OpenFences says so instead of failing
    silently.
  - Before, a damaged layout started empty, which sent every stored file back to the desktop.

### Fixed
- **Reading a shortcut no longer blocks other programs from moving or replacing it.**
- **A shortcut to a network target that is offline is no longer treated as if the target had been
  deleted.**
- **The icon cache is no longer overwritten with a partial set of icons.**
- **Dropped files no longer stay invisible in the storage folder.** OpenFences stopped looking for
  arriving files 30 s after a drop. Now it keeps looking while files arrive, and a file there that is
  in no fence is added to one after about 10 s. This also covers a file that a program saves next to a
  fenced document.
- **A fenced document stays in its fence when a program keeps a backup by renaming it.**
- **Renaming an item with <kbd>F2</kbd> no longer sometimes drops it from its fence.** The file was
  safe, but invisible until OpenFences exited.
- **An exit that is cut off half-way no longer empties the fences.**
- **`--restore-storage` gives files their own names back** when the layout still names their place on
  the desktop. They came back as `name (2)`.
- **Signing out during start-up no longer leaves files in storage** when *Start with Windows* is off.
- **An old desktop shortcut is no longer mistaken for an update of a fenced one** when Explorer lists
  the desktop late after sign-in, or when the fenced shortcut's drive isn't connected.
- **OpenFences registers for desktop changes again after Explorer restarts.**

### For developers
- **Sandbox mode.** With both `OPENFENCES_DATA_DIR` and `OPENFENCES_DESKTOP_DIR` set, the second
  folder is the Desktop.
  - The app never touches the real desktop view, the registry, the sign-in task or updates.
  - It has its own single-instance mutex, so it runs beside a normal instance.
  - It exits with code 3 if a sandbox folder is, contains or lies inside the real Desktop, the
    storage folder or the settings folder.

## [0.1.9] - 2026-12-13

### Fixed
- **Fenced shortcut icons now update immediately after an app overwrites its `.exe` or `.ico` while OpenFences is running.**
  - Windows' `IShellItemImageFactory` caches extracted icons inside `shell32.dll`'s per-process image list for the lifetime of the process, so updating an app in place kept returning the old icon even for newly created shortcuts or after manual refresh.
  - `IconLoader` now extracts icons directly from disk via `PrivateExtractIconsW` (with full alpha premultiplication and legacy `hbmMask` support) for `.lnk` / `.url` shortcuts targeting `.exe` or custom icon files (preserving both positive icon indices and negative resource IDs) as well as direct `.exe` / `.ico` files, falling back to `IShellItemImageFactory` for thumbnails, folders, documents, and virtual shell items.

## [0.1.8] - 2026-12-11

### Fixed
- **Fenced shortcuts now update their icon when an app changes its icon.**
  - Dragging a shortcut out to the desktop and back into a fence no longer reuses a stale cached
    icon under the old storage path (`ReturnToDesktop`, `StoreFencedDesktopItems`, and `AdoptCore`
    all invalidate both the desktop and storage icon cache entries).
  - System icon broadcasts (`SHCNE_ASSOCCHANGED` and global `SHCNE_UPDATEIMAGE`) now clear cached
    icons for stored fence items as well as desktop items.
  - Both live refresh checks and the on-disk startup icon cache (`iconcache.bin`) now track
    changes to a shortcut's target executable and custom icon file (`IShellLinkW.GetIconLocation`
    / `.url` `IconFile=`), not only the `.lnk` file itself.
  - Manual refresh (tray *Refresh desktop icons* or `F5` in a fence) now re-extracts all icons,
    and `Renderer` / `IconCache` icon keys are matched case-insensitively.

## [0.1.7] - 2026-12-10

### Fixed
- **Replaced shortcuts or files no longer vanish from their fence and reappear on the desktop at next sign-in.**
  - When replacing a stored item (`SetAside`), `StorageWatcher` delivered Windows' asynchronous
    `SHCNE_RENAMEITEM` (`item` → `item (old)`) back into `OnShellChange`, which mistook it for a
    user rename and rewrote the fence entry to the recycled `(old)` filename. The real file was
    then left unclaimed in storage and ejected back to the desktop on the next boot.
  - `ShellRenameGuard` now suppresses internal set-aside/rollback renames (including duplicate
    interrupt/shell notifications), ignores cross-folder moves, and rejects stale atomic-save
    renames where the original path still exists while the destination is gone.
  - Startup reconciliation automatically heals layouts already corrupted with dead `(old)` /
    `(old) (2)` entries by re-attaching them to the live item in storage or back from the desktop.
- **Self-update no longer fails with a false "no write access" error or stalls on duplicate dialogs.**
  - Under `NOTIFYICON_VERSION_4`, clicking the tray icon fired both legacy mouse-up and v4
    notification events, opening duplicate menus and allowing stacked update prompts that blocked
    the old process from exiting after the first swap succeeded.
  - Tray handling now responds once per click (`WM_CONTEXTMENU` / `NIN_SELECT` / `NIN_KEYSELECT`)
    with re-entrancy guards across menu, check, prompt, and install; once the new binary is
    launched, the old process removes its tray icon, cancels active menus, and exits cleanly.
  - `Updater.SwapExecutable` falls back to `.old.2`, `.old.3`, … if a leftover `.old` backup is
    locked, rolls back cleanly on copy or launch failure, and cleans up all leftover `.old*`
    backups on both update completion and normal startup.

## [0.1.6] - 2026-12-09

### Fixed
- **Dropping a same-named file into a fence now asks whether to replace it.**
  - Dragging a file or folder from the desktop into a fence that already has an item of the same
    name now opens a native dialog with **Replace** (moves the existing item to the Recycle Bin,
    undoable), **Keep both** (`name (2)`), or **Skip**, with a "Do this for all" option on batch
    drops. Before, it silently renamed the incoming file to `name (2)`.
  - Dropping a same-named file from another folder now lets Windows' Replace/Skip dialog appear as
    a proper foreground window, immediately refreshes the replaced item's icon, and moves it to the
    target fence if it belonged to a different fence.
  - Explicitly dropping a new file that shares a name with a previously deleted item no longer
    inherits a `(2)` suffix or gets hijacked by another fence's stale entry.
- **Dragging an item from a fence directly onto the Recycle Bin now recycles it in one step.**
  - Before, dropping onto the Recycle Bin (or a desktop folder or app shortcut) was treated as a
    release onto the bare desktop, dumping the item outside the fence so you had to drag it a
    second time.
  - OpenFences now checks both the desktop list view's drop highlight (`LVNI_DROPHILITED`) and the
    shell's `DropDescription` so drops onto desktop drop targets complete directly through Explorer,
    and follows up with a refresh so recycled or moved items disappear promptly.
- **Updated app shortcuts recreated on the desktop now reliably replace fenced shortcuts.**
  - Handles shortcuts created in the **Public Desktop** (`C:\Users\Public\Desktop`) as well as the
    user's Desktop (adopting and hiding the Public Desktop shortcut in place while recycling the
    old stored copy, without needing administrator rights).
  - Recognises recreated shortcuts whose bytes are identical to the old one (such as `.url`
    shortcuts and Electron/launcher `.lnk` files) by their newer modification time, while still
    leaving Ctrl+C / Ctrl+V copies untouched.
  - Handles version-bumped shortcut names (e.g. `App 11.0.0.lnk` → `App 11.1.0.lnk`), renamed
    shortcuts targeting the same executable and arguments, deleted-and-recreated Public Desktop
    shortcuts, temporarily locked installer files (retried automatically), and in-place icon
    updates.

## [0.1.5] - 2026-12-02

### Changed
- **Fences appear much sooner after you sign in.**
  - *Start with Windows* now uses a sign-in task (Task Scheduler) instead of the Run key, so it no
    longer waits in Windows' startup queue. Explorer starts Run entries late and one at a time.
    On a machine with 18 startup entries, OpenFences was launched 37 s after the desktop appeared.
    A sign-in task starts right away, needs no admin rights, and your existing setting is
    migrated automatically.
  - Fences paint last session's icons immediately, from a small cache
    (`%LOCALAPPDATA%\OpenFences\iconcache.bin`), then refresh them in the background. Before,
    the fences filled in while every icon was extracted again. Measured with 33 fenced items:
    complete at 0.27 s after launch, before Explorer has even answered. Before, it took 4–10 s on
    a cold start and 0.5 s warm.
  - Icons are extracted on several threads at normal priority. One slow icon no longer holds up
    the rest, and right after sign-in the work is no longer starved by other starting apps.
- Started at sign-in, OpenFences waits for Explorer's desktop if it is up before it.

### Added
- The log records how long each start took (`Startup: …`) and any icon that took more than 1 s.

## [0.1.4] - 2026-12-01

### Changed
- **Fenced icons no longer flash on the desktop.** Before, a refresh (F5) or *Auto arrange* showed
  them for a moment. Fenced files are now moved into a storage folder
  (`%USERPROFILE%\OpenFences Storage`) instead of being moved off-screen, so Explorer's desktop no
  longer has them and nothing can bring them back into view. The move is a rename on the same
  drive: nothing is copied, and a file is never overwritten (a name clash gives `name (2)`).
  - Fenced items come back to the desktop when you take them out of a fence, remove the fence, or
    exit OpenFences.
  - When OpenFences starts with Windows, they stay in storage across sign-out, so they don't flash
    at sign-in either.
  - After a crash or power loss they stay safely in the storage folder and are picked up again on
    the next start. Anything there that no fence claims is moved back to the desktop.
  - A file that is open in another program can't be moved. It stays in its fence, and you get a
    message instead of it being left behind. If it is still open at sign-out and OpenFences won't
    start again, it is moved back at the next sign-in.
  - `OpenFences.exe --restore-storage` moves everything back to the desktop without starting
    OpenFences.
  - If the desktop is synced by OneDrive or lives on another drive, the storage folder is a hidden
    `.OpenFences` folder inside the Desktop instead.
- **Items dropped into a fence from a folder or app go straight into storage.** They never appear
  on the desktop first.
- **Your *Auto arrange* / *Align to grid* setting stays on.** Those are only switched off while
  something still has to be hidden the old way (see below), and come back as soon as nothing does.
- **Updated shortcuts replace the fenced ones.** Many apps (WeChat, QQ, …) recreate their desktop
  shortcut on every update. The new shortcut now replaces the fenced one in place, and the old
  one goes to the Recycle Bin. Before, you got a copy on the desktop as well.

### Notes
- Some items can't be moved and are still hidden off-screen, so they can flash briefly:
  - shortcuts on the Public Desktop (`C:\Users\Public\Desktop`), which needs administrator
    rights;
  - This PC, Recycle Bin and other system icons;
  - files that another program has open (retried every 3 seconds).
- While a file is stored, its path is the storage path. For example, a document opened from a
  fence shows up in the app's recent-files list under that path.

### Fixed
- **Items dragged from a folder into a fence landed on the desktop.** For a move on the same
  drive, the shell moves the file itself and reports "nothing dropped". OpenFences took that at
  face value and never adopted the file.

## [0.1.3] - 2026-12-01

### Fixed
- **Fenced icons reappeared on the desktop (bottom-right row) after a desktop refresh**, so they
  showed up both in the fence and on the desktop. Every desktop refresh (F5, or one Explorer does
  by itself) moves hidden icons back into view, whatever the alignment settings. OpenFences now
  notices the refresh as it happens and hides the icons again within about 0.2 s. Before, they
  stayed visible. The desktop view raises accessibility events while it rebuilds, and OpenFences
  watches for them from outside Explorer; nothing is injected.

  Measured on a real 12-icon fence over three refreshes:
  - v0.1.1: icons stayed visible until restart
  - v0.1.3: visible for 126–229 ms
- New desktop files are picked up right after a refresh, even when Windows' file-change
  notifications aren't working.

### Added
- `--probe-refresh <layout.json>` measures how long fenced icons are visible after desktop
  refreshes.

## [0.1.2] - 2026-12-01

### Fixed
- **Fenced icons could reappear on the desktop.** If *Align icons to grid* or *Auto arrange* was
  switched back on while fences were active (by you, or by another program), Explorer snapped the
  hidden icons into the bottom-right corner of the desktop and they stayed there. OpenFences now
  checks every 3 seconds: it switches alignment off again and re-hides any icon that escaped,
  usually within 2 seconds. Your original setting is still restored on exit.
- **Icons could be stacked on top of each other.** When parking failed once, v0.1.1 permanently
  switched to hiding icons "beneath the fence". That fallback could pile several icons onto one
  spot of the desktop. It has been removed. Parking is now retried and enforced instead.
- **Restored icons could land on top of other icons.** Icons put back on the desktop (on exit,
  removing a fence, or dragging out) now only go into free spots.

### Added
- **Diagnostics.**
  - `--probe-park` shows how Explorer treats icon positions.
  - `--probe-notify` checks whether Windows file-change notifications are working.
  - `--probe-flags` toggles align-to-grid / auto-arrange.

### Notes
- While testing, Windows' own file-change notifications stopped working machine-wide: new files
  didn't appear on the desktop, or in any folder, until a refresh. This happened with OpenFences
  not running too, and restarting Explorer clears it. `OpenFences.exe --probe-notify` reports
  whether your machine is in that state.

## [0.1.1] - 2026-12-01

### Fixed
- **Special folders could not be dragged into a fence.** Recycle Bin, This PC, Network, Control
  Panel and your user folder were refused. The shell only allows *linking* these (the user folder
  also allows copying), and the fence only accepted *moving*. Fences now accept whatever effect
  the source allows.
- **Items dragged in from other folders or apps sometimes landed on the desktop instead of in the
  fence.** Examples were choosing "Keep both" on a name clash, shortcuts created for special
  folders, zip/mail/browser sources that don't report file names, and replacing an existing desktop
  file. The fence now adopts whatever actually arrives on the desktop after the drop, instead of
  guessing the file name.
- **Icons with straight (non-premultiplied) alpha were drawn with coloured fringes.** Icons are now
  normalised to premultiplied alpha.

### Added
- **Per-fence transparency.** Choose it from the fence menu (⋯ → Transparency: Solid / 20–80 % /
  Fully transparent, or *Apply to all fences*), or fine-tune with **Ctrl + mouse wheel** over a
  fence.
  - Above about 50 %, labels switch to the desktop's own style (white with a shadow) so they stay
    readable on any wallpaper.
  - Hovering a very transparent fence reveals its outline.
- **Check for updates.** From the tray, or automatically at most once a day (can be turned off in
  the tray). When an update is found, a notification offers three choices:
  - *install*: download the release, **verify its SHA-256**, replace the exe and restart with your
    fences intact
  - *skip this version*
  - *remind me later*
  
  The check contacts `api.github.com` with a generic `OpenFences/<version>` user agent and sends
  no personal data.
- **Diagnostics.**
  - `--probe-drop <paths>` reports the shell's drag & drop negotiation for any file, read-only.
  - `OPENFENCES_DATA_DIR` redirects the layout, log and reports, for isolated test runs.

## [0.1.0] - 2026-12-01

First public preview.

### Added
- **Fences on the real desktop.** Each fence is a per-pixel-alpha child window inside Explorer's
  desktop view. Fences survive Win+D and never float above applications.
- **Acrylic look without DWM.** The backdrop is a blurred copy of your wallpaper; Fill, Fit,
  Stretch, Center, Tile, Span and per-monitor wallpapers are all supported. Light and dark mode
  follow the system, and the accent colour is used for selection.
- **Works with real desktop icons.** Icons you drag into a fence stay real desktop items and are
  hidden from the desktop through Explorer's documented `IFolderView2` API. Files are never moved,
  and nothing is injected into Explorer.
- **Native item handling.** Thumbnails, the full Explorer context menu (including Open with and
  Send to), double-click or Enter to open, Del to recycle, F2 to rename, Ctrl+C/X/A and arrow keys.
- **Drag and drop:**
  - desktop → fence
  - fence → fence, including reordering within a fence
  - fence → desktop
  - fence → other applications
  - Explorer → fence: the file is added to the desktop, then placed in the fence
- **Fence controls.**
  - Rolling up: double-click the title or use the chevron. A rolled-up fence opens while you hover
    over it or drag something onto it.
  - Moving and resizing: fences snap to screen edges and to each other (hold Alt to place freely).
  - Scrolling is smooth.
  - Each fence has its own icon size, can be renamed, and can be sorted by name.
- **Multi-monitor and DPI aware.** Fences remember their monitor and stay anchored to its edges
  when resolution, docking or scaling changes.
- **Leaves a normal desktop behind.**
  - On exit, logoff or shutdown, icons are laid out where their fences were, and Explorer's
    auto-arrange and align-to-grid settings are restored.
  - After a crash, the next start brings back any icon left hidden off-screen.
- **Tray menu.** New fence, show/hide fences, peek on hover, start with Windows, refresh.
- **Diagnostics.** `--diagnose` writes a read-only health report; `--bench` reports frame time,
  memory and GC.
- **Performance.** CPU is at 0% when idle, a frame renders in about 1 ms, and nothing is
  garbage-collected while rendering. The app is built with NativeAOT.

### Known limitations
- Fences are created from the tray or a fence's menu. Drawing a fence by right-dragging on the
  desktop is not available yet.
- Only x64 builds are published.
- After Explorer restarts, fences reattach automatically, but this path has had less real-world
  testing than the others.

[0.2.1]: https://github.com/amemiya02/OpenFences/releases/tag/v0.2.1
[0.2.0]: https://github.com/amemiya02/OpenFences/releases/tag/v0.2.0
[0.1.9]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.9
[0.1.8]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.8
[0.1.7]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.7
[0.1.6]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.6
[0.1.5]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.5
[0.1.4]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.4
[0.1.3]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.3
[0.1.2]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.2
[0.1.1]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.1
[0.1.0]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.0
