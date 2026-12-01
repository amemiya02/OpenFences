# ADR-001: C# (.NET 11) vs C++ for OpenFences

**Status:** Accepted, with one carve-out (see Decision).
**Method:** Measured on the real app. Not decided by preference, and not by which compiler happens
to be installed.

## The question

The brief allows C# 15/.NET 11 or "C++ if it is the better choice". A modern C++ stack (C++20,
C++/WinRT or WIL, Direct2D) is a serious contender for a resident desktop utility: no runtime, no
GC, smallest footprint, first-class COM. So the burden of proof is on C#.

"Better" is judged on what this product's users and maintainers actually feel:

1. **Responsiveness**: frame time, input latency, jitter.
2. **Background cost**: idle CPU, memory.
3. **Failure impact**: OpenFences hides real desktop icons and changes Explorer settings. If it
   crashes at the wrong moment, the user's desktop looks broken.
4. **Cost of change**: an open-source project lives or dies on contributor velocity.

## Evidence

All numbers come from `OpenFences.exe --bench` and the measurement scripts. The setup is
Windows 11 26200, 1920×1080 @ 96 DPI, a 380×280 fence containing all 18 real desktop icons, and
1000 frames after warm-up. Tables 1 and 2 use the Release JIT build; table 3 compares it with the
shipped NativeAOT build.

### 1. Rendering time is spent in Windows, not in our language

