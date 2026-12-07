# 图转 · TuZhuan

**Windows 上最省事的图片批量转换 + 压缩工具。绿色、免费、无广告、不联网。**

解压 → 双击 `TuZhuan.exe` → 拖入图片 → 转完。没有安装向导，不写系统目录，不要管理员权限。

![图转主界面](docs/screenshot.png)

<p align="center"><sub>图转 1.1.0 主界面（缩略图视图）｜作者 <b>lovefc</b> ｜ <a href="https://github.com/lovefc/TuZhuan">github.com/lovefc/TuZhuan</a></sub></p>

---

## 特点

- **零安装**：`TuZhuan.exe` 仅约 226 KB，目标机只用 Windows 自带的 .NET Framework 4.8（Win10 1809+ / Win11 出厂即有）
- **整包约 5.6 MB**：图片编解码由随包的轻量引擎完成，不用另装任何图像软件，也不联网下载组件
- **转换 + 压缩一次完成**：同一次解码编码里把质量/采样一起设好，不做第二遍
- **三种压缩模式**：不压缩 / 按质量 / 按目标大小（自动搜索质量，必要时降分辨率）
- **右键菜单 + 系统托盘**：多选文件右键直接转 PNG（无界面、同目录、绝不覆盖），托盘常驻、可开机启动
- **不打扰**：结果只走状态栏，不弹窗；失败原因写日志并在状态列直接给出友好归因
- **干净**：不写 Program Files、不写 HKLM、不要求管理员，只动 `HKCU` 的右键菜单与开机启动项

## 快速开始

1. 下载 Release 压缩包，解压到任意目录（例如 `D:\Tools\TuZhuan`）。
2. 双击 `TuZhuan.exe`。
3. 把图片或整个文件夹拖进窗口，选输出格式，点「开始转换」。

输出默认落在**原图所在目录的 `Converted` 子文件夹**，原图永不修改。

```text
publish\
├─ TuZhuan.exe            # 主程序
├─ TuZhuan.exe.config     # 高 DPI / 长路径配置（必须随 exe 一起分发）
├─ gm\                    # 内置图片处理引擎（DLL / 模块 / 配置）
├─ README.md
├─ config.json            # 首次运行自动生成：界面与压缩设置
└─ logs\                  # 每次转换的明细日志
```

> 分发时请打包**整个目录**，只拷 exe 会提示「转换组件未就绪」。

## 支持格式

| | 说明 |
|---|---|
| **输入** | `jpg jpeg jpe jfif png bmp gif tif tiff ico tga pcx ppm pgm pbm pnm xbm xpm wbmp webp` `pdf ps eps svg svgz mng` |
| **输出** | JPG、PNG、BMP、GIF、TIFF、TGA、WebP、PDF、**ICO（多尺寸 16~256）**，以及「其他格式…」里当前引擎可写的全部格式 |
| **不支持** | HEIC/HEIF、AVIF、JXL、JXR、EXR、QOI、PSD、DPX、HDR、相机 RAW（Windows 版引擎未编入这些依赖） |

清单之外的扩展名**直接跳过，不弹窗**，只在状态栏汇总一句、明细写日志 —— 拖一个混杂的文件夹不会被几十个提示框淹没。

SVG 只读不写；PDF/EPS/PS 写入需要额外的 PDF 渲染组件（不随包）。

## 压缩

| 模式 | 行为 | 适用 |
|---|---|---|
| 不压缩（默认） | 只换格式，沿用原质量参数 | 全部 |
| 按质量 | 指定质量编码；PNG 固定用最高压缩档（无损） | JPG / WebP / PNG |
| 按目标大小 | 给定 KB/MB，二分搜索质量，仍超标可降分辨率 | JPG / WebP |

四个防呆设计，都是从实际翻车里学来的：

1. **只保留更小的结果**：压缩后比原图还大就丢弃（86 KB 的 JPG 用 q85 重压会变成 103 KB，这种事不该发生）
2. **已达标直接跳过**：原图本来就 ≤ 目标，不动、不产生输出
3. **同格式重压是有损的**：JPG→JPG 每编一次掉一次画质，界面会明说
4. **原图永不修改**：输出始终另存

## 命令行

```text
TuZhuan.exe --convert "C:\a.jpg" "C:\b.png"   # 带入文件打开主界面
TuZhuan.exe --quick "C:\a.jpg"                # 无界面快速转换后退出
TuZhuan.exe --register [--quiet]              # 注册资源管理器右键菜单
TuZhuan.exe --unregister [--quiet]            # 卸载右键菜单
TuZhuan.exe --minimized                       # 静默驻留托盘（开机启动用）
```

- 退出码：`0` 正常 / `1` 有失败项 / `2` 缺少转换组件
- 路径含空格、中文、特殊字符均可；多选右键时用命名信号量把并发限制在 4 个进程
- 主实例已在运行时，`--convert` 会把文件交给它并立即退出；500 ms 聚合窗口用于合并资源管理器连续拉起的多个进程

## 从源码构建

需要 **.NET SDK 8**（编译用）与 **.NET Framework 4.8 引用程序集**（SDK 还原时自动拉 NuGet 包）。

```bat
publish.bat
```

或：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\publish.ps1
```

脚本会自己处理环境：找不到 `dotnet` 时**自动下载 SDK 并安装到当前用户目录**（无需管理员），然后编译、复制 `runtime\gm` 到 `publish\gm`、自检产物，最后输出主程序体积与整包体积。

`publish.bat` 只是一个双击入口，负责绕过 PowerShell 执行策略后把参数转交给 `publish.ps1`，构建逻辑只有一份。

## 项目结构

```text
TuZhuan\
├─ src\TuZhuan\        # C# / WinForms / .NET Framework 4.8，零第三方 NuGet 包
│  ├─ Program.cs       # 入口：命令行解析、单实例、托盘
│  ├─ Core\            # 转换、压缩、缩略图、右键菜单、日志
│  └─ UI\              # 主窗口、关于、其他格式
├─ runtime\gm\         # 图片处理引擎运行时（构建时复制到 publish\gm）
├─ docs\screenshot.png # 主界面截图
├─ publish.ps1         # 构建脚本（自动补环境）
├─ publish.bat         # 双击入口，转发给 publish.ps1
└─ 测试清单.md          # 手工验收与回归用例
```

## 已知限制

- 动画 / 多页文件**默认只取第一帧**，可勾选「转换全部帧/页」输出序列
- 取消「保留 EXIF」会连 ICC 色彩配置一起移除（无损减体积最划算的一步）
- PNG 无法按目标大小压缩，只能最高压缩档（无损）；GIF/BMP/TGA/TIFF/ICO 没有有效压缩参数
- 移动程序目录后，右键菜单需**取消勾选再勾选**一次以刷新绝对路径

## 致谢与许可

图片处理引擎基于 [GraphicsMagick](https://www.graphicsmagick.org/)（MIT 风格许可），随包运行时的许可证文本见 `publish\gm\licenses\`。

本项目由 **lovefc** 开发维护 · <https://github.com/lovefc/TuZhuan>
