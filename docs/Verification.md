# 本地验证记录

本页先列出弦页 1.4.0 的测试结果，再保留旧版数据供对照。复测时请保留原始文件，使用本地测试库。所有测试数据均在本地处理。

## 1.4.0 智能跟随指板

- 常规 x64、关闭 AVX 的 x64 和 QEMU 模拟的 Linux ARM64 各通过 1,630 项核心检查。Windows 桌面场景在 x64 上执行，包含标准与小窗口、明暗主题、设置预览和真实 WPF 渲染时钟。
- 核心测试对 61,752 个位置检查品位覆盖、变调夹上限和循环接缝，速度从 25% 到 200%，包括 1/8、6/8、4/4、8/4 拍。用播放器按每次 735 个采样推进，在 60、80、90、96、120、160、240 BPM 下逐小节重复，检查音频缓冲块结束时的遍数和品位。预热后连续取样 16,384 次，轨迹函数在当前线程没有新增托管分配。
- 在 Windows x64 导入《越岭练习曲》，按 60 帧/秒推进整首练习曲，检查了 1,800 帧、89 次起音。对照播放器、当前谱页、当前指位、未来一拍内的音及其点击结果。0 品列保持不动。17 秒时显示 12–19 品，20 秒时显示 1–21 品。第 11 小节暂时回到高把位，保留宽视野。指板边缘每帧最大变化为 0.349 品，变化超过 0.0001 品的有 484 帧。
- 另测三种效果、左右手、大小窗口、暂停、点击预告、调速、保存与取消偏好和切换循环段。把同曲合成音频按平均 30 毫秒一包送入跟随器，命中 89 次起音。与直接按估计位置取样相比，输入平滑把单次刷新时指板边缘最大位移从 2.01 品降至 0.68 品，确认位置仍即时更新。该场景未使用物理麦克风。

在同一台 Windows x64 电脑上，使用 1440 × 900 的隐藏 WPF 窗口交替测试固定和智能指板。每种模式单独启动五次，均播放《越岭练习曲》，预热 180 帧后，每次测量 1,200 帧。表中为五次测量的中位数。计时覆盖音频推进、谱面更新、布局和绘制准备，不含显示器呈现。工作集包括测试程序和 WPF 运行库，单次测量受系统负载影响。

| 指板 | 平均每帧 | 第 95 百分位 | UI 线程分配量 | 结束时托管存活内存 | 进程工作集 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 固定 | 1.85 ms | 4.29 ms | 37.48 KiB/帧 | 6.98 MiB | 184.7 MiB |
| 智能 | 1.39 ms | 4.12 ms | 37.71 KiB/帧 | 6.98 MiB | 183.8 MiB |

### 1.4.0 发行文件

- 在 Windows 11 x64 上验证独立 EXE 的首次启动、再次启动和正常退出。分别从 1.0.0、1.1.0、1.2.0、1.3.0 临时便携库升级到 1.4.0。每次升级后五份曲谱的 SHA-256 均保持不变，收藏、书签、续练位置、速度、主题、左右手和音量得以保留，智能跟随指板默认开启。
- 在 Windows 上分别解压 x64 和 ARM64 完整包。核对两个 EXE 的产品版本和[校验值](releases/v1.4.0.txt)，逐字节核对六个示例文件，并检查中文指南、MIT 许可证和便携入口。两种架构的包中都有 12 小节的[《越岭练习曲》](../samples/越岭练习曲.fret)。
- 用独立目录重建正式版。推送标签后，[Windows Release 工作流](../.github/workflows/release.yml)会从标签重新构建，核对两个 EXE 的 SHA-256，再上传正式版文件。

## 平台覆盖

