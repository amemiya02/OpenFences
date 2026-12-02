# OpenFences

An open-source, native desktop icon organizer for Windows 10/11. It groups desktop icons into
translucent Fluent "fences" that you can roll up, scroll, snap together and peek open on hover.

* Native Win32 + Direct2D. No UI framework, about 0.1 % CPU when idle, NativeAOT-ready.
* Works with Explorer's real desktop icons through documented shell APIs. No DLL injection, and it
  never moves your files.
* When it isn't running, your desktop is a normal desktop again.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the design.

[![CI](https://github.com/amemiya02/OpenFences/actions/workflows/ci.yml/badge.svg)](https://github.com/amemiya02/OpenFences/actions/workflows/ci.yml)

## Install

1. Download `OpenFences-<version>-win-x64.zip` from
   [Releases](https://github.com/amemiya02/OpenFences/releases/latest).
2. Unzip it anywhere, for example `%LOCALAPPDATA%\Programs\OpenFences`, and run `OpenFences.exe`.
   It is a single native executable, so no .NET installation is needed.
3. Optionally, turn on tray icon → **Start with Windows**. This registers a sign-in task (no admin
   rights needed), so OpenFences starts as soon as you sign in, not at the end of Windows' startup
   queue. Turn it off there before deleting OpenFences.

**Updates.** OpenFences checks GitHub Releases at most once a day. Turn this off with tray →
*Check for updates automatically*, or check by hand with tray → *Check for updates*. Updates are
downloaded only when you confirm. Each one is verified against the release's SHA-256 checksum
before the exe is replaced. The check sends only a generic `OpenFences/<version>` user agent to
`api.github.com`; no personal data is sent.

The build is not code-signed yet, so SmartScreen may warn the first time you run it. Each release
includes a `.sha256` file you can check with `Get-FileHash`.

To uninstall, choose tray → **Exit**, which puts your icons back on the desktop. Then delete the
folder and `%LOCALAPPDATA%\OpenFences`.

## Build & run

Requirements: Windows 10 2004+ / Windows 11, .NET 11 SDK.

```powershell
dotnet build -c Release
dotnet test
.\src\OpenFences\bin\Release\net11.0-windows10.0.22621.0\OpenFences.exe
```

To build the single native executable (about 9 MB, NativeAOT):

```powershell
dotnet publish src/OpenFences -c Release -r win-x64 -o publish
```

If the publish reports that no platform linker was found, install the "Desktop development with
C++" workload from Visual Studio Build Tools.

## Using it

| Action | How |
|---|---|
| New fence | Tray icon → *New fence*, or a fence's ⋯ menu |
| Add icons | Drag desktop icons into a fence. Files dragged from Explorer are put on the desktop and added. |
| Take icons out | Drag them onto the desktop, or right-click → *Remove from fence* |
| Move / resize | Drag the title bar or empty space, or drag the edges. Snaps to edges and other fences; hold **Alt** to place freely |
| Roll up | Double-click the title, or the chevron button. Hover a rolled-up fence to peek |
| Rename | ⋯ → *Rename fence*. **F2** renames the selected item |
| Transparency | ⋯ → *Transparency*, or **Ctrl + mouse wheel** over a fence |
| Items | Double-click / **Enter** opens. Right-click shows the Explorer menu. **Del** recycles. **Ctrl+C/X/A**, arrow keys |
| Exit | Tray → *Exit*. Fenced files return to the desktop, laid out where the fences were |

Layout is stored in `%LOCALAPPDATA%\OpenFences\layout.json`. Run `OpenFences.exe --diagnose`
for a read-only health report (`diagnose.txt` in the same folder), or `--bench` for a
frame-time, memory and GC report (`bench.txt`). Neither one moves icons.

Why C# rather than C++? The measured answer is in [docs/LANGUAGE-DECISION.md](docs/LANGUAGE-DECISION.md).

> **Where fenced files are while OpenFences runs:** in `%USERPROFILE%\OpenFences Storage`, so
> they never flash onto the desktop. That folder is on the same drive as your Desktop, so moving
> a file is just a rename; nothing is copied, and a file is never overwritten. Taking an item out
> of a fence, removing the fence, or exiting OpenFences moves the files back.
>
> If you ever remove OpenFences without exiting it, your files are still in that folder. Run
> `OpenFences.exe --restore-storage`, or move them back yourself.
>
> Items that can't be moved (Public Desktop shortcuts, This PC / Recycle Bin, files in use) are
> hidden off-screen instead. Only while such an item is fenced, *Auto arrange* and *Align icons
> to grid* are switched off; your setting comes back as soon as nothing needs that.
