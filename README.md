<div align="center">

<img src="docs/images/icon.png" width="96" height="96" alt="OpenFences logo">

# OpenFences

**Native, open-source desktop icon organizer for Windows 10 and 11.**<br>
Group your desktop into translucent Fluent fences that roll up, scroll, snap together and stay out of your way.

[![CI](https://github.com/amemiya02/OpenFences/actions/workflows/ci.yml/badge.svg)](https://github.com/amemiya02/OpenFences/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/amemiya02/OpenFences?label=release&color=0078d4)](https://github.com/amemiya02/OpenFences/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/amemiya02/OpenFences/total?color=0078d4)](https://github.com/amemiya02/OpenFences/releases)
[![License: MIT](https://img.shields.io/github/license/amemiya02/OpenFences?color=green)](LICENSE)
<br>
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078d4)
![.NET 11 NativeAOT](https://img.shields.io/badge/.NET%2011-NativeAOT-512bd4?logo=dotnet&logoColor=white)
![No admin rights](https://img.shields.io/badge/admin%20rights-not%20needed-brightgreen)

[**Download**](https://github.com/amemiya02/OpenFences/releases/latest) ·
[Features](#features) ·
[Usage](#usage) ·
[FAQ](#faq) ·
[Build](#build-from-source) ·
[简体中文](README.zh-CN.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/screenshot-dark.png">
  <img src="docs/images/screenshot-light.png" width="720" alt="Four fences on the desktop: Apps, Projects, Work, and a rolled-up Games fence, in Windows 11 light theme">
</picture>

</div>

## Features

**Fences that feel built into Windows**
- Translucent Fluent acrylic, rounded corners and your accent color, in light and dark themes.
- Roll a fence up to its title bar; hover a rolled-up fence to peek inside (tray → *Peek rolled-up
  fences on hover*, on by default), and drag files over it to open it.
- Fences snap to screen edges and dock to each other. Hold <kbd>Alt</kbd> to place freely.
- Transparency per fence, from solid to just icons and labels (<kbd>Ctrl</kbd> + mouse wheel).
- Icon size per fence, sort by name, smooth scrolling for long fences.
- Remembers each fence's monitor and edge across docking, resolution and DPI changes.

**Your real files, the real Explorer**
- The genuine Explorer context menu, drag and drop in and out, rename with <kbd>F2</kbd>,
  <kbd>Del</kbd> to the Recycle Bin, <kbd>Ctrl</kbd>+<kbd>C</kbd>/<kbd>X</kbd>/<kbd>A</kbd>,
  keyboard navigation, and thumbnails.
- Fenced files never flash on the desktop, not even after a refresh (<kbd>F5</kbd>) or
  *Auto arrange*: they are kept in a storage folder while OpenFences runs. The few items that
  can't be moved are the exception ([details](#where-are-my-files-while-openfences-runs)).
- Exit OpenFences and your desktop is a normal desktop again, with the icons laid out where the
  fences were.

**Light and fast**
- A single 10 MB native executable. No .NET installation, no admin rights, no injection into
  Explorer.
- Fences are complete about 0.3 s after start and use practically no CPU while idle.
- Starts right when you sign in, not at the end of Windows' startup queue.
- Checks GitHub Releases for updates and verifies every download against its SHA-256 checksum.

## Install

1. Download `OpenFences-<version>-win-x64.zip` from the
   [latest release](https://github.com/amemiya02/OpenFences/releases/latest).
2. Unzip it anywhere, for example `%LOCALAPPDATA%\Programs\OpenFences`, and run `OpenFences.exe`.
3. Optional: tray icon → **Start with Windows**. This registers a sign-in task for your account.

> [!NOTE]
> The build is not code-signed yet, so SmartScreen may warn on first run. Every release ships a
> `.sha256` file; check it with `Get-FileHash OpenFences-<version>-win-x64.zip`.

**Requirements:** Windows 10 version 2004 or later, or Windows 11, on x64.

## Usage

| To… | Do this |
|---|---|
| Create a fence | Tray icon → **New fence**, or ⋯ → **New fence** on any fence |
| Add items | Drag desktop icons into a fence. Files dragged from folders or apps go straight into the fence |
| Take items out | Drag them onto the desktop, or right-click → **Remove from fence** |
| Move / resize | Drag the title bar or empty space; drag an edge to resize |
| Roll up | Double-click the title, or click the chevron. Hover to peek |
| Rename | ⋯ → **Rename fence**; <kbd>F2</kbd> renames the selected item |
| Transparency | ⋯ → **Transparency**, or <kbd>Ctrl</kbd> + mouse wheel over a fence |
| Open / select | Double-click or <kbd>Enter</kbd>; arrow keys, <kbd>Home</kbd>/<kbd>End</kbd>, <kbd>Ctrl</kbd>+<kbd>A</kbd> |
| Quit | Tray icon → **Exit (icons stay where the fences were)**. Fenced files return to the desktop |

Settings and layout live in `%LOCALAPPDATA%\OpenFences`. Tray → **Open settings folder** opens it.

<details>
<summary><b>Command line</b></summary>

| Option | What it does |
|---|---|
| `--diagnose` | Read-only health report, written to `diagnose.txt` in the settings folder |
| `--bench` | Frame time, memory and GC report (`bench.txt`). Moves nothing |
| `--restore-storage` | Moves every stored file back to the desktop without starting the UI. Does nothing while OpenFences is running |

</details>

## FAQ

### Where are my files while OpenFences runs?

In `%USERPROFILE%\OpenFences Storage`. Explorer shows everything in your Desktop folder, so the
only way to keep a fenced file from ever flashing onto the desktop is to keep it somewhere else.

- The storage folder is on the same drive as your Desktop, so a move is a rename: nothing is copied.
- A file is never overwritten. A name clash becomes `name (2)`.
- Taking an item out of a fence, removing a fence, or exiting OpenFences moves the files back.
- After a crash or power loss, the files stay safe in that folder and OpenFences picks them up on
  the next start.
- If the Desktop is synced by OneDrive or lives on another drive, the storage folder is a hidden
  `.OpenFences` folder inside the Desktop instead.

A few items can't be moved and are hidden off-screen instead: shortcuts on the Public Desktop
(`C:\Users\Public\Desktop`, which needs admin rights), This PC / Recycle Bin, and files another
program has open. Only while such an item is fenced are *Auto arrange* and *Align icons to grid*
switched off; your setting comes back when nothing needs it any more.

### How do I uninstall?

Turn off tray → **Start with Windows**, then tray → **Exit (icons stay where the fences were)**,
then delete the program folder and `%LOCALAPPDATA%\OpenFences`. If you removed OpenFences without
exiting it first, run `OpenFences.exe --restore-storage` or move the files out of
`%USERPROFILE%\OpenFences Storage` yourself.

### Does it inject anything into Explorer?

No. OpenFences talks to the desktop through documented shell interfaces (`IShellWindows`,
`IFolderView2`, `IShellFolder`) from its own process. If OpenFences crashes, Explorer keeps
running.

### What does the update check send?

At most once a day, an anonymous request to `api.github.com` with a generic `OpenFences/<version>`
user agent. Only after you confirm an update is the release downloaded, from GitHub. Turn the
check off with tray → **Check for updates automatically**.

## Performance

Measured on Windows 11 with 33 fenced items (NativeAOT release build):

| | |
|---|---|
| Start → fences complete, with icons | 0.27 s |
| Start → all icons re-extracted | 0.55 s |
| CPU while idle | 0–16 ms over 30 s |
| Memory | 21–26 MB private |
| Frame render (Direct2D) | 0.8 ms, no garbage collection |

## Build from source

Requires the .NET 11 SDK on Windows.

```powershell
dotnet build -c Release
dotnet test
dotnet publish src/OpenFences -c Release -r win-x64 -o publish   # single native exe
```

If `publish` reports that no platform linker was found, install the *Desktop development with
C++* workload from Visual Studio Build Tools. The README screenshots are rendered by the app
itself with a demo layout: `docs/screenshots/make-screenshots.ps1 -Exe publish/OpenFences.exe`.

How it works (native Win32 + Direct2D, the storage folder, the invariants the code must keep) is
described in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Release notes are in
[CHANGELOG.md](CHANGELOG.md).

## Contributing

Bug reports and pull requests are welcome. Please run `dotnet test` before opening a pull
request, and add a test for any change to how files are moved or restored.

## License

[MIT](LICENSE). OpenFences is an independent project and is not affiliated with Stardock or its
*Fences®* product.
