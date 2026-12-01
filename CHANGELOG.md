# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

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

[0.1.0]: https://github.com/amemiya02/OpenFences/releases/tag/v0.1.0
