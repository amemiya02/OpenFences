<div align="center">

<img src="docs/images/icon.png" width="96" height="96" alt="OpenFences 图标">

# OpenFences

**开源、原生的 Windows 10 / 11 桌面图标整理工具。**<br>
把桌面图标收进半透明的 Fluent 风格分区（fence）：可折叠、可滚动、可吸附排列，平时不打扰你。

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
  <img src="docs/images/screenshot-light.png" width="720" alt="桌面上的四个 fence：Apps、Projects、Work，以及折叠起来的 Games，Windows 11 浅色主题">
</picture>

</div>

## 功能

**像 Windows 自带的一样**
- 半透明 Fluent 亚克力效果、圆角，跟随系统强调色，支持浅色和深色主题。
- fence 可以折叠成只剩标题栏；鼠标悬停在折叠的 fence 上会临时展开（托盘 → *Peek rolled-up fences
  on hover*，默认开启），拖着文件经过也会展开。
- fence 会吸附屏幕边缘、并排对齐；按住 <kbd>Alt</kbd> 可自由摆放。
- 每个 fence 可单独调透明度，从实心到只显示图标和文字（<kbd>Ctrl</kbd> + 鼠标滚轮）。
- 每个 fence 可单独设置图标大小、按名称排序，内容多时平滑滚动。
- 记住每个 fence 所在的显示器和贴靠的边，插拔显示器、改分辨率或缩放后位置依然正确。

**用的是你真实的文件和真正的资源管理器**
- 原生的资源管理器右键菜单，支持拖进拖出、<kbd>F2</kbd> 重命名、<kbd>Del</kbd> 删除到回收站、
  <kbd>Ctrl</kbd>+<kbd>C</kbd>/<kbd>X</kbd>/<kbd>A</kbd>、键盘导航和缩略图。
