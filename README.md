# 弦页 · Fret Studio

Windows 11 离线吉他练习客户端。导入音乐生成曲谱，或直接打开已有谱。播放时在同一块指板上看指位和节拍，自己弹时让麦克风听奏翻页。五线谱、六线谱和指板共用同一条时间线。

![浅色练习室，双谱和吉他指板](docs/images/practice.png)

## [下载 Windows 11 版](https://github.com/Syoong-s/guitar/releases/latest)

| 电脑 | 单文件程序 | 含示例的完整包 |
| --- | --- | --- |
| Windows 11，Intel 或 AMD 64 位 | [FretStudio-1.3.0-win-x64.exe](https://github.com/Syoong-s/guitar/releases/download/v1.3.0/FretStudio-1.3.0-win-x64.exe) | [FretStudio-1.3.0-win-x64.zip](https://github.com/Syoong-s/guitar/releases/download/v1.3.0/FretStudio-1.3.0-win-x64.zip) |
| Windows 11，ARM64 | [FretStudio-1.3.0-win-arm64.exe](https://github.com/Syoong-s/guitar/releases/download/v1.3.0/FretStudio-1.3.0-win-arm64.exe) | [FretStudio-1.3.0-win-arm64.zip](https://github.com/Syoong-s/guitar/releases/download/v1.3.0/FretStudio-1.3.0-win-arm64.zip) |

[查看更新说明](docs/releases/v1.3.0.md) · [核对 SHA-256](https://github.com/Syoong-s/guitar/releases/download/v1.3.0/SHA256SUMS.txt)

下载后双击对应的 EXE 即可，第一次会解压运行组件到本机缓存。ZIP 需要先解压，另含便携启动入口、四种格式的《海岸晨光》、带逐节提示的《微光练习曲》和说明。程序内置 .NET 运行时、识谱模型、吉他采样、制谱字体和图标，运行时无需账户或联网。当前版本未签名，Windows 可能提示未知发布者。

**第一次使用**　按空格听《海岸晨光》，按 **D** 放大演奏区，按 **R** 切换指板视图，按 **T** 打开演奏跟随。按 **L** 循环一小节，按 **Ctrl+O** 导入自己的音乐。也可直接把文件拖到主窗口。在「设置 → 数据保存目录」中选择其他磁盘或文件夹。

[完整上手指南](docs/QuickStart.md) · [测试方法和识谱表现](docs/Verification.md) · [设计与项目参考](docs/Design.md) · [听示例](samples/海岸晨光.mp3)

## 1.3 一体指板

![放大演奏区，双谱下方是带节奏预告的一体指板](docs/images/stage.png)

- **在哪弹**　按弦位置直接标在六根弦上。实心是当前音，空心圈是下一音，更小的点提示后面的动作。左侧列出弦号和音名，底部标出品位。点预告可以定位，点空白弦位可以试听。
- **何时弹**　默认「流光」让两束光沿同一根弦靠拢，圆环合拢时拨弦。同一弦位要再拨时，实心圆外会多出一圈。换和弦时留意新出现的空心圈。
- **调到顺眼**　点节奏指板右上角的滑杆，在「一体指板动效」旁点播放键，无声预览「渐显」「流光」「透视」。可切到「品位」对照六线谱，也可切到「左手指序」。**D** 放大或还原，**R** 依次切换一体、下落、指板、双栏。旧版的左右布局保留在「双栏」。
- **练习建议**　打开内置《橘色列车》，降到 65%，按 **L** 循环第一小节。先看外圈练习原位再拨，再把前两节连起来练 G 到 D 的换把。

**第一次拿起吉他**　从 ZIP 的「示例」目录拖进[《微光练习曲》](samples/微光练习曲.fret)，点「保存到曲谱库」。全曲 40 秒，从拨空弦到换和弦，再到一拍扫两次。按 **N** 查看当前小节的练习提示。

| 原位再拨与换和弦 | 透视效果与品位数字 |
| --- | --- |
| ![相同弦位保留实心与外圈，变化的弦位预先点亮](docs/images/strum-change.png) | ![深色界面下的透视指板](docs/images/perspective.png) |

## 演奏跟随

- **密集扫弦**　同时看起音、和弦变化和节拍间距，减少把一次扫过多根弦识别成连续几拍的情况。
- **反复练习**　停下再弹时，比较原处续弹与回到前段的可能性。遇到完全相同的片段，等到和弦或节奏出现区别再跨段。需要立即定位时，直接点击谱面。
- **实际测试**　在 Windows 11 x64 客户端中分块回放 55 段保留的手机扫弦录音，617 次预期翻页里，前后半秒内切到目标页的次数由 490 次增至 615 次。参考谱来自录音标注，测试未使用现场麦克风。查看[演奏跟随实测、局限和复测方法](docs/Following.md)。

![演奏跟随进行中，谱面与一体指板同步](docs/images/tracking.png)

## 节奏指板与听奏练习

- **独立下落**　六条轨道默认从低音 6 弦排到高音 1 弦。数字为品位，0 为空弦。落到白线时拨弦，拖尾提示时值。可单独放大下落画面，查看拍点、当前和弦和下一小节。支持镜像与三档预览距离。
- **跟随翻页**　先打开对应的谱，再按 T 选择麦克风或吉他声卡。慢练时，开启跟随前把播放速度调到接近自己的速度。明确开启后，乐谱和指板随演奏移动。翻页默认保留一小节，停弹时等待。点谱面可以校正位置。此模式会静音演示，输入只在本机处理。
- **跟随回顾**　结束跟随后可查看覆盖的小节和额外停顿。点击「慢练本节」设置慢速循环。不会把停顿当作错音，也不保存录音或逐音记录。
- **使用边界**　重复乐句、密集扫弦、强背景声、改编版本和错谱都可能影响定位。第一次试用建议在安静环境里，从谱面指定的起点开始弹。详见[练习方法](docs/QuickStart.md)。

![只看弦轨时的和弦与拍点提示](docs/images/waterfall-dark.png)

## 练习室

- **读谱**　双谱、仅五线谱、仅六线谱可切换。点击音符试听，支持缩放、手动翻页、自动翻页和专注模式。
- **慢练**　以 25%–200% 速度演示，音高保持不变。可启用预备拍、节拍器和静音练习。拖选小节建立 A–B 循环，可以整段连播，也能把每小节练 2–4 遍再自动前进。可设置每轮提速，练到原速为止。
- **指板**　标准六弦调弦，支持变调夹、左手镜像、建议指序和下一音预告。点击没有预告的弦位可听单音。
- **听音练习**　调音器可播标准参考音，或通过麦克风测音。「演奏跟随 → 逐音练习」等待音高稳定后再前进。该练习遇到和弦时只检查最高音。麦克风需要手动开启，应用不保存录音。
- **复习**　收藏曲目、标记难点、保存小节笔记和上次播放位置，查看七天练习时长、循环次数及每日目标。

| 小节循环 | 调音器 |
| --- | --- |
| ![区间和提速](docs/images/m-loop.png) | ![调音器](docs/images/m-tuner.png) |

## 导入和纠错

音频支持 MP3、WAV、FLAC、M4A、AAC、WMA、AIFF 和带可解码音轨的 MP4。单次最长 20 分钟，支持单声道及双声道。部分容器依赖本机 Windows 媒体组件。自动估算速度和拍号，整理出均衡指弹、主旋律、较完整的和声或不同把位的候选谱。默认选中最高匹配分的方案。重复版本会合并，极短或单音片段有时只有一种可演奏的谱。

![识谱候选方案和原音对照](docs/images/transcribed.png)

**适用范围**　独奏、单独的吉他音轨最适合。复杂混音中的人声、贝斯或鼓可能影响检测。左右声道差分只会抑制两边相同的声音。同音往往对应多个弦品，程序无法仅凭音高知道原演奏者的手位。识谱结果需要试听校对。可调 BPM 和拍号后重新排谱，也可直接更正音符并换弦。

- 读入 `.gp3`、`.gp4`、`.gp5`、`.gpx`、`.gp`、`.musicxml`、`.mxl`、`.xml`、`.mid`、`.midi` 和本程序的 `.fret`。
- 编辑器支持按弦输入、和弦、时值、小节增删复制、同音换弦与撤销重做。可导出原生曲谱、带弦品的 MusicXML、MIDI 或 WAV 演示。
- 练习谱采用一条时间线，每格为十六分音符，同一起音可以有多弦和音。多声部、复杂技巧、跨小节延音和自由速度会简化。中途换拍的曲目建议分段。请保留原工程。

![编辑器](docs/images/m-edit.png)

## 数据保存在本机

普通模式的默认目录是 `%LOCALAPPDATA%\FretStudio\Library`。用 `--portable` 启动时，默认目录为程序旁的 `FretStudioData\Library`。命令行还支持 `--minimized`。更改数据目录时可完整复制到新目录，或打开一个现有曲谱库。切换不会删除原目录。

- `FretStudio.library.json` 保存曲谱索引、练习记录、偏好、收藏和书签。
- `scores/*.fret` 独立保存曲谱和笔记。演示由曲谱现场合成，无需保留原音频。
- `archive/` 保存已移出的曲谱。导入其中的 `.fret` 可以取回曲目。
- 日常写入先落临时文件再替换，保留前一个版本的 `.bak`。换盘前建议关闭程序后备份整个库。

![深色练习室](docs/images/dark.png)

## 从源码构建

需要 .NET SDK 10.0.405 或同一功能带的较新补丁。打包脚本使用 Python 3.10 以上版本和标准库。资源已在源码内，普通构建无需重新下载模型、素材或安装 Python 科学计算包。

```powershell
dotnet restore FretStudio.slnx --locked-mode
dotnet build FretStudio.slnx -c Release --no-restore
dotnet run --project tests/FretStudio.Tests -c Release --no-build
dotnet run --project src/FretStudio -c Release --no-build
```

最后一行需要 Windows 桌面环境。执行 `python tools/release.py` 可在本机生成两种架构的独立 EXE、ZIP、源码包和 SHA-256 清单。脚本在 Windows 上会额外执行界面和当前架构 EXE 的启动检查。跨平台编译仍需在 Windows 上验收。

本地构建结果位于 `dist/`，脚本不会向远程推送代码。[Windows Release 工作流](.github/workflows/release.yml) 支持两种方式。

- 在 Actions 手动运行时，Windows 运行器完成构建与桌面检查。默认只输出构建产物，勾选 `draft` 会创建发布草稿。
- 推送形如 `v1.3.0` 的正式版本标签时，工作流在 Linux 上交叉编译并运行核心测试。发布前须在 `docs/releases/` 准备同名的更新说明和经 Windows 验收的两份 EXE 校验值，格式见 [v1.3.0.txt](docs/releases/v1.3.0.txt)。标签版本与 `Directory.Build.props` 一致、校验通过后才会发布。

## 组件与素材

应用界面、曲谱结构、排版、配指、编辑器、练习播放器及教学逻辑在此项目中实现。识谱使用重新打包的 [Spotify Basic Pitch 模型参数](https://github.com/spotify/basic-pitch)，已有曲谱读取使用 [alphaTab](https://github.com/CoderLine/alphaTab)，音频设备接入使用 [NAudio](https://github.com/naudio/NAudio)。各组件和素材的来源、修改说明与许可证在 [third-party](third-party/Attribution.txt) 及应用「设置 → 关于弦页」中。