| Per-frame cost | p50 | p99 | In a C++ build |
|---|---|---|---|
| Draw-call segment (D2D command recording and DirectWrite shaping of 19 strings, issued from C#) | 0.454 ms | 0.660 ms | Same native work |
| Direct2D rasterisation (`EndDraw`) | 0.645 ms | 0.826 ms | Identical |
| `UpdateLayeredWindow` | 0.044 ms | 0.108 ms | Identical |
| **Total** | **≈1.15 ms (860 fps)** | | |

What part of that is actually *C#*?

* **C#→COM call overhead:** 11.1 ns per call (measured with `ID2D1Brush::SetOpacity`, 2M calls).
  A C++ virtual call costs about 1–2 ns. A frame makes about 150 calls, so C# adds roughly
  **1.4 µs** per frame.
* **Managed layout logic** (grid cell + hit test): 12.9 ns per item, so **0.23 µs** per frame.
* **Allocation:** 480 B per frame. **0 garbage collections** in any generation across 1000 frames.

Measured language overhead is therefore about 2 µs out of 1,150 µs, **≈0.2 % of a frame** and
0.01 % of a 60 Hz frame budget. A perfect C++ port would remove those 2 µs and nothing a user can
perceive. The rest of the draw-call segment is Direct2D/DirectWrite work that a C++ build
performs identically. That last statement is an inference from the two measurements above, not a
separate profile.

### 2. The biggest performance lever turned out to be language-neutral

The benchmark exposed a design choice that matters far more than the language: hardware versus
software Direct2D for small layered surfaces.

| | Hardware D2D (the "obvious" choice) | Software D2D (now the default) |
|---|---|---|
| Frame p50 / p99 | 0.87 / **9.0** ms (draw segment) | 0.45 / **0.66** ms |
| Throughput | 488 fps | 860–876 fps |
| Private memory, idle | 66.1 MB | **19.9 MB** |
| Idle CPU per 5 s, after startup | 16–31 ms (never reaches zero) | **0 ms** |

A GPU target has to be read back to a DIB for `UpdateLayeredWindow`, which is a synchronous
GPU→CPU copy every frame, and it keeps a D3D device plus driver state alive (≈45 MB). A C++ build
making the same choice pays exactly the same. **Measuring found a 3× memory win and a 14× tail
latency win. Switching languages could have found neither.**

### 3. Memory and startup: the gap mostly closes with NativeAOT (the shipped configuration)

| Measured | JIT build | **NativeAOT build (shipped)** |
|---|---|---|
| Process start → fence visible on desktop | 98 ms | **58 ms** |
| Startup → desktop synced (`--bench`) | 175 ms | **80 ms** |
| Private bytes, idle | 19.9 – 22.3 MB | **14.7 MB** |
| Working set, idle | 64 MB | **40 MB** |
| Private bytes under bench (18 icons cached) | 28.6 MB | 21.1 MB |
| Frame p50 / p99 | 1.14 / 1.5 ms | 1.11 / 1.5 ms |
| Idle CPU after startup | 0 ms | 0 ms |
| Binary | 27 MB folder | **6.0 MB single exe** (v0.1.0; 9.1 MB from v0.1.1, which adds the HTTPS/TLS, JSON and zip stacks for the updater) |

For reference, an empty .NET 11 JIT app costs 5.6 MB private, and the managed heap is 2.2 MB.
A C++ build is *estimated* at 12–18 MB private, since it loads the same Direct2D, DirectWrite,
shell and WIC DLLs. No C++ twin was built, so that range is an estimate, not a measurement. The
shipped AOT build measures **14.7 MB, inside that range**. Most of the working set is shared,
read-only pages of system DLLs, which any language loads.

**Verdict on memory:** under JIT, C++ would be about 5–8 MB lighter. Under NativeAOT, as shipped,
the remaining difference is within the uncertainty of the estimate, at most a few MB.

### 4. Other costs C++ wins outright

* **Binary size:** the AOT exe is 9.1 MB as of v0.1.1 (6.0 MB before the updater). A C++ build would be about 1–2 MB, plus WinHTTP for updates.
* **COM ergonomics:** with WIL/C++/WinRT you `#include <shobjidl.h>` and get correct vtables for
  free. Here the shell interfaces are hand-declared, with placeholder slots (`ShellCom.cs`).
  An independent reviewer had to verify every slot order. They were all correct, but this is real
  friction and a real risk when adding interfaces.
* **In-proc Explorer extensions:** Microsoft does not support loading .NET into Explorer.
  Any future in-proc component, such as a desktop right-click "New fence here" via
  `IExplorerCommand`, **must** be C++.

### 5. Failure impact: why memory safety matters more here than usual

OpenFences parks real icons off-screen and switches off auto-arrange. A crash leaves the desktop
looking broken. The crash test on the live desktop confirmed this. After a hard kill the icon
stayed at (5920, 5080) and auto-arrange stayed off until the next start recovered it.

So the dominant risk is **crashes**, and the class of bug most likely to cause one in this code is
memory-unsafety in pointer-heavy interop: PIDLs, DIBs, `CMINVOKECOMMANDINFOEX`, shell change
notifications. In this codebase:

* Raw pointer operations are confined to **35 lines out of 3,865** (≈0.9 %). The rest is
  bounds-checked and memory-safe by construction.
* Exceptions are catchable at the `WndProc` boundary, and an `UnhandledException` hook runs
  `EmergencyRestore()` through a separate thread. A C++ access violation after heap corruption
  offers no comparable guarantee that restore code can still run safely.
* The independent review found **4 HIGH bugs, all logic or lifecycle** (reattach loop, logoff,
  flag bookkeeping, off-screen restore). They would exist identically in C++. It found **zero
  memory-safety bugs** in the C# interop.

This argument is about probability, not proof. Disciplined C++ (WIL, RAII, ASan in CI) narrows the
gap. It still argues in C#'s favour for this particular risk profile.

### 6. Cost of change

Measured in this repo: 3,865 lines delivered a working app plus 22 unit tests. The parts that are
mostly C#-specific conveniences are source-generated JSON (`LayoutJson`), `async/await` across
four apartments with a 40-line `SynchronizationContext`, LINQ in non-hot paths, and xUnit with
`InternalsVisibleTo`. Each has a C++ equivalent (nlohmann/json, C++/WinRT coroutines, ranges,
GoogleTest), usually with more ceremony. This is the weakest-evidenced section, because there is
no C++ twin to compare against. Treat it as judgement.

## Decision

* **The application stays C# / .NET 11, published with NativeAOT.** On every user-perceptible
  axis (frame time, jitter, idle CPU, 58 ms to the first fence), the language contributes ≈0.2 %
  or less. As shipped, the measured price is a 6–9 MB rather than about 1–2 MB binary, plus at most a
  few MB of RAM. In exchange: memory safety in exactly the component whose crash damages the
  user's desktop, plus faster iteration.
* **Carve-out: anything that runs inside Explorer is C++.** That covers a future shell extension
  for the desktop context menu, and any hook DLL if one is ever needed.
* **Revisit if** RAM footprint becomes the top product requirement. The architecture (Win32 child
  windows, Direct2D, IFolderView2 bridge, one shared render target) ports 1:1 to C++, so this
  decision is reversible at the cost of a rewrite, not a redesign.

## How to reproduce

```powershell
dotnet build -c Release
.\src\OpenFences\bin\Release\net11.0-windows10.0.22621.0\OpenFences.exe --bench          # writes %LOCALAPPDATA%\OpenFences\bench.txt
$env:OPENFENCES_RENDER = 'hardware'; .\...\OpenFences.exe --bench                         # GPU comparison
```

`--bench` never parks icons or changes Explorer settings.
