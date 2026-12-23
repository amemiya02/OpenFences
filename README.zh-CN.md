<div align="center">

<img src="docs/images/icon.png" width="96" height="96" alt="OpenFences 图标">

# OpenFences

**开源、原生的 Windows 10 / 11 桌面图标整理工具。**<br>
把桌面图标收进半透明的 Fluent 风格栅栏（fence）：可卷起、可滚动、可吸附排列，平时不打扰你。

[![CI](https://github.com/amemiya02/OpenFences/actions/workflows/ci.yml/badge.svg)](https://github.com/amemiya02/OpenFences/actions/workflows/ci.yml)
[![最新版本](https://img.shields.io/github/v/release/amemiya02/OpenFences?label=release&color=0078d4)](https://github.com/amemiya02/OpenFences/releases/latest)
[![下载量](https://img.shields.io/github/downloads/amemiya02/OpenFences/total?color=0078d4)](https://github.com/amemiya02/OpenFences/releases)
[![许可证：MIT](https://img.shields.io/github/license/amemiya02/OpenFences?color=green)](LICENSE)
<br>
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078d4)
![.NET 11 NativeAOT](https://img.shields.io/badge/.NET%2011-NativeAOT-512bd4?logo=dotnet&logoColor=white)
![无需管理员权限](https://img.shields.io/badge/admin%20rights-not%20needed-brightgreen)

[**下载**](https://github.com/amemiya02/OpenFences/releases/latest) ·
[功能](#功能) ·
[使用方法](#使用方法) ·
[常见问题](#常见问题) ·
[从源码构建](#从源码构建) ·
[English](README.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/screenshot-dark.png">
  <img src="docs/images/screenshot-light.png" width="720" alt="桌面上的四个栅栏：Apps、Projects、Work，以及卷起的 Games，Windows 11 浅色主题">
</picture>

</div>

## 功能

**像 Windows 自带的一样**
- 半透明 Fluent 亚克力效果、圆角，跟随系统强调色，支持浅色和深色主题。
- 栅栏可以卷起，只留标题栏；鼠标停在卷起的栅栏上会临时展开（托盘 → **设置** →
  **悬停时临时展开卷起的栅栏**，默认开启），拖着文件经过也会展开。
- 栅栏会吸附屏幕边缘、并排对齐；按住 <kbd>Alt</kbd> 可自由摆放。
- 每个栅栏可单独调透明度，从不透明到只显示图标和文字（<kbd>Ctrl</kbd> + 鼠标滚轮）。
- 每个栅栏可单独设置图标大小和颜色，可按名称、类型或修改日期排序，内容多时平滑滚动。
- 界面支持简体中文和英文，默认跟随 Windows，可在托盘 → **设置** → **语言** 中切换。
- 记住每个栅栏所在的显示器和贴靠的边，插拔显示器、改分辨率或缩放后位置依然正确。

**文件夹栅栏和自动收纳**
- 文件夹栅栏实时显示任意一个文件夹的内容，文件仍然留在原文件夹里。
- 栅栏可以按类型或名称自动收纳新出现的桌面项目。默认关闭。

**用的是你真实的文件和真正的资源管理器**
- 原生的资源管理器右键菜单，支持拖进拖出、<kbd>F2</kbd> 重命名、<kbd>Del</kbd> 删除到回收站、
  <kbd>Ctrl</kbd>+<kbd>C</kbd>/<kbd>X</kbd>/<kbd>V</kbd>/<kbd>A</kbd>、框选、键盘导航、输入名称快速定位和缩略图。
- <kbd>Ctrl</kbd>+<kbd>Z</kbd> 可以撤销：把项目移入、移出栅栏或在栅栏之间移动，排序，甚至删除整个栅栏。
- 收进栅栏的文件不会在桌面上闪现，刷新（<kbd>F5</kbd>）或"自动排列"之后也不会：
  OpenFences 运行时，这些文件放在收纳文件夹里。少数无法移动的项目除外（[详见常见问题](#openfences-运行时我的文件在哪里)）。
- 退出 OpenFences 后桌面恢复正常，图标按原来栅栏的位置排好。

**轻量、快速**
- 单个约 10 MB 的原生可执行文件。不需要安装 .NET，不需要管理员权限，不向资源管理器注入任何东西。
- [热启动](#性能)约 0.3 秒栅栏就完整显示，空闲时几乎不占 CPU。
- 一登录就启动，不用排在 Windows 启动队列的末尾。
- 通过 GitHub Releases 检查更新，每次下载都会用 SHA-256 校验。

## 安装

1. 从[最新版本](https://github.com/amemiya02/OpenFences/releases/latest)下载
   `OpenFences-<版本号>-win-x64.zip`。
2. 解压到任意位置（例如 `%LOCALAPPDATA%\Programs\OpenFences`），运行 `OpenFences.exe`。
3. 可选：托盘图标 → **设置** → **开机启动**。这会为你的账户注册一个登录时运行的计划任务。

> [!NOTE]
> 程序暂未进行代码签名，首次运行时 SmartScreen 可能会提示。每个版本都附带 `.sha256` 文件，
> 可以用 `Get-FileHash OpenFences-<版本号>-win-x64.zip` 校验。

**系统要求：** Windows 10 2004 及以上版本，或 Windows 11（x64）。

## 使用方法

| 想要… | 操作 |
|---|---|
| 新建栅栏 | 托盘图标 → **新建栅栏**，或任意栅栏的 ⋯ → **新建栅栏** |
| 收纳项目 | 把桌面图标拖进栅栏。从文件夹或其他程序拖来的文件会直接进入栅栏 |
| 拿出项目 | 拖到桌面上，或右键 → **从栅栏中移出** |
| 显示某个文件夹 | 托盘图标或 ⋯ → **新建文件夹栅栏…**。文件夹栅栏的 ⋯ 菜单里有 **打开文件夹** 和 **更改文件夹…** |
| 自动收纳 | ⋯ → **自动收纳新的桌面项目**：勾选类型，或设置 **按名称匹配…**（如 `*.pdf; 发票`）。**立即收纳匹配的项目** 处理桌面上已有的项目 |
| 移动 / 调整大小 | 拖动标题栏移动，拖动边缘调整大小。空栅栏可以从任意位置拖动 |
| 卷起 | 双击标题，或点击标题栏上的箭头按钮。鼠标悬停可临时展开 |
| 重命名 | <kbd>F2</kbd> 重命名选中的项目；没有选中项目时重命名栅栏（也可用 ⋯ → **重命名栅栏**） |
| 撤销 | <kbd>Ctrl</kbd>+<kbd>Z</kbd>，或 ⋯ 菜单、托盘菜单中的 **撤销：…**，菜单会写明撤销的是哪一步 |
| 透明度 | 在栅栏上按住 <kbd>Ctrl</kbd> 滚动鼠标滚轮，或 ⋯ → **外观** → **透明度** |
| 颜色、图标大小 | ⋯ → **外观**。**应用到所有栅栏** 可让所有栅栏外观一致 |
| 排序 | ⋯ → **排序方式** → **名称**、**类型** 或 **修改日期**。文件夹栅栏会一直保持该顺序，普通栅栏只排一次 |
| 打开 | 双击或 <kbd>Enter</kbd> |
| 选择 | 从空白处拖出选框，或 <kbd>Ctrl</kbd>/<kbd>Shift</kbd> + 单击。键盘：方向键、<kbd>Home</kbd>/<kbd>End</kbd>、<kbd>PgUp</kbd>/<kbd>PgDn</kbd>、<kbd>Ctrl</kbd>+<kbd>A</kbd>，或直接输入名称 |
| 切换到下一个栅栏 | <kbd>Tab</kbd>，按 <kbd>Shift</kbd>+<kbd>Tab</kbd> 返回上一个 |
| 切换语言 | 托盘图标 → **设置** → **语言** |
| 退出 | 托盘图标 → **退出（图标停留在原栅栏位置）**。收纳的文件会回到桌面 |

设置和布局保存在 `%LOCALAPPDATA%\OpenFences`，托盘 → **设置** → **打开设置文件夹** 可直接打开。

<details>
<summary><b>命令行参数</b></summary>

| 参数 | 作用 |
|---|---|
| `--diagnose` | 只读的健康检查报告，写入设置文件夹中的 `diagnose.txt` |
| `--restore-storage` | 不启动界面，把收纳文件夹里的所有文件移回桌面。OpenFences 正在运行时不做任何事 |

</details>

## 常见问题

### OpenFences 运行时，我的文件在哪里？

在 `%USERPROFILE%\OpenFences Storage`。资源管理器会显示桌面文件夹里的所有东西，所以要让收进
栅栏的文件永远不在桌面上闪现，唯一的办法是让它暂时不在桌面文件夹里。

- 收纳文件夹和桌面在同一个盘上，移动只是改路径，不会复制文件。
- 绝不覆盖同名文件，遇到重名会改成"名字 (2)"。
- 把项目拿出栅栏、删除栅栏或退出 OpenFences，文件都会移回桌面。
- 程序崩溃或断电后，文件安全地留在收纳文件夹里，下次启动时自动接上。
- 如果桌面由 OneDrive 同步或位于其他盘，收纳文件夹会改为桌面里一个隐藏的 `.OpenFences` 文件夹。

少数项目无法移动，会改为挪到屏幕外隐藏：公共桌面（`C:\Users\Public\Desktop`，需要管理员权限）
里的快捷方式、"此电脑"/"回收站"，以及正被其他程序打开的文件。只有收纳了这类项目时，
"自动排列图标"和"将图标与网格对齐"才会被暂时关闭；不再需要时会自动恢复你原来的设置。

### 文件夹栅栏里显示的文件会怎样？

它们仍在原文件夹里。OpenFences 不会把它们移进收纳文件夹，删除这个栅栏或退出程序也不会改动它们。
不过它们就是你的真实文件：在栅栏里重命名、删除或把它拖到别处，文件夹里的内容会跟着变，和在资源管理器
里操作一样。一个文件夹栅栏最多显示 2,000 项，文件夹排在前面，不显示隐藏文件和系统文件。

文件夹栅栏打开期间，可以在资源管理器里重命名它的上级文件夹，但不经过 Windows Shell 的程序（如 `ren`、
git）不行。U 盘上的文件夹不做实时监视，而是每 15 秒重新读取一次。

### 自动收纳会收走哪些项目？

只收开启了该功能的栅栏所匹配的、桌面上**新出现**的项目。原本就在桌面上的，以及你从栅栏里拿出来的，
都会留在桌面上，除非你点 **立即收纳匹配的项目**。

名称匹配可以写多个词，用 `;` 或 `,` 分隔。带 `*` 或 `?` 的词需要匹配整个文件名，不带的表示"包含"。
按名称匹配优先于按类型匹配。

文件完整之后才会收纳：没下载完的文件和正被其他程序打开的文件不会动。超过 300 项的文件夹，以及与栅栏中
已有项目同名的项目，也不会自动收纳。程序刚启动时、栅栏隐藏时、鼠标按键按住时同样不会收纳。

如果桌面由 OneDrive 同步，收纳的项目会进入一个同样会被同步的隐藏文件夹，因此也会从你其他电脑的桌面上
消失，和手动拖进栅栏时一样。

### 如何卸载？

先关闭托盘 → **设置** → **开机启动**，再点托盘 → **退出（图标停留在原栅栏位置）**（文件会回到桌面），然后删除程序文件夹和
`%LOCALAPPDATA%\OpenFences`。如果没退出就删掉了程序，运行 `OpenFences.exe --restore-storage`，
或手动把 `%USERPROFILE%\OpenFences Storage` 里的文件移回桌面。

### 会向资源管理器注入代码吗？

不会。OpenFences 在自己的进程里，通过公开文档化的 Shell 接口（`IShellWindows`、`IFolderView2`、
`IShellFolder`）与桌面交互。即使 OpenFences 崩溃，资源管理器也不受影响。

### 检查更新会发送什么？

每天最多一次，向 `api.github.com` 发送一个匿名请求，User-Agent 为通用的 `OpenFences/<版本号>`。
只有你确认更新后，才会从 GitHub 下载新版本。可在托盘 → **设置** → **自动检查更新** 关闭检查。

## 性能

在 Windows 11 上实测（NativeAOT 发布版），启动时间为 33 个项目，其余为 48 个项目：

| | |
|---|---|
| 热启动 → 栅栏完整显示（含图标） | 0.24 秒 |
| 热启动 → 所有图标重新提取完成 | 0.31 秒 |
| 空闲 CPU | 30 秒内 0 毫秒 |
| 内存 | 21 MB（私有） |
| 绘制一个栅栏 | 0.3 毫秒，无垃圾回收 |

热启动指所需文件还在 Windows 的内存缓存里。登录后的第一次启动会更慢，因为所有内容都要从磁盘读取，
同时还有其他程序在启动：同一台电脑上，0.1 系列版本需要 4 到 12 秒。0.2.0 改为并行完成这些工作，但在真实登录时
的效果还没有测量。`openfences.log` 中的 `Startup:` 一行会显示你电脑上的实际时间。

## 从源码构建

需要 Windows 上的 .NET 11 SDK。

```powershell
dotnet build -c Release
dotnet test
dotnet publish src/OpenFences -c Release -r win-x64 -o publish   # 单个原生 exe
```

如果 `publish` 提示找不到平台链接器，请安装 Visual Studio Build Tools 的"使用 C++ 的桌面开发"工作负载。

`tests/OpenFences.Bench` 测量绘制一帧、处理壁纸和启动时各项查找的耗时，还能把栅栏的所有状态（三种缩放、三种主题）
和本页截图绘制成 PNG 文件。它不显示窗口，也不会动你的任何文件：

```powershell
dotnet run --project tests/OpenFences.Bench -c Release
dotnet run --project tests/OpenFences.Bench -c Release -- pictures bin/pictures
```

想试用自己构建的版本又不影响真实桌面，可以用沙盒模式。下面两个变量**同时**设置时，第二个文件夹会被当作
桌面，程序不会碰真实的桌面视图、注册表、登录任务，也不检查更新。它可以和平时运行的实例同时存在；如果
任一文件夹与真实桌面、收纳文件夹或设置文件夹相同、包含它们或位于其中，程序会拒绝启动（退出码 3）。
只设置其中一个并不是沙盒，所以请两个一起设置，用完后关掉这个 PowerShell 窗口。

```powershell
$env:OPENFENCES_DATA_DIR    = "$env:TEMP\OpenFences-sandbox\data"
$env:OPENFENCES_DESKTOP_DIR = "$env:TEMP\OpenFences-sandbox\desktop"
dotnet run --project src/OpenFences -c Release
```

实现原理（原生 Win32 + Direct2D、收纳文件夹、代码必须遵守的约束）见
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)（英文）。更新记录见 [CHANGELOG.md](CHANGELOG.md)（英文）。

## 参与贡献

欢迎提交问题和 Pull Request。提交前请运行 `dotnet test`；凡是改动文件移动或恢复逻辑的，请附带测试。

## 许可证

[MIT](LICENSE)。OpenFences 是独立项目，与 Stardock 及其 *Fences®* 产品没有任何关联。
