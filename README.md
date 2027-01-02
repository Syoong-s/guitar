<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="src/FretStudio/Assets/logo-dark.png">
    <img src="src/FretStudio/Assets/logo.png" alt="" width="36" height="36" align="absmiddle">
  </picture>
  弦页 · Fret Studio
</h1>

<p align="center">在 Windows 11 上离线练吉他。把录音转成谱，跟着指板慢练，弹奏时自动翻页。</p>

<p align="center">
  <strong><a href="https://github.com/Syoong-s/guitar/releases/tag/v1.5.1">下载 v1.5.1</a></strong> ·
  <a href="https://cdn.jsdelivr.net/gh/Syoong-s/guitar@4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4">换把演示</a> ·
  <a href="#客户端演示">客户端演示</a> ·
  <a href="#指板动效对照">指板对照</a> ·
  <a href="docs/QuickStart.md">上手指南</a>
</p>

**v1.5.1 改进了双吉他分谱和推弦提示**　两把琴同时起音时，专业识谱会分别追踪主音与节奏。练独奏时，六线谱和指板会一起提示推多高、何时回落，以及滑到哪一品。[查看识谱界面](#从录音或已有曲谱开始) · [本版更新](docs/releases/v1.5.1.md)

## 智能跟随指板

从 19 品回到 1 品时，指板会提前展开，让你看清两边的落点。换把后再平滑放大新把位。遇到短暂折返，指板保持宽视野，空弦列始终固定。

<a href="https://cdn.jsdelivr.net/gh/Syoong-s/guitar@4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/high-shift.png">
    <img src="docs/media/fretboard-shifts.gif" alt="点击观看有声演示。第 19 品还在发声时，指板先展开到第 1 品，换到 C 和弦后再放大低把位。" width="100%">
  </picture>
</a>

**[▶ 《越岭练习曲》完整演示 · 30 秒 · 60 fps](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4)**　[下载 MP4](https://raw.githubusercontent.com/Syoong-s/guitar/4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4)

[0:13 高把位](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4#t=13.125) [0:17.5 从 19 品回到 1 品](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4#t=17.5) [0:22.5 短暂往返](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@4f42e635bd89f05bee9ff4b51963e043c59adee4/docs/media/fretboard-shifts.mp4#t=22.5)

**跟着试一遍**　把 ZIP 中的[《越岭练习曲》](samples/越岭练习曲.fret)拖进窗口，选择「一体」和「品位」，按 **D** 放大。拖选第 8–9 小节，从 60% 速度开始循环练习。按 **N** 查看每小节提示。

「一体」视图默认开启智能跟随，示范播放和麦克风跟弹都可使用。想固定整首或循环段的显示范围，可在「指板与翻页」关闭「智能跟随指板」。

## 下载与上手

| Windows 11 电脑 | 直接运行 | 完整包（含示例） |
| --- | --- | --- |
| Intel / AMD | [x64 EXE](https://github.com/Syoong-s/guitar/releases/download/v1.5.1/FretStudio-1.5.1-win-x64.exe) | [x64 ZIP](https://github.com/Syoong-s/guitar/releases/download/v1.5.1/FretStudio-1.5.1-win-x64.zip) |
| Windows on ARM | [ARM64 EXE](https://github.com/Syoong-s/guitar/releases/download/v1.5.1/FretStudio-1.5.1-win-arm64.exe) | [ARM64 ZIP](https://github.com/Syoong-s/guitar/releases/download/v1.5.1/FretStudio-1.5.1-win-arm64.zip) |

[v1.5.1 发布页](https://github.com/Syoong-s/guitar/releases/tag/v1.5.1) · [更新说明](docs/releases/v1.5.1.md) · [源码包](https://github.com/Syoong-s/guitar/releases/download/v1.5.1/FretStudio-1.5.1-source.zip) · [SHA-256 校验值](https://github.com/Syoong-s/guitar/releases/download/v1.5.1/SHA256SUMS.txt)

大多数电脑选 **x64**，骁龙等 ARM 电脑选 **ARM64**。下载 EXE 后双击运行，无需注册、联网或另装 .NET。首次启动会解压运行组件。ZIP 另含便携启动入口、中文识谱指南和示例曲谱，请先完整解压。

**从录音自动识谱需要支持 DirectML 的显卡。** 三档识谱都在本地使用 GPU，显卡不可用时不会切换到 CPU 推理。仍可打开、编辑和播放已有曲谱。[查看设备要求](docs/Transcription.md#在家用电脑运行)

程序未签名，Windows 可能提示未知发布者。x64 已在 Windows 11 上验证显卡推理，ARM64 尚未经 Windows 真机验证。

**第一次练习**　打开内置的《海岸晨光》，按空格播放或暂停。点谱面选起点，按 **L** 循环当前小节。想练换和弦，可打开《橘色列车》，把速度降到 65%，拖选前两小节反复弹 G 和 D。

**刚开始学吉他**　把 ZIP 示例中的[《微光练习曲》](samples/微光练习曲.fret)拖进窗口，保存到曲谱库。全曲 40 秒，从空弦过渡到换和弦和扫弦。按 **N** 查看每小节的练习提示。

## 客户端演示

<a href="https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/client-demo.mp4">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/practice.png">
    <img src="docs/media/client-demo.gif" alt="播放客户端完整演示。练习《海岸晨光》时，五线谱、六线谱和指板同步标出当前音与下一音。" width="100%">
  </picture>
</a>

**[▶ 客户端演示 · 30.6 秒](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/client-demo.mp4)**　[下载 MP4](https://raw.githubusercontent.com/Syoong-s/guitar/main/docs/media/client-demo.mp4)

[0:04 放大](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/client-demo.mp4#t=4.1) [0:11 跟随](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/client-demo.mp4#t=10.9) [0:24 回顾](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/client-demo.mp4#t=24.24) [0:27 慢练](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/client-demo.mp4#t=27.2)

视频用《海岸晨光》的合成琴声模拟跟弹。中途停两秒，谱面也会等你。[真人录音翻页测试](docs/Following.md)

## 指板动效对照

《橘色列车》从 G 换到 D。视频同步展示 **流光、渐显、透视**，练习时可任选一种。

<a href="https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/fretboard-comparison.mp4">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/board-comparison.png">
    <img src="docs/media/fretboard-comparison.gif" alt="播放指板动效对照。流光沿弦靠拢，渐显在原位点亮圆环，透视让琴颈向远处收窄。" width="100%">
  </picture>
</a>

**[▶ 动效对照 · 12.3 秒 · 60 fps](https://cdn.jsdelivr.net/gh/Syoong-s/guitar@f3d46479bee5edd415d10a2e679cb4bde46ee8a8/docs/media/fretboard-comparison.mp4)**　[下载 MP4](https://raw.githubusercontent.com/Syoong-s/guitar/main/docs/media/fretboard-comparison.mp4)

- **按哪里**　实心点是当前音，空心圈是下一音。小点标出后面要用的弦位。点预告可以跳到那一拍。
- **什么时候拨**　默认的「流光」沿琴弦向指位靠拢。圆环走满时拨弦。实心点外又出现一圈，就在原位再拨一次。
- **怎么切换**　点指板右上角的滑杆预览动效。按 **D** 放大演奏区，按 **R** 切换一体、下落、指板或双栏。

<details>
<summary>查看放大指板、深色透视和下落音轨</summary>

![放大后的双谱和指板](docs/images/stage.png)

| 原位再拨与换和弦 | 深色透视与品位数字 |
| --- | --- |
| ![原位再拨的外圈和换和弦的空心圈](docs/images/strum-change.png) | ![深色透视指板](docs/images/perspective.png) |

下落音轨从左到右默认是 6 弦到 1 弦。数字表示品位，0 是空弦，数字落到白线时拨弦，拖尾表示时值。支持左手镜像和三档预告距离。

![下落音轨中的和弦与拍点](docs/images/waterfall-dark.png)

</details>

## 跟着你的琴声翻页

1. 打开对应的谱，点选要开始的小节，把速度调到接近自己的演奏速度。按 **T** 选择麦克风或吉他声卡，开启「跟随翻页」。
2. 按自己的节奏弹。演示声会静音，谱面和指板随琴声移动，翻页默认保留上一页的最后一小节。停手时会等待，重复乐句中也可以直接点谱面校准。
3. 结束后打开「回顾」，查看在哪些小节停得较久。点「慢练本节」立即进入降速循环。停顿只用于选练习片段，不计作错音。

麦克风需手动开启。声音只在本机分析，程序不保存或上传录音。密集扫弦、完全相同的乐句、背景声和错谱都可能影响定位。

<details>
<summary>查看跟随画面、练习回顾和翻页测试</summary>

![演奏跟随时，谱面和指板定位到同一拍](docs/images/tracking.png)

| 选择输入与跟随方式 | 从停顿处开始慢练 |
| --- | --- |
| ![演奏跟随设置](docs/images/m-follow.png) | ![本次跟随回顾](docs/images/m-review.png) |

在 Windows 11 x64 客户端里分块回放 55 段手机扫弦录音，617 次预期翻页中，615 次在目标时间前后半秒内切到正确页面。参考谱来自录音标注，测试未经过现场麦克风。[测试方法、重复乐句与失败案例](docs/Following.md)

</details>

## 从录音或已有曲谱开始

三档识谱都会检查铃声、机械声和低频脉冲，减少前奏里的多余音符。遇到推弦、回落、滑音、击弦和勾弦时，可放慢播放，跟着指板上的方向和落点练习。[看懂技法标记](docs/Transcription.md#看懂推弦) · [背景声实测](docs/Verification.md#铃声机械声与低频脉冲)

**听清一把琴，也能合奏两份谱**　拖入录音，专业识谱会在本机分离吉他，再根据实际听到的声部复核拨弦、延音和推滑弦。同音连拨时，还会检查弦的振动是否中断。点「对听」可左耳听吉他录音，右耳听谱面演奏。用「拟合」听每个音的力度和泛音，换成「清音」更容易发现多拨、漏音和时值偏差。

![双吉他练习录音的主音分谱，包含试听、导出双轨和保存双谱](docs/images/guitar-parts.png)

- **跟练单人谱**　每份谱按六根弦安排指法。点「待核对」定位可能漏记的声音，保存后双击小节即可逐音试听和修改。
- **双谱合奏**　检测到持续重叠的两种声部时，选择带「独立音轨」标记的主音或节奏谱。点「保存双谱」后，另一份谱会同步伴奏。在「速度与节拍」中可关闭合奏。
- **导出双轨**　默认从两份谱分别生成 WAV，适合边练边听，或在编曲软件里单独播放一把琴。需要核对录音时，在保存对话框的文件类型里选「分离原声」。两种 ZIP 都含两份弦页谱、MusicXML、分轨与合并 MIDI 和同步信息。拖回客户端即可从谱面合奏。

**只有 22 品的琴也能练**　曲谱需要更高品位时，在练习室的「…」里选择[适配 22 品吉他](docs/Transcription.md#只有-22-品的电吉他)。程序会尝试同音换弦或预推弦，保留完整的起音、延音和音高变化。若找不到合适指法，它会定位到需要检查的小节。

「按谱生成」的 WAV 由播放器直接演奏原生谱。想判断有无漏音或多拨，请同时听「分离原声」。单人谱会省略无法同时按住的音。双谱能保留更多叠录，同音齐奏、弱音、双主音或强效果器下仍会错记。

按 **Ctrl+O** 还可选快速或标准识谱。三档都在本机运行，支持清音、过载和逐音修正。[使用方法](docs/Transcription.md) · [模型训练](tools/train-pickup/README.md) · [混音、分轨与推弦实测](docs/Verification.md#151-电吉他分谱与技法)

**试一次快速识谱**　按 **Ctrl+O** 选择「快速识谱」，打开随包的[《海岸晨光》](samples/海岸晨光.mp3)。点候选谱切换编配，点小节选择起点，用「听原音」和「试听曲谱」对照同一段。

![《海岸晨光》快速识谱，可切换候选谱并对照原声试听](docs/images/transcribed.png)

| 操作 | 支持的格式 |
| --- | --- |
| 音频转谱 | MP3、WAV、FLAC、M4A、AAC、WMA、AIFF、含可解码音轨的 MP4 |
| 打开曲谱 | Guitar Pro（GP3、GP4、GP5、GPX、GP）、MusicXML（XML、MXL、MusicXML）、MIDI、FRET、弦页双轨 ZIP |
| 导出 | 原生 `.fret`、带弦品的 MusicXML、MIDI、WAV 演示、双轨 ZIP |

单次可导入最长 20 分钟的单声道或双声道录音，部分格式依赖 Windows 媒体组件。**独奏或单独的吉他音轨效果更好**。混音中的人声、鼓和贝斯会影响识别，同一音高也可能有多种指法。短片段可能只生成一种方案。

<details>
<summary>查看曲谱编辑器、练习工具与格式限制</summary>

![按弦输入、调整时值和同音换弦](docs/images/m-edit.png)

- **编辑**　支持按弦输入、和弦、同音换弦、小节增删复制和撤销重做。练习谱采用标准六弦调弦和固定拍号，以十六分音符为一格。原生谱可保留逐小节速度以及每根弦的起音偏移、力度、跨小节延音和音高变化。多声部与复杂技巧仍可能简化，请保留原工程。
- **读谱**　可单看五线谱或六线谱，也可同时显示。支持手动和自动翻页、变调夹、左手镜像及建议指序。
- **慢练**　以 25%–200% 速度播放，音高不变。可开启节拍器、预备拍或静音练习。拖选小节做区间循环，选择每节练 2–4 遍再前进，或逐轮提速到原速。
- **听音**　调音器可播放参考音或通过麦克风测音。按 **T** 选「逐音练习」，音高稳定后再前进，遇到和弦只检查最高音。
- **复习**　按 **B** 标记难点，按 **N** 记笔记。曲谱库保留收藏和上次播放位置，练习记录显示近七天时长、循环次数和每日目标。

| 小节循环与提速 | 调音器 |
| --- | --- |
| ![每节遍数与逐轮提速](docs/images/m-loop.png) | ![六根弦的参考音和音高检测](docs/images/m-tuner.png) |

</details>

## 曲谱库与备份

在「设置 → 数据保存目录」中可把整个曲谱库复制到其他磁盘，或打开已有库。切换后原目录会保留。备份时请先关闭程序，再复制整个库。

<details>
<summary>查看默认目录、便携模式和文件说明</summary>

- 默认目录为 `%LOCALAPPDATA%\FretStudio\Library`。使用 `便携启动.cmd` 或 `--portable` 时，默认目录为程序旁的 `FretStudioData\Library`。另支持 `--minimized` 启动。
- `FretStudio.library.json` 保存曲谱索引、练习记录、偏好、收藏和书签。
- `scores/*.fret` 独立保存曲谱与笔记。演示由曲谱实时合成，无需保留原音频。
- `archive/` 保存移出的曲谱，可重新导入其中的 `.fret`。日常写入先写临时文件再替换，保留上一版的 `.bak`。

![深色练习室](docs/images/dark.png)

</details>

## 开发与验证

[上手与快捷键](docs/QuickStart.md) · [设计与项目参考](docs/Design.md) · [识谱和平台测试](docs/Verification.md) · [演奏跟随实测](docs/Following.md)

<details>
<summary>从源码构建、测试与打包</summary>

使用 .NET SDK 10.0.405 或同一功能带的较新补丁。模型、采样和字体已在仓库中。最后一条命令需要 Windows 桌面环境。

```powershell
dotnet restore FretStudio.slnx --locked-mode
dotnet build FretStudio.slnx -c Release --no-restore
dotnet run --project tests/FretStudio.Tests -c Release --no-build
dotnet run --project src/FretStudio -c Release --no-build
```

用 Python 3.10 以上版本执行 `python tools/release.py`，在 `dist/` 生成两个架构的 EXE、ZIP、源码包和 SHA-256 清单。脚本使用 Python 标准库，在 Windows 上会额外检查桌面界面和当前架构 EXE 的启动。跨平台编译后仍需在 Windows 上验收。

[Windows Release 工作流](.github/workflows/release.yml)可手动构建，勾选 `draft` 会创建发布草稿。推送正式版本标签时，工作流会在 Linux 上交叉编译并运行核心测试。发布前需在 `docs/releases/` 准备与标签同名的更新说明和经 Windows 验收的[两份 EXE 校验值](docs/releases/v1.5.1.txt)。版本号须与 `Directory.Build.props` 一致。

</details>

## 许可证

弦页的原创代码与文档采用 [MIT 许可证](LICENSE)。

[HTDemucs](https://github.com/facebookresearch/demucs) 与 [Basic Pitch](https://github.com/spotify/basic-pitch) 的模型参数、ONNX Runtime、DirectML、[alphaTab](https://github.com/CoderLine/alphaTab)、[NAudio](https://github.com/naudio/NAudio)、字体、图标和音色采样等第三方组件与素材各自保留原有许可。详见[来源与修改说明](third-party/Attribution.txt)和[第三方许可文件](third-party/)。