- 收进 fence 的文件不会在桌面上闪现，刷新（<kbd>F5</kbd>）或"自动排列"之后也不会：
  OpenFences 运行时，这些文件放在收纳文件夹里。少数无法移动的项目除外（[详见常见问题](#openfences-运行时我的文件在哪里)）。
- 退出 OpenFences 后桌面恢复正常，图标按原来 fence 的位置排好。

**轻量、快速**
- 单个约 10 MB 的原生可执行文件。不需要安装 .NET，不需要管理员权限，不向资源管理器注入任何东西。
- 启动后约 0.3 秒 fence 就完整显示，空闲时几乎不占 CPU。
- 一登录就启动，不用排在 Windows 启动队列的末尾。
- 通过 GitHub Releases 检查更新，每次下载都会用 SHA-256 校验。

## 安装

1. 从[最新版本](https://github.com/amemiya02/OpenFences/releases/latest)下载
   `OpenFences-<版本号>-win-x64.zip`。
2. 解压到任意位置（例如 `%LOCALAPPDATA%\Programs\OpenFences`），运行 `OpenFences.exe`。
3. 可选：托盘图标 → **Start with Windows**（开机启动）。这会为你的账户注册一个登录时运行的计划任务。

> [!NOTE]
> 程序暂未进行代码签名，首次运行时 SmartScreen 可能会提示。每个版本都附带 `.sha256` 文件，
> 可以用 `Get-FileHash OpenFences-<版本号>-win-x64.zip` 校验。

**系统要求：** Windows 10 2004 及以上版本，或 Windows 11（x64）。

## 使用方法

| 想要… | 操作 |
|---|---|
| 新建 fence | 托盘图标 → **New fence**，或任意 fence 的 ⋯ → **New fence** |
| 收纳项目 | 把桌面图标拖进 fence。从文件夹或其他程序拖来的文件会直接进入 fence |
| 拿出项目 | 拖到桌面上，或右键 → **Remove from fence** |
| 移动 / 调整大小 | 拖动标题栏或空白处移动；拖动边缘调整大小 |
| 折叠 | 双击标题，或点击折叠按钮。鼠标悬停可临时展开 |
| 重命名 | ⋯ → **Rename fence**；选中项目后按 <kbd>F2</kbd> 重命名项目 |
| 透明度 | ⋯ → **Transparency**，或在 fence 上按住 <kbd>Ctrl</kbd> 滚动鼠标滚轮 |
| 打开 / 选择 | 双击或 <kbd>Enter</kbd>；方向键、<kbd>Home</kbd>/<kbd>End</kbd>、<kbd>Ctrl</kbd>+<kbd>A</kbd> |
| 退出 | 托盘图标 → **Exit (icons stay where the fences were)**。收纳的文件会回到桌面 |

设置和布局保存在 `%LOCALAPPDATA%\OpenFences`，托盘 → **Open settings folder** 可直接打开。

<details>
<summary><b>命令行参数</b></summary>

| 参数 | 作用 |
|---|---|
| `--diagnose` | 只读的健康检查报告，写入设置文件夹中的 `diagnose.txt` |
| `--bench` | 帧耗时、内存和 GC 报告（`bench.txt`），不移动任何东西 |
| `--restore-storage` | 不启动界面，把收纳文件夹里的所有文件移回桌面。OpenFences 正在运行时不做任何事 |

</details>

## 常见问题

### OpenFences 运行时，我的文件在哪里？

在 `%USERPROFILE%\OpenFences Storage`。资源管理器会显示桌面文件夹里的所有东西，所以要让收进
fence 的文件永远不在桌面上闪现，唯一的办法是让它暂时不在桌面文件夹里。

- 收纳文件夹和桌面在同一个盘上，移动只是改路径，不会复制文件。
- 绝不覆盖同名文件，遇到重名会改成"名字 (2)"。
- 把项目拿出 fence、删除 fence 或退出 OpenFences，文件都会移回桌面。
- 程序崩溃或断电后，文件安全地留在收纳文件夹里，下次启动时自动接上。
- 如果桌面由 OneDrive 同步或位于其他盘，收纳文件夹会改为桌面里一个隐藏的 `.OpenFences` 文件夹。

少数项目无法移动，会改为挪到屏幕外隐藏：公共桌面（`C:\Users\Public\Desktop`，需要管理员权限）
里的快捷方式、"此电脑"/"回收站"，以及正被其他程序打开的文件。只有收纳了这类项目时，
"自动排列图标"和"将图标与网格对齐"才会被暂时关闭；不再需要时会自动恢复你原来的设置。

### 如何卸载？

先关闭托盘 → **Start with Windows**，再点托盘 → **Exit (icons stay where the fences were)**（文件会回到桌面），然后删除程序文件夹和
`%LOCALAPPDATA%\OpenFences`。如果没退出就删掉了程序，运行 `OpenFences.exe --restore-storage`，
或手动把 `%USERPROFILE%\OpenFences Storage` 里的文件移回桌面。

### 会向资源管理器注入代码吗？

不会。OpenFences 在自己的进程里，通过公开文档化的 Shell 接口（`IShellWindows`、`IFolderView2`、
`IShellFolder`）与桌面交互。即使 OpenFences 崩溃，资源管理器也不受影响。

### 检查更新会发送什么？

每天最多一次，向 `api.github.com` 发送一个匿名请求，User-Agent 为通用的 `OpenFences/<版本号>`。
只有你确认更新后，才会从 GitHub 下载新版本。可在托盘 → **Check for updates automatically** 关闭检查。

## 性能

在 Windows 11 上实测，fence 中共 33 个项目（NativeAOT 发布版）：

| | |
|---|---|
| 启动 → fence 完整显示（含图标） | 0.27 秒 |
| 启动 → 所有图标重新提取完成 | 0.55 秒 |
| 空闲 CPU | 30 秒内 0–16 毫秒 |
| 内存 | 21–26 MB（私有） |
| 单帧渲染（Direct2D） | 0.8 毫秒，无垃圾回收 |

## 从源码构建

需要 Windows 上的 .NET 11 SDK。

```powershell
dotnet build -c Release
dotnet test
dotnet publish src/OpenFences -c Release -r win-x64 -o publish   # 单个原生 exe
```

如果 `publish` 提示找不到平台链接器，请安装 Visual Studio Build Tools 的"使用 C++ 的桌面开发"工作负载。
README 中的截图由程序本身配合演示布局渲染：`docs/screenshots/make-screenshots.ps1 -Exe publish/OpenFences.exe`。

实现原理（原生 Win32 + Direct2D、收纳文件夹、代码必须遵守的约束）见
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)（英文）。更新记录见 [CHANGELOG.md](CHANGELOG.md)（英文）。

## 参与贡献

欢迎提交问题和 Pull Request。提交前请运行 `dotnet test`；凡是改动文件移动或恢复逻辑的，请附带测试。

## 许可证

[MIT](LICENSE)。OpenFences 是独立项目，与 Stardock 及其 *Fences®* 产品没有任何关联。
