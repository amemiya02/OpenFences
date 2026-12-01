# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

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

[0.1.3]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.3
[0.1.2]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.2
[0.1.1]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.1
[0.1.0]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.0
