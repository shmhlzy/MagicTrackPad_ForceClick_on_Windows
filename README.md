# TrackpadForceClick 2.6.2

在 Windows 11 上，用 Apple 妙控板按一下选中文件，再往下按一点，就能预览。

假如一个文件夹里有十几份名字差不多的 PDF，你可以按住一份看看首页，松手关掉，再按下一份。找到要的那份，再双击打开。

**[下载 TrackpadForceClick 2.6.2 便携版（Windows x64）](https://github.com/shmhlzy/MagicTrackPad_ForceClick_on_Windows/releases/download/v2.6.2/TrackpadForceClick-2.6.2-Windows-x64-Portable.zip)** · [查看版本说明](https://github.com/shmhlzy/MagicTrackPad_ForceClick_on_Windows/releases/tag/v2.6.2)

## 第一次用，先看这里

你需要一台运行 **Windows 11 x64** 的电脑和一块 **USB-C 版 Apple Magic Trackpad（型号 A3120）**。可以用蓝牙，也可以插 USB 线。

| 需要装什么 | 有什么用 |
| --- | --- |
| [MagicTrackpad2ForWindows v2.3](https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3) | 由 [vitoplantamura](https://github.com/vitoplantamura/MagicTrackpad2ForWindows) 维护的**第三方开源驱动**，负责让 Windows 读取妙控板的压力数据、控制振动。需要另行安装。 |
| TrackpadForceClick 2.6.2 | 本仓库提供的应用，负责识别第二段按压、调节手感和预览文件。下载上面的便携版即可。 |

1. **安装驱动。** 按上表中驱动发布页的说明操作。已经装好该驱动的用户可以跳过这一步。
2. **运行应用。** 把便携版 ZIP 完整解压到一个文件夹，双击 `TrackpadForceClick.exe`。旁边的 DLL 和 `tools` 文件夹要一起保留。
3. **试一下手感。** 在设置窗口的空白处单指按下，听到或感觉到第一次点击后，继续加力。第二次振动就是深按反馈。接着去资源管理器里找一张图片试试。

如果提示「蓝牙振动需要授权」，点「授权本次振动…」，在 Windows 弹窗中确认。用妙控板移动一下指针，再点「试振第二段」。这次授权会在程序退出时结束。

**从旧版升级**时，先右键单击托盘图标，选择「退出」，再解压并运行新版。原来的手感和预览设置会保留。

## 在哪里可以预览？

- **资源管理器和桌面**　直接深按文件名或图标。想换一个文件，移到它上面再深按一次。
- **“打开”“另存为”“选择文件夹”窗口**　在右侧列表中深按已有的文件或文件夹。看完可以接着选文件，键盘焦点仍留在对话框里。
- **Everything**　在搜索结果里深按文件名或图标。程序会核对这一行的完整路径，不需要插件，也不会读写剪贴板。

想松开手慢慢看？在「两段压感与预览」里勾选「松手后保留预览」，就能翻页、滚动正文或展开压缩包目录。看完点右上角的 ×。如果希望点到别处时自动收起，再勾选「预览窗口失去焦点时关闭」。

## 能看到哪些内容？

| 文件 | 预览内容 |
| --- | --- |
| 图片和相机 RAW | 先显示可用的缩略图，再换成清晰图。底部显示图片尺寸和文件大小。部分格式需要 Windows 安装相应的解码器。 |
| PDF、Visio | 可以翻页。Visio 模具可浏览母版形状，旧版 Visio 文件可查看保存的缩略图。 |
| Word、Excel、PowerPoint | Word 看首页，Excel 看首张可见工作表的前 60 行、12 列，PowerPoint 看第一张可见幻灯片和备注。也支持常用模板和旧版 Office 文件。 |
| CAD 图纸 | DWG、DWT 和 DXF 可以重绘二维图形。DWF 和 DWFx 可以翻看文件里保存的各页预览图。 |
| 文本、代码、网页 | 文本可以滚动、选择和复制。保存的网页按离线内容显示。 |
| ZIP、7z、RAR、TAR | 展开目录树，查看压缩包里的文件和大小。 |
| 文件夹及其他文件 | 查看缩略图、类型、大小、修改时间等信息。 |

内置预览无需安装 Microsoft Office 或 PowerToys。复杂排版和部分 CAD 图元可能会简化或省略。安装了 [PowerToys](https://learn.microsoft.com/zh-cn/windows/powertoys/peek) 的用户，在部分预览窗口中还能选择「用原版 Peek 预览」。

<details>
<summary>为什么 CAD 图纸刚弹出来有点糊，过一会儿才变清楚？</summary>

DWG 和 DWT 通常会带一张小图，程序先用它打开预览，再根据图元重绘。看到「保存视图」时，说明程序还原了绘图软件保存的二维取景范围。文件保存在图纸空间时，会优先显示布局。

如果保存的视图和布局都不可用，程序会尝试找出图形最集中的区域，避免远处几段零散文字把整张图缩到角落。底栏显示「主体范围」时，远处的图元可能在画面之外。无法可靠区分时，会显示所有可绘制的图形。

超过 128 MiB 的 DWG 或 DWT 会跳过高清重绘。网络图纸最多等待 60 秒。如果重绘失败，已有的缩略图会保留。整个过程不会修改原图。

</details>

## 怎么调到顺手？

默认情况下，在普通应用里深按也会有第二下振动。只想在看文件时感到这一下，可以取消「在所有应用中启用两段反馈」，保留「启用文件深按预览」。如果只想要两段手感，反过来勾选即可。

在「驱动设置」里可以选轻、中、重或最大反馈。怕打扰旁人，可以在轻、中、重档勾选「两段使用静音点击」。建议先试「中」档。如果手感不合适，再选「自定义」。

- **经常误触**　调高第二段最低压力，或增加第二段最小加力。
- **按得很重也没反应**　试着把第一下按轻一点，给第二段留出加力的余地。也可以适当调低第二段最小加力。
- **想让振动更明显**　调高相应阶段的振动强度。触发需要多大力，和触发后振得多强，可以分开调。

打开「驱动设置」只会读取当前配置。点「应用档位和驱动设置」后，涉及驱动的更改可能需要管理员授权。若提示尚未生效，重新连接妙控板即可。

## 遇到问题

**有第二下振动，但没弹出预览。** 先确认勾选了「启用文件深按预览」。只选一个文件，按住时别拖动。多选、重命名、按住修饰键或无法确认文件路径时，程序会跳过预览。

**Everything 里有些文件按不出来。** 先让 Everything 窗口处于前台，直接按文件名或图标。想按「路径」或「大小」也能选中文件，可以在 Everything 里开启「整行选择」。如果提示权限不足，检查两个程序是否以相同权限运行。

Everything 1.4、1.5 建议显示「名称」和「路径」两列。遇到不认识的列名时，程序会尝试从状态栏或焦点项读取完整路径。不同列给出的文件路径有冲突时，会跳过这次预览。旧版 1.3 请打开状态栏，勾选「状态栏显示选中内容」，确认选中文件后能在底部看到完整路径。[状态栏格式说明](https://www.voidtools.com/forum/viewtopic.php?t=5216)

**在文件选择窗口里搜到了同名文件。** 切到「详细信息」视图，右键单击列标题，勾选「文件夹」。程序会用所在目录核对你按下的那一项。某些旧式对话框、虚拟目录或手机里的文件可能无法预览。

**OneDrive 文件只显示属性。** 对于仅在线或只下载了一部分的文件，深按不会主动下载正文。等文件完整保存在本机后，再深按即可。网络共享和映射盘也能用，连接超时时会显示提示。如果文件位于目录联接、卷挂载点或符号链接下，或者路径经过无法核实的 DFS 链接，程序可能只显示属性。可以改从文件的实际目录打开预览。

**想查清是哪一步没成功。** 在设置里打开「记录最近深按」，再试一次，然后查看「最近深按记录」。这里能看到压力、耗时和结束原因。最多保留八次，只存在内存中，不记录文件名和路径。关闭记录或退出程序就会清空。

## 启动、退出和卸载

关闭设置窗口后，程序会留在系统托盘。双击托盘图标可以重新打开设置，右键选择「退出」可以彻底关闭。设置保存在 `%LOCALAPPDATA%\TrackpadForceClick`。

日常使用建议以普通权限运行。想开机后自动运行，可以勾选「登录 Windows 后在托盘启动」。如果同时启用「以管理员身份启动」，内置预览也会以管理员权限运行。升级后第一次启动可能需要重新授权。

卸载应用时，先取消两个启动选项，从托盘退出，再删除解压目录。第三方驱动独立安装，删除应用不会卸载驱动。

<details>
<summary>从源码构建和运行测试</summary>

在 Windows 11 x64 上安装包含 `UnionMetadata\Windows.winmd` 的 Windows SDK。构建脚本使用系统自带的 .NET Framework 编译器，首次运行会从 NuGet 下载固定版本的 CAD 依赖并校验哈希。

在仓库根目录打开 PowerShell，运行以下命令即可构建并测试。

```powershell
.\build.ps1 -Tests
```

程序会生成在 `release` 目录下。复制到其他电脑时，请带上同目录的 DLL 和 `CAD-DEPENDENCIES.txt`。自行构建时，如需 7-Zip 支持，可把 `7z.exe` 和 `7z.dll` 放进程序目录下的 `tools\7-Zip`。

要在桌面上检查预览窗口，可以运行 `.\obj\TrackpadForceClick.Checks.exe --local-preview-smoke`。检查文件选择器搜索可用 `--common-picker-search-smoke`，检查缩放可用 `--preview-dpi-smoke`。

</details>

## 许可证

TrackpadForceClick 采用 [MIT 许可证](LICENSE)。图像预览中的部分代码来自 Microsoft PowerToys Peek。相关授权见 [第三方声明](THIRD-PARTY-NOTICES.txt) 和 [CAD 依赖](CAD-DEPENDENCIES.txt)。

第三方开源驱动 [MagicTrackpad2ForWindows](https://github.com/vitoplantamura/MagicTrackpad2ForWindows) 采用 [GPLv2](https://github.com/vitoplantamura/MagicTrackpad2ForWindows/blob/master/LICENSE)，由驱动项目单独发布。
