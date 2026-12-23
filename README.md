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
- Roll a fence up to its title bar; hover a rolled-up fence to peek inside (tray → *Settings* →
  *Peek rolled-up fences on hover*, on by default), and drag files over it to open it.
- Fences snap to screen edges and dock to each other. Hold <kbd>Alt</kbd> to place freely.
- Transparency per fence, from solid to just icons and labels (<kbd>Ctrl</kbd> + mouse wheel).
- Icon size and colour per fence, sort by name, type or date modified, smooth scrolling for long
  fences.
- English and Simplified Chinese UI. It follows the Windows language; tray → *Settings* → *Language*
  switches it.
- Remembers each fence's monitor and edge across docking, resolution and DPI changes.

**Folder portals and auto-collect**
- A folder portal is a fence that shows any folder, live. The files stay in that folder.
- A fence can collect new desktop items by kind or by name. It is off until you turn it on.

**Your real files, the real Explorer**
- The genuine Explorer context menu, drag and drop in and out, rename with <kbd>F2</kbd>,
  <kbd>Del</kbd> to the Recycle Bin, <kbd>Ctrl</kbd>+<kbd>C</kbd>/<kbd>X</kbd>/<kbd>V</kbd>/<kbd>A</kbd>,
  a selection rectangle, keyboard navigation, type-to-select, and thumbnails.
- <kbd>Ctrl</kbd>+<kbd>Z</kbd> undoes moving items into, out of and between fences, sorting, and even
  removing a whole fence.
- Fenced files never flash on the desktop, not even after a refresh (<kbd>F5</kbd>) or
  *Auto arrange*: they are kept in a storage folder while OpenFences runs. The few items that
  can't be moved are the exception ([details](#where-are-my-files-while-openfences-runs)).
- Exit OpenFences and your desktop is a normal desktop again, with the icons laid out where the
  fences were.

**Light and fast**
- A single 10 MB native executable. No .NET installation, no admin rights, no injection into
  Explorer.
