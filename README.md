# DraftWhiteboard

一张纯白、无限大的草稿纸。为带触控屏和手写笔（MPP / Windows Ink，例如 ASUS Pen）的 Windows 笔记本设计：打开就写，没有登录、云同步、贴纸、文本框这些东西。

*A minimal, fast handwriting scratch paper for Windows pen-and-touch laptops. Pure white infinite canvas, pressure-sensitive ink, strict pen/finger separation, local auto-save. C# + WPF, MIT licensed.*

## 功能

- **压感书写**：笔宽随压力变化，有起笔收笔的笔锋；落笔时的墨迹在独立的实时线程上绘制，不等 UI 线程。
- **手笔分离**：只有笔能写字；单指平移，双指捏合无级缩放；笔靠近屏幕时自动屏蔽手掌和手指。
- **无限画布**：纯白背景，上下左右都没有边界；只渲染视口附近的内容，写了几万笔照样滑动。
- **笔上的两个侧键**：前侧键（橡皮键）按住是整笔擦除，松开就恢复书写；后侧键（笔身键）按住画套索，圈住的笔迹可以拖动。
- **多页、多文件**：右下角翻页和新建页；左上角新建、切换、删除文件。每页的缩放和位置单独记忆。
- **工具栏**：6 种预设颜色 + 自定义取色、3 档笔粗、橡皮、套索、撤销/重做。书写时工具栏自动变淡。
- **本地自动保存**：笔迹以 `.isf` 格式静默保存，下次打开恢复所有文件和页面。

## 安装

到 [Releases](../../releases) 下载：

- `DraftWhiteboard-x.y.z-win-x64.msi`：安装包。安装到 `Program Files\DraftWhiteboard`，在开始菜单添加快捷方式；需要管理员权限。
- `DraftWhiteboard-x.y.z-win-x64-portable.exe`：免安装单文件版，双击即用。

两者都自带 .NET 运行时，目标电脑不需要另外安装任何东西。需要 64 位 Windows 10 / 11。

安装包没有数字签名，Windows SmartScreen 可能会提示"未知发布者"。

## 操作

| 输入 | 作用 |
| --- | --- |
| 笔尖 | 书写 |
| 笔的前侧键（按住）/ 笔尾橡皮 | 整笔擦除 |
| 笔的后侧键（按住） | 套索选择；落在选区上拖动即可移动 |
| 单指 | 平移（带惯性） |
| 双指 | 缩放 |
| 鼠标左键 / 右键 / 中键 | 书写 / 擦除 / 平移 |
| 滚轮，`Shift`+滚轮，`Ctrl`+滚轮 | 上下滚动，左右滚动，缩放 |

| 快捷键 | 作用 |
| --- | --- |
| `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做 |
| `Ctrl +` / `Ctrl -` / `Ctrl+0` | 放大 / 缩小 / 回到 100% |
| `PageUp` / `PageDown` | 上一页 / 下一页 |
| `Delete` / `Esc` | 删除选中的笔迹 / 取消选择 |

侧键按 MPP 笔的标准上报方式识别：橡皮键让系统把笔报告为"橡皮端"，笔身键是系统里的"笔右键"。如果你的笔两个键的作用反了，欢迎提 issue。

## 数据位置

笔记保存在 `%LOCALAPPDATA%\DraftWhiteboard`：

```
library.json                 文件列表、当前文件、笔的颜色和粗细
files\<id>\notebook.json     页面列表和每页的视口
files\<id>\page-<id>.isf     每页的笔迹（Ink Serialized Format）
```

卸载不会删除笔记。设置环境变量 `WHITEBOARD_DATA` 可以把数据放到别的目录。

## 从源码构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

```powershell
dotnet run -c Release --project src\DraftWhiteboard\DraftWhiteboard.csproj
```

或者双击 `run.cmd`。

生成安装包和免安装版（输出到 `artifacts\`，WiX 工具集会通过 NuGet 自动获取）：

```powershell
.\build.ps1 -Version 1.0.0
```

## 实现概要

```
src\DraftWhiteboard\
  Ink\InkSurface.cs          画布控件：输入分流、视口、擦除、套索、撤销
  Ink\WetInkRenderer.cs      实时墨迹（DynamicRenderer，运行在笔线程上）
  Ink\StrokeTessellator.cs   中点二次贝塞尔拟合 + 压感轮廓
  Ink\TileRasterizer.cs      后台图块光栅器（解析抗锯齿，纯 CPU）
  Ink\InkPage.cs             页面、稀疏多级网格索引、撤销栈
  Storage\                   多文件库与 .isf 自动保存
  MainWindow.xaml(.cs)       工具栏、分页器、文件列表
installer\                   WiX 安装包工程
```

- **输入分流**：`StylusPlugIn` 在实时笔线程上按数字化仪类型判断，只有笔的数据包出墨；触摸走 WPF Manipulation；笔悬停、书写或刚离开 250 ms 内的触点，以及大面积触点，一律丢弃。
- **无限画布**：没有画布尺寸。笔画放在以网格坐标为键的稀疏多级网格里（第 L 级格子边长 512·2^L），写到哪里才出现图块。
- **渲染**：视口附近的图块在线程池上被光栅化成位图，滑动时只是平移贴图；刚写下的笔画先以矢量叠在位图上，稍后在后台合并进去。放大超过约 2.5 倍设备像素比时改用矢量渲染。
- **保存**：UI 线程只做快照，序列化和写盘在后台线程，先写临时文件再原子替换。

开发用开关：`--stress N` 生成 N 条随机笔画，`--stress N --bench` 跑一次自动滑动基准并把结果写到数据目录的 `bench.txt`。

## 已知限制

- 放得很大时笔迹很密的页面滑动会变慢。
- 相邻图块之间的笔画叠放顺序是近似的。
- 还不能删除单页、重命名文件；选区只能移动和删除，不能缩放或复制。

## 许可证

[MIT](LICENSE)