| 项目 | 验证范围 |
| --- | --- |
| Windows 11 x64 | 使用 x64 Windows 桌面、原生 WPF、真实文件系统及媒体解码器。独立 EXE 在带有中文和空格的临时目录中执行便携模式启动、二次打开和正常退出。 |
| Windows 11 ARM64 | 交叉编译，检查单文件 EXE 的 PE 机器类型。另用 QEMU 的 Linux ARM64 .NET 运行跨平台核心套件。未在 Windows ARM64 真机上验证 WPF 窗口、解码器或驱动。 |
| 较老的处理器 | 在 x64 上禁用 AVX 后运行核心套件，验证向量计算可用的其他路径。 |
| 声音与隐私 | 对合成音高、调音器参考音、录音转谱和导出 PCM 做数值断言。在实际 Windows 默认输出上用应用内音量 0 验证播放驱动、暂停和 MP3 定点试听，没有修改设备音量。没有访问真实麦克风，也没有对外放听感作主观验收。 |

## 识谱评估

1.4.0 保留了从音频生成候选谱的流程。以下保留已有离线识谱测量。五首练习曲的识谱往返和 Windows 解码、保存、重开演示在本版重新测试。

使用 [GuitarSet v1.1.0](https://doi.org/10.5281/zenodo.3371780) 的单声道麦克风录音和逐弦 JAMS 标注。数据作者为 Qingyang Xi、Rachel M. Bittner、Johan Pauwels、Xuzhou Ye 和 Juan P. Bello，数据采用 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)。源码内包含本次测试的文件名与统计结果，未捆绑该数据集音频。

先用 8 段和另 24 段检查配指与节拍，再选 **30 段未参与本项目调参的录音** 进行一次独立检查。只取自动排第一的候选，无人工选择。此处的独立性指弦页的参数调整过程，未推断这些录音是否进入上游模型训练。结果见 [30 段逐曲记录](GuitarSet-30.txt)。

| 录音 | 标注音数 | 生成音数 | 匹配音数 | 精确率 | 召回率 | F1 | 匹配音中弦号相同 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 16 段主奏 | 1,355 | 1,532 | 1,240 | 80.9% | 91.5% | 85.9% | 46.0% |
| 14 段伴奏 | 3,523 | 2,550 | 2,258 | 88.5% | 64.1% | 74.4% | 71.2% |
| 合并 | 4,878 | 4,082 | 3,498 | 85.7% | 71.7% | 78.1% | 62.3% |

- 一个匹配要求 MIDI 音高相同且量化后起音与标注相距不超过 80 毫秒。由首次有效检测时间加上谱面时间恢复到录音时间。每个标注至多使用一次，按全体音符合并计数。时值、技法、和弦名称不计入。原始未量化检测的 50 毫秒口径另列在逐曲记录末尾。
- 23 段的每分钟四分音符数与标注相同，按 6/8 的附点四分音符脉冲换算后有 25 段节拍器频率相同。相同的节拍频率不能证明拍号、强弱位置或每条小节线均正确。
- 3,498 个匹配音中有 2,178 个弦号也匹配。吉他同音可以有多种弦位。逐曲记录中的 best 仅表示若预先知道标注，挑选弦号命中数最多的候选时的对照值，用户界面不使用这些标注。
- 结果只适用于这些吉他录音，不能外推到流行歌曲混音。主奏常出现同音换弦，扫弦伴奏常漏掉较轻的音。建议用声道选择、原音对照和编辑器检查。
- 另外对五首自带练习曲做合成音频回读测试。五首的速度和拍号均识别正确。按十六分网格位置和音高完全一致计算，F1 在 91.0%–99.1% 之间。此测试用于检查程序内部一致性，与真人录音测试分开。

## 1.3.0 一体指板与翻页

- 用《海岸晨光》把每一次预告与音频合成器的实际到达顺序对照，涵盖预备拍、从延音中间开始、每节多遍、A–B 循环和提速。用 12/8 拍的 24 组同形六弦扫弦检查重复提示，另查长休止、曲末和空小节。预热后连续计算 4,096 次指位预告，当前线程新增托管分配为 0 字节。这一项不含 WPF 绘制。
- 用三种动效、左右手、变调夹、小窗口和第 24 品检查了 2,388 个弦品中心点的坐标与点击结果。逐项测试点预告定位、点其他位置试听、高把位试听中改变窗口宽度、跨视图保留试听、取消试听后恢复、关闭预告、切换高把位循环、换小节保持位置和设置预览在关闭后停止。对每种效果比较同一和弦在一个拨弦间隔内两帧的局部像素，确认原位再拨时仍有可见的节奏变化。
- 保留 1.2 的跟随算法，重新跑 Windows x64 的录音输入链路。用参考谱打开一体指板，每 20 毫秒送入一次来自文件的录音，核对已确认的谱面位置、拍内进度和指板提示。55 段手机扫弦、相同录音的右声道版本、同一名初学者第一年的 10 段练习分别核对 163,095、162,798、14,371 次。三组首次翻页时间差与 1.2 的逐曲记录一致，按时次数分别是 615/617、615/617 和 42/42。提前或迟到超过 500 毫秒计为偏差。
- 按录音原速另跑 22 段，用独立线程模拟设备送入音频，由窗口自己的 30 毫秒计时器刷新，记录实际换页事件。10 段初学者录音按时 42/42，10 段密集扫弦为 194/194。加上预先知道有偏差的 2006、4008 两段，扫弦部分合计 212/214。修复试听时缩小窗口的越界问题后，从头复跑 22 段。2006 首次翻页早了 1,377 毫秒，4008 最后一次换页晚了 650 毫秒，没有漏页。10 段初学者与 12 段扫弦各自的翻页绝对误差中位数为 110 和 114 毫秒。
- 数据来源、录音条件、人工标记方法和两个偏差案例见[跟随实测](Following.md)。[逐曲记录](benchmarks/windows.csv)包括两种输入速度和复用的曲目，不能相加当作独立样本。没有接入用户的麦克风，未覆盖实际采集、声卡驱动和屏幕显示的延迟。

### 慢练与换和弦

用随包《微光练习曲》检查第 6 小节连续扫弦后，进入第 7 小节 Cmaj7 时的定位。参考谱来自练习谱的音高和格号。第一种音源用程序的播放器直接合成四种速度。第二种从 40 秒演示视频解码 AAC，在原速以外用 FFmpeg 的 `atempo` 保持音高变速。视频通过 Windows 解码器直接识谱时得到 72 BPM 和 5 个候选，第一份有 142 个音符。数量一致不能证明弦品正确。

每种音源分别以 60%、75%、100%、125% 的速度模拟演奏。每档加入 8 组不同的短混响与 24 dB 信噪比的白噪声。每组再做一个第 7 小节前停两秒的版本。共 128 段变体。按每页三节、保留一节，在 Windows 客户端中送入 20 毫秒的数据块，每段 5 次翻页。允许时间误差为前后 500 毫秒。

| 音源 | 跟随初始速度设为 100% | 先把速度设为演奏速度 |
| --- | ---: | ---: |
| 播放器分别合成 | 320/320 | 320/320 |
| 视频解码与变速 | 310/320 | 320/320 |

视频组的 10 次偏差全是提前，集中在 60% 的 4 个变体，其中 3 个带停顿。只看这一档，从 70/80 变为 80/80。测试使用同一首合成曲，不能推算现场命中率。视频变速对起音时刻有少量影响，期望时间按理想倍率换算。初始速度相同的 100% 档在两列中共用。所有对照只修改跟随的起始速度，未调整识别算法。[逐次结果](benchmarks/primer.csv)

## 1.2.0 跟随翻页

[完整报告](Following.md)包括 Windows 光标和换页测试、练琴录音、手机与拾音器扫弦、暂停和变速、重复乐句、换人重弹与性能测量。使用 55 段保留的手机扫弦录音，按 20 毫秒分块送进 Windows 客户端，在实际排版下按时换页由 490/617 提至 615/617。198 段重排为反复乐句的吉他录音在固定版面下由 732/792 提至 782/792。两者的容许误差均为前后 500 毫秒。

## 1.1.0 历史跟随测试

以下 60 段记录保留作历史参考，使用 1.1.0 的跟随器。这 60 段已纳入 1.2.0 的开发集。

使用 [GuitarSet 的麦克风录音和标注](https://zenodo.org/records/3371780)。调试阶段依次用了 18、24、60 段。算法确定后另取 **60 段未参与跟随调试的录音**，每位乐手 10 段，共 30 段主奏和 30 段伴奏，合计约 33 分钟。同一批录音各跑两次，默认灵敏度并允许跨段定位。

- **按标注生成的参考谱**　根据 JAMS 里的逐弦音高、起音和标记速度构造 4/4 练习谱。相近起音先合并，再按十六分音符量化。这份谱来自同一场演奏的标注，跟随器只能看见量化后的曲谱和截至当前收到的音频。[查看逐曲结果](GuitarSet-Following-60.txt)
- **自动识谱后的回放**　先从录音自动估速、选拍号、识谱并排出候选，再按第一版谱重新跟随同一录音。只用自动谱的时间网格和起点判定位置。此项衡量从导入到跟随的时序一致性，无法说明生成的弦品是否正确。[查看逐曲结果](GuitarSet-Generated-60.txt)

| 参考 | 位置相差不超过四分音符 | 小节相同 | 每页 4 小节，保留 1 小节 | 每页 4 小节，整页翻 |
| --- | ---: | ---: | ---: | ---: |
| 标注量化谱 | 92.17% | 91.31% | 205 / 226（90.7%） | 146 / 166（88.0%） |
| 第一版自动谱 | 88.48% | 88.86% | 246 / 276（89.1%） | 181 / 205（88.3%） |

按 20 毫秒输入 PCM，每 100 毫秒将最新确认的起音与参考时间轴上 100 毫秒之前的最近起音比较。从第一个参考起音开始分别有 19,628 和 19,636 个检查点。翻页统计只看每次首次进入对应页的时间，与该页第一个起音相差不超过 500 毫秒算命中。两种谱的拍号、速度和小节数可能不同。保留一小节时，参考谱没有漏页，自动谱漏掉 1 页。已进入页面的绝对时间误差中位数分别为 72 和 67 毫秒。

**主奏与伴奏的差异**　默认保留一小节时，主奏分别有 109 / 112 和 134 / 137 次翻页命中，伴奏分别是 96 / 114 和 112 / 139。标注谱有 3 段伴奏的位置命中率低于 50%，自动谱有 4 段。相似的和弦走向、同音反复、密集扫弦、录音混响或漏听都会影响表现。练习重复段落时，优先选中范围并从明确的起点开始，必要时点谱面校准。

**测量范围**　这是按块回放录音的跟随核心测试，未使用用户麦克风。它没有覆盖现场房间噪声、另一位演奏者和不同编曲、麦克风驱动或桌面显示延迟。仅累计向跟随器传递音频和读取结果的墙钟时间，两次分别约 5.6 秒和 5.3 秒。该数值不含文件读取或生成参考谱的时间，不能当作收音延迟。原始录音只用于本地测量，发行包中没有数据集音频。

## 界面与交互

Windows 桌面测试只渲染测试进程自己的 WPF 窗口，不读取桌面其他内容。共生成 **134 张截图**，其中 49 种弹窗、许可页或文本菜单状态各有浅色和深色版本，另有 36 张练习、动效对照、窗口尺寸、曲谱库、练习记录及识谱流程画面。三种动效的对照图由测试程序将客户端绘制控件并列排版生成。实际练习界面只显示选中的一种。离线检查页内嵌的图片均与源截图逐字节一致。在独立浏览器测试副本中预先载入 134 张图片，逐一检查放大和关闭。

- 弹窗对照尺寸为 1320×900 浅色、820×570 深色。自动检查弹窗是否超出窗口、标题和页脚是否与正文重叠、操作按钮是否超出容器。另检查主题色、边框、圆角、阴影和无障碍标题。紧凑窗口中有 4 个弹窗外层正文需要滚动，逐一滚至末尾，确认标题和页脚的坐标保持不变。额外检查 640×430 最小窗口及 150% 和 200% 渲染。后两项采用 WPF 渲染目标缩放，未覆盖所有物理显示器组合。
- 单独开启临时测试桌面，逐一打开并取消 Windows 原生的音乐选择、曲谱选择、文件导出、保存目录和恢复目录选择器。检查尺寸与返回界面，避免截取系统文件列表。
- 交互覆盖新建、同音换弦、增删小节、撤销重做、返回草稿、收藏、搜索、笔记、标记、移出归档、切换曲谱库、原目录保留、重新读谱、单节与区间循环、每节多遍自动前进、预备拍、整段提速、自动和手动翻页、播放快捷键与专注模式。
- 下落视图检查同弦连续十六分音符、落线位置、预读距离、和弦变化、循环与每节多遍、双栏放大和镜像。用真实 Windows 输出驱动，应用内音量设为 0，验证 WPF 逐帧回调在切到静态指板、最小化和暂停时被移除，并在恢复后继续工作。另用缓冲区内插检查屏幕对应的播放位置。
- 跟随测试把合成吉他声按 20 毫秒分块送入桌面会话，不开启硬件麦克风。覆盖主动开始、设备选择、跟随翻页、重叠页、停弹、恢复、手动重定位、回顾慢练、最小化和停止后迟到的音频回调。设备名称、权限错误和空设备列表用测试输入模拟。输入转换使用 22.05、44.1、48 kHz 的单声道和立体声 PCM 做六组测音断言，包括只有右声道有信号的情况。
- Windows 解码测试使用同一段音乐的 MP3、WAV、FLAC、M4A、AAC、WMA、AIFF 和 MP4 文件，均读出了 88 BPM。另验证识谱取消、声道重选、原音对照、更改拍号、保存候选、重开后演示。文件扩展名相同但编码不同，仍可能受本机解码器限制。
- 文件测试覆盖自建 GP7、标准 MIDI 0/1、带弦品、变调夹、小节内延音与和弦的 MusicXML、MXL 以及自有格式。其他 Guitar Pro 版本由 alphaTab 读取，未收集每个版本及其所有特殊技法的原工程测试。
- 备份测试覆盖写入中断、索引损坏、谱文件损坏、目录离线、同时写入拦截、高版本拒绝覆盖和中途迁移失败回退。

## 性能样本

这些是单台设备的观测值，会随处理器、磁盘、系统缓存、显示缩放和解码器变化。私有内存与工作集不同。

- **独立运行**　在 Windows x64 上用空解压缓存、便携模式和最小化参数验证单文件 EXE。交付版一轮测试的首次就绪约 2.86 秒，再次启动约 1.27 秒。就绪后 0.7–1.7 秒及 4–9 秒，进程 CPU 增量均低于计时分辨率。后一个时段结束时，工作集分别为 128.6 / 128.0 MiB，私有内存为 83.6 / 83.5 MiB。首次启动还会在本机解压 .NET 运行组件。不同轮次的启动开销有波动，开发版曾测得就绪后第一秒 CPU 增量 828 / 969 毫秒，另一次 4–9 秒后私有内存约 96 MiB。复跑 1.2.0 也观察到短时峰值。最小化数据不代表活动窗口。
- **播放界面**　在 Windows x64 的 WPF 测试宿主中，用同一首练习曲、1280×810 窗口和放大演奏区，对照一体与双栏。两种视图各测五轮，交替安排先后次序。每轮新进程预热 180 帧，再测 1,200 帧。每帧包括 735 个合成采样、状态更新、布局和提交绘制指令。下表按列取五轮中位数。[逐轮数据](benchmarks/board.csv)

| 视图 | 每帧平均耗时 | 帧耗时第 95 百分位 | UI 线程分配量 / 帧 | 工作集 | 回收后托管内存，前 → 后 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 一体 · 流光 | 1.59 ms | 4.91 ms | 31.09 KiB | 165.9 MiB | 4.24 → 4.28 MiB |
| 双栏 | 1.49 ms | 4.77 ms | 39.74 KiB | 172.6 MiB | 4.32 → 4.30 MiB |

一体视图少分配约 22%，平均准备时间多 0.10 毫秒。前者反映托管内存的分配速率。两种布局能显示的小节数不同。该离屏测试未测显卡最终合成、显示器实际帧率和输入设备延迟。

- **跟随分析**　每轮预热后连续输入 10,208 个 20 毫秒的测试块并读取位置，9 轮测得核心循环当前线程新增托管分配均为 0 字节。每轮平均耗时的中位数为 52.47 微秒。详见[跟随性能和边界](Following.md#性能和边界)。
- **长录音**　把《海岸晨光》循环拼接成 19 分 58 秒的 160 kbps 双声道 MP3。在独立 Windows 测试宿主中，识谱到显示候选用时 25.2 秒。工作集由 149.4 MiB 增至 203.1 MiB，最长界面事件循环间隔 169 毫秒。保存后重新读取 439 小节、4,089 个音符，原生谱 260,934 字节。跳到最后一节并演示至曲末成功，此时进程峰值工作集 205.4 MiB。

## 1.3.0 发行文件

1.3.0 在 x64 常规模式、禁用 AVX 的 x64 和模拟 ARM64 上各通过 1,555 项核心检查。

- 用 1.0.0、1.1.0 和 1.2.0 分别创建临时便携曲谱库，升级到 1.3.0。三次均核对五份原生曲谱的 SHA-256 不变，保留收藏、书签、续练位置、速度、深色、左手模式和音量，跟随偏好和一体指板的默认值正确。
- Windows 下校验 5 个文件的 SHA-256，分别用 PowerShell 解压两种架构的 ZIP。核对包内 EXE 与独立 EXE、5 个示例文件、中文说明和便携入口。Windows x64 上将完整包内的 43 秒 MP3 导入测试库，得到 88 BPM 和 5 个可选版本，另选主旋律、改变拍号并保存，重开后验证有声演示数据。
- 通过导入窗口保存 ZIP 内的《微光练习曲》，重开后读取 12 个小节的提示。按 30 帧/秒推进 40 秒，逐帧核对当前音、弦品和所在页面。50 次起音全部出现，第 4 小节休止一拍期间共 25 帧没有实心标记。
- 在空目录解压源码包并用锁定的 NuGet 依赖重新编译，构建为零警告、零错误。x64 与 ARM64 的 EXE 分别和交付版逐字节相同。[发布工作流](../.github/workflows/release.yml)另行从版本标签重建，并在发布前对照[本地验收的 EXE 校验值](releases/v1.3.0.txt)。

## 本地复测

在项目根目录、Windows PowerShell 7 和 .NET 10 SDK 环境运行。核心测试可在其他支持 .NET 的系统执行。

```powershell
dotnet restore FretStudio.slnx --locked-mode
dotnet build FretStudio.slnx -c Release --no-restore
dotnet run -c Release --project tests/FretStudio.Tests --no-build
New-Item -ItemType Directory -Force artifacts/samples | Out-Null
Copy-Item -LiteralPath samples/海岸晨光.mp3,samples/微光练习曲.fret,samples/越岭练习曲.fret -Destination artifacts/samples/
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens primer
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens shifts
python tools/gallery.py
python tools/release.py
```

可选测试会使用 Windows 系统选择框或无声音频输出。音频测试从 `artifacts/samples` 读入附加示例，长音频测试使用 `artifacts/load.mp3`，内容要求与上面的长录音样本相同。

```powershell
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens native
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens sink
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens profile
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens present
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens motion
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens split-motion
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens fixed-profile
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens shift-profile
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens integrated stage listen
pwsh -File tests/Smoke.ps1 -Executable dist/FretStudio-1.4.0-win-x64.exe
```

跨架构模拟环境下可以给核心测试加 `--partition 0` 单独运行主套件，然后对 1 至 5 依次执行 `--partition n`，各跑一首自带练习曲的识谱往返测试。合起来与默认检查相同。

在保留此前发行版的 Windows x64 电脑上，可选择对应的命令测试便携库升级。

```powershell
pwsh -File tests/Upgrade.ps1 -PreviousExecutable dist/FretStudio-1.0.0-win-x64.exe -Executable dist/FretStudio-1.4.0-win-x64.exe
pwsh -File tests/Upgrade.ps1 -PreviousExecutable dist/FretStudio-1.1.0-win-x64.exe -Executable dist/FretStudio-1.4.0-win-x64.exe
pwsh -File tests/Upgrade.ps1 -PreviousExecutable dist/FretStudio-1.2.0-win-x64.exe -Executable dist/FretStudio-1.4.0-win-x64.exe
pwsh -File tests/Upgrade.ps1 -PreviousExecutable dist/FretStudio-1.3.0-win-x64.exe -Executable dist/FretStudio-1.4.0-win-x64.exe
```

### 复现演示视频

在 Windows 上运行以下选项，在测试目录旁生成客户端画面和 44.1 kHz 单声道音轨。四段依次是《橘色列车》前四节的动效对照、《海岸晨光》的播放与跟随演示、《微光练习曲》全曲示范和《越岭练习曲》的高把位演示。后两段需要先按上文复制随包练习曲。以下编码命令使用 FFmpeg 合成音画，应用本身不依赖它。

```powershell
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens board-movie
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens movie
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens primer-movie
dotnet run -c Release --project tests/FretStudio.DesktopTests --no-build -- artifacts/screens shift-movie
ffmpeg -framerate 60 -i artifacts/board-movie/frame%04d.png -f f32le -ar 44100 -ac 1 -i artifacts/board-movie/exercise.f32 -c:v libx264 -crf 14 -pix_fmt yuv420p -c:a aac -b:a 160k -movflags +faststart artifacts/对照.mp4
ffmpeg -framerate 30 -i artifacts/movie/frame%04d.png -f f32le -ar 44100 -ac 1 -i artifacts/movie/exercise.f32 -c:v libx264 -crf 14 -pix_fmt yuv420p -c:a aac -b:a 160k -movflags +faststart artifacts/演示.mp4
ffmpeg -framerate 30 -i artifacts/primer-movie/frame%04d.png -f f32le -ar 44100 -ac 1 -i artifacts/primer-movie/exercise.f32 -c:v libx264 -crf 14 -pix_fmt yuv420p -c:a aac -b:a 160k -movflags +faststart artifacts/微光练习曲.mp4
ffmpeg -framerate 60 -i artifacts/shift-movie/frame%04d.png -f f32le -ar 44100 -ac 1 -i artifacts/shift-movie/exercise.f32 -vf "scale=in_range=pc:out_range=tv:out_color_matrix=bt709,format=yuv420p" -colorspace bt709 -color_primaries bt709 -color_trc bt709 -c:v libx264 -crf 14 -preset slow -c:a aac -b:a 160k -af "afade=t=out:st=29.9:d=0.1" -movflags +faststart artifacts/越岭练习曲.mp4
```

### 复测慢练速度

在按上文生成 40 秒演示后，可以单独准备慢练对照。此步骤需要 NumPy、SciPy 和 FFmpeg，临时文件约 600 MiB。使用空的目标目录。`recorded` 末尾可加 25 到 200 的整数，表示听奏前选取的速度百分比。该参数不改变回放音频。复测时不同版本的编码器、重采样器和随机数实现可能影响结果。

```powershell
$desktop = 'tests/FretStudio.DesktopTests'
dotnet run -c Release --project $desktop --no-build -- artifacts/screens primer-trials
python tools/prepare_primer.py artifacts/primer-trials artifacts/variants --video artifacts/微光练习曲.mp4
foreach ($group in Get-ChildItem -Directory artifacts/variants) {
    $percent = [int]($group.Name.Split('-')[-1])
    dotnet run -c Release --project $desktop --no-build -- artifacts/screens recorded $group.FullName
    if ($percent -ne 100) {
        dotnet run -c Release --project $desktop --no-build -- artifacts/screens recorded $group.FullName $percent
    }
}
```

每次测试生成一份 `artifacts/screens/recorded-*.csv`。要查看随源码保存的各组历史汇总，运行 `python tools/report_following.py`。

### 录音与历史数据

复测各版本的跟随表现，参见[本地回放命令](Following.md#在本地复测)。复测历史数据使用的曲目时，把逐曲记录对应的 `名称_mic.wav` 和 `名称.jams` 放在同一空目录。使用原始的 44.1 kHz 单声道 16 位 PCM 文件。

```powershell
dotnet run -c Release --project tests/FretStudio.Tests -- --guitarset D:\GuitarSet30
dotnet run -c Release --project tests/FretStudio.Tests -- --following D:\GuitarSetFollow60
dotnet run -c Release --project tests/FretStudio.Tests -- --follow-generated D:\GuitarSetFollow60
```