- Fences are complete about 0.3 s after a [warm start](#performance) and use practically no CPU while
  idle.
- Starts right when you sign in, not at the end of Windows' startup queue.
- Checks GitHub Releases for updates and verifies every download against its SHA-256 checksum.

## Install

1. Download `OpenFences-<version>-win-x64.zip` from the
   [latest release](https://github.com/amemiya02/OpenFences/releases/latest).
2. Unzip it anywhere, for example `%LOCALAPPDATA%\Programs\OpenFences`, and run `OpenFences.exe`.
3. Optional: tray icon → **Settings** → **Start with Windows**. This registers a sign-in task for your account.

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
| Show a folder | Tray icon or ⋯ → **New folder portal…**. A portal's ⋯ menu has **Open folder** and **Change folder…** |
| Collect new items | ⋯ → **Collect new desktop items**: tick kinds, or set a **Name pattern…** such as `*.pdf; invoice`. **Collect matching items now** takes the existing ones |
| Move / resize | Drag the title bar; drag an edge to resize. An empty fence can be dragged anywhere |
| Roll up | Double-click the title, or click the chevron. Hover to peek |
| Rename | <kbd>F2</kbd> renames the selected item, or the fence if none is selected (also ⋯ → **Rename fence**) |
| Undo | <kbd>Ctrl</kbd>+<kbd>Z</kbd>, or **Undo: …** in the ⋯ or tray menu, which says what it takes back |
| Transparency | <kbd>Ctrl</kbd> + mouse wheel over a fence, or ⋯ → **Appearance** → **Transparency** |
| Color, icon size | ⋯ → **Appearance**. **Apply to all fences** gives every fence the same look |
| Sort | ⋯ → **Sort by** → **Name**, **Type** or **Date modified**. A portal stays sorted; other fences are sorted once |
| Open | Double-click or <kbd>Enter</kbd> |
| Select | Drag a rectangle from an empty spot, or <kbd>Ctrl</kbd>/<kbd>Shift</kbd> + click. Keys: arrows, <kbd>Home</kbd>/<kbd>End</kbd>, <kbd>PgUp</kbd>/<kbd>PgDn</kbd>, <kbd>Ctrl</kbd>+<kbd>A</kbd>, or type a name |
| Go to the next fence | <kbd>Tab</kbd>; back with <kbd>Shift</kbd>+<kbd>Tab</kbd> |
| Change language | Tray icon → **Settings** → **Language** |
| Quit | Tray icon → **Exit (icons stay where the fences were)**. Fenced files return to the desktop |

Settings and layout live in `%LOCALAPPDATA%\OpenFences`. Tray → **Settings** →
**Open settings folder** opens it.

<details>
<summary><b>Command line</b></summary>

| Option | What it does |
|---|---|
| `--diagnose` | Read-only health report, written to `diagnose.txt` in the settings folder |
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

### What happens to files shown in a folder portal?

They stay in their folder. OpenFences doesn't move them into its storage folder, and removing the
portal or exiting changes nothing. They are your real files, though: rename, delete, or drag one
somewhere else, and the folder changes, as it would in Explorer. A portal shows up to 2,000 items,
folders first, without hidden or system files.

While a portal is open, you can rename the folders above it in Explorer, but not from a program that
bypasses the Windows shell, such as `ren` or git. Folders on USB drives are read again every 15 s
instead of being watched.

### Which items does auto-collect take?

Only items that are new on the desktop, in fences where you turned it on. What was already there,
and what you take out of a fence, stays put unless you choose **Collect matching items now**.

A name pattern is a list of terms separated by `;` or `,`. A term with `*` or `?` must match the
whole file name; any other term means "contains". A pattern match beats a kind match.

It waits for a file to be complete: unfinished downloads and files open in another program are left
alone. Folders with more than 300 entries are never collected, and neither is an item whose name is
already in a fence. Nothing is collected right after start, while fences are hidden, or while a mouse
button is down.

If OneDrive syncs your Desktop, a collected item goes into a hidden folder that is synced too, so it
also disappears from the desktop of your other PCs, as with an item you drag into a fence.

### How do I uninstall?

Turn off tray → **Settings** → **Start with Windows**, then tray → **Exit (icons stay where the fences were)**,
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
check off with tray → **Settings** → **Check for updates automatically**.

## Performance

Measured on Windows 11 (NativeAOT release build), the start with 33 fenced items and the rest with 48:

| | |
|---|---|
| Warm start → fences complete, with icons | 0.24 s |
| Warm start → all icons re-extracted | 0.31 s |
| CPU while idle | 0 ms over 30 s |
| Memory | 21 MB private |
| Painting a fence | 0.3 ms, no garbage collection |

A warm start means that Windows still has the files in memory. The first start after signing in is
slower, because everything comes from disk while other programs start too: 4 to 12 s with the 0.1
versions on the same PC. Version 0.2.0 does this work in parallel, but its effect at a real sign-in hasn't been
measured yet. The `Startup:` line in `openfences.log` shows the times on your PC.

## Build from source

Requires the .NET 11 SDK on Windows.

```powershell
dotnet build -c Release
dotnet test
dotnet publish src/OpenFences -c Release -r win-x64 -o publish   # single native exe
```

If `publish` reports that no platform linker was found, install the *Desktop development with
C++* workload from Visual Studio Build Tools.

`tests/OpenFences.Bench` measures what a frame, a wallpaper and the lookups of a start take. It also
paints every state of a fence, at three scalings and in three themes, and the screenshots above into PNG files. It
shows no windows and touches none of your files:

```powershell
dotnet run --project tests/OpenFences.Bench -c Release
dotnet run --project tests/OpenFences.Bench -c Release -- pictures bin/pictures
```

To try a build without touching your own desktop, use sandbox mode. With **both** variables below
set, the second folder is treated as the Desktop, and the app leaves the real desktop view, the
registry, the sign-in task and updates alone. It runs beside your normal instance, and refuses to
start (exit code 3) if either folder is, contains or lies inside your real Desktop, storage folder
or settings folder. With only one of the two set it is not a sandbox, so set them together and close
that PowerShell window when you are done.

```powershell
$env:OPENFENCES_DATA_DIR    = "$env:TEMP\OpenFences-sandbox\data"
$env:OPENFENCES_DESKTOP_DIR = "$env:TEMP\OpenFences-sandbox\desktop"
dotnet run --project src/OpenFences -c Release
```

How it works (native Win32 + Direct2D, the storage folder, the invariants the code must keep) is
described in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Release notes are in
[CHANGELOG.md](CHANGELOG.md).

## Contributing

Bug reports and pull requests are welcome. Please run `dotnet test` before opening a pull
request, and add a test for any change to how files are moved or restored.

## License

[MIT](LICENSE). OpenFences is an independent project and is not affiliated with Stardock or its
*Fences®* product.
