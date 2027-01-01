# 电吉他模型训练

Windows 客户端已包含权重，日常构建和使用无需执行本目录中的脚本。此处用于离线训练、检查来源和导出 ONNX。

## 数据与模型

[电吉他单音清单](../electric-sources.json)和[其他音色清单](timbre.json)记录 FreePats 的 CC0 单音、固定版本与 SHA-256。`prepare.py` 只处理清单内的样本。电吉他仅取第 1、2 次拨弦，第 3 次留作内部检查。`signals.py` 和 `enhance.py` 随机生成带有准确起音、持续时间、重新拨弦和音高变化标记的短练习，叠加不同的响度、失真、延迟、混响和干扰乐器。没有把用户歌曲、分离轨或用户曲谱加入训练。相同乐器的不同次拨弦仍有相似性，合成验证集不能代表陌生的真实录音。

前三个网络使用相同的卷积与时序注意力结构，每个有 238,212 个参数。它们来自同一训练过程的三个阶段，可能犯相似的错误。`pickup` 主攻拨弦，`context` 加强对其他乐器的抑制，`technique` 进一步学习延音和连续音高变化。客户端在 C# 中按 [PickupFeatures](../../src/FretStudio.Core/Analysis/PickupFeatures.cs) 计算双窗频谱，多个网络复用同一份输入。ONNX 只含神经网络部分。

专业识谱增加 `parts` 和 `stage`，分别接收 4 通道和 16 通道特征。前者从技法模型初始化，在独立编排的主音和节奏声部上联合学习起音、延音、连续音高与时频掩码。后者还读取经过实际分离模型处理的练习混音，学习分离时的串音、衰减与声像偏移。训练中随机交换左右、改变音域、相对音量和效果，允许两把琴同音或一方休止。第二阶段附加的效果声部损失只用于训练。客户端只读取两个输出，分别为 `[1,8,128,49]` 和 `[1,128,288]`。

## 在独立目录复跑

使用 Linux、Python 3.12 和支持 CUDA 的 PyTorch。运行以下命令前位于仓库根目录。训练用过 PyTorch 2.8.0+cu128。实际工作目录会写入单音、缓存与中间权重，建议放在仓库外。

```bash
scripts="$PWD/tools/train-pickup"
work=$(mktemp -d)
cd "$work"
python3.12 -m venv .venv
source .venv/bin/activate
python -m pip install torch==2.8.0 --index-url https://download.pytorch.org/whl/cu128
python -m pip install -r "$scripts/requirements.txt"
python "$scripts/prepare.py" --download
python "$scripts/train.py"
HARD=1 BEGIN=10500 COUNT=25500 python "$scripts/train.py"
HARD=1 CURVE=1 BEGIN=25500 COUNT=54500 STOP=51000 python "$scripts/train.py"
HARD=1 CURVE=1 BEGIN=51000 COUNT=54500 python "$scripts/train.py"
python "$scripts/export.py" 10500 output/pickup.onnx
python "$scripts/export.py" 25500 output/context.onnx
python "$scripts/export.py" 54500 output/technique.onnx
sha256sum output/*.onnx
```

### 训练主音与节奏声部

接续上面的工作目录。保留 `model-54500.pt`、`trainbank.npy` 和 `augmented.npz`。单独训练 `parts` 不用启动分离模型。生成 `stage` 初始模型的缓存时需要桌面应用内置的 `htdemucs_6s.onnx` 和 CUDA 版 ONNX Runtime，48,000 个短片段约占 37 GiB。这里将 GPU 运行库装到独立目录，只在生成缓存时启用，导出仍使用原来的 CPU 运行库。训练机使用 CUDA 12、cuDNN 9 和 `onnxruntime-gpu==1.22.0`。

```bash
mkdir -p output
python "$scripts/train_parts.py"
python "$scripts/export_parts.py" parts-36000.pt output/parts.onnx
python -m pip install --no-deps --target ./ortgpu onnxruntime-gpu==1.22.0
(
  export PYTHONPATH="$PWD/ortgpu:${PYTHONPATH:-}"
  export LD_LIBRARY_PATH="$(printf '%s:' "$VIRTUAL_ENV"/lib/python*/site-packages/nvidia/*/lib)${LD_LIBRARY_PATH:-}"
  python "$scripts/studio.py" --stop 24000
  python "$scripts/studio.py" --start 24000 --stop 48000 --dynamics
)
python "$scripts/adapt.py" parts-36000.pt --limit 24000 --steps 8000
python "$scripts/adapt.py" views-8000.pt --name focus --focus --limit 31200 --steps 4000 --rate .00013
python "$scripts/adapt.py" focus-4000.pt --name focus --focus --start 4000 --limit 48000 --steps 8000 --rate .00012
python "$scripts/export_parts.py" focus-12000.pt focus.onnx
sha256sum output/*.onnx
```

每个缓存块有 48 个片段，前 8 块用于观察验证误差。此次分轨训练和复测环境的 NumPy 为 2.5.5，基础模型环境的版本见 `requirements.txt`。复测使用独立的 [test-parts.py](../test-parts.py) 生成器和第 3 次直接拾音样本。该样本没有加入训练清单。实测需要在生成器的工作目录另行放入清单中的 `direct/*_03.wav`。见[分轨复测步骤](../../docs/Transcription.md#复测分轨和推弦)。

### 训练逐音复核模型

`tracking.onnx` 在专业模式最后单独读取将要试听的吉他总轨或分离声部。输入为两种窗长的频谱 `[1,2,128,288]`，输出 `[1,16,128,49]`。前五个通道估计拨弦、延音、运动、相对音高和起音偏移。中间五个通道以 20 音分为间距估计发声音高，最后六个通道估计可能使用的琴弦。起音和滑动中的音高可以分开跟踪。客户端保留每四帧一次的弦号分布，结合整句的按弦跨度和正在延续的弦选指法。模型共 546,144 个参数，导出文件 2,261,085 字节。

仍在同一个工作目录运行，先保留 `model-54500.pt`、合成训练缓存和 `output`。以下两套数据需另行下载，仅用于训练或验证。下载时保持压缩包原名，脚本会核对 SHA-256。作者、版本与使用方式见[素材说明](../../third-party/Attribution.txt)。

- [GuitarSet 1.1.0](https://zenodo.org/records/3371780) 的 `annotation.zip` 与 `audio_mono-pickup_mix.zip`。使用 00 到 04 号演奏者的 300 段录音与逐弦标注，排除 05 号演奏者。请使用这个记录对应的版本。
- [Guitar-TECHS](https://zenodo.org/records/14963133) 的 `P1_singlenotes.zip`、`P1_chords.zip`、`P1_scales.zip` 以及对应的三个 `P2_` 压缩包。使用直录和音箱麦克风信号、单音与和弦音阶练习的逐弦信息。排除 P3 的乐曲和所有人的专项技法录音。两种收音方式可对应同一次演奏。

```bash
# 先学合成乐句，再加强长音、拨弦与推滑弦。--stop 保留原计划的余弦学习率进度。
python "$scripts/train_tracking.py" --steps 32000 --rate .00069 --stop 11000
python "$scripts/train_tracking.py" --start 11000 --steps 32000 --rate .00043 --exposed

# 以 34% 概率采样真实演奏。保存混合权重后，移开下一阶段会同名覆盖的检查点。
python "$scripts/players.py"
python "$scripts/train_tracking.py" --start 32000 --steps 48000 --rate .00019 --exposed --players
python "$scripts/tracking.py" tracking-32000.pt tracking-40040.pt --blend tracking-48000.pt --fraction .40
mkdir -p adapted
mv tracking-48000.pt adapted/

# 首先冻结主干，使用 P2 单音和 GuitarSet 训练选弦。随后用 P1 与 P2 的数据联合微调。
python "$scripts/electric.py"
python "$scripts/train_tracking.py" --players --exposed --electric first --steps 51000 --rate .0015 --start 40040 --fingering-only --workers 5 --stop 49000
python "$scripts/train_tracking.py" --players --exposed --electric both --start 49000 --steps 63000 --rate .000132 --workers 6
python "$scripts/tracking.py" tracking-49000.pt tracking-4926.pt --blend tracking-63000.pt --fraction .26
python "$scripts/tracking.py" tracking-4926.pt output/tracking.onnx
sha256sum output/tracking.onnx
```

`40040` 和 `4926` 是两次权重混合的文件标识。`--fraction` 指第二份权重的占比。导出阶段会校验 ONNX 并在 CPU 上做数值比较。此次使用 Python 3.12、PyTorch 2.8.0+cu128、NumPy 2.5.5 和 RTX 5070 Ti Laptop GPU。最初训练分阶段运行，迁移、并行数据加载及数值库差异可能影响复训结果。两个试听曲目和部分练习用于开发阶段选型与听辨，均未作为训练样本。IDMT-SMT-Guitar 仅用于本地评测，训练脚本不读取它。

### 训练混音拨弦复核模型

`recovery.onnx` 在专业模式检查分离轨上接近消失的拨弦。吉他、吉他加效果声、效果声和原曲分别提供长窗和短窗频谱，四路保留相对强弱。输入为 `[1,8,128,288]`。输出为 `[1,4,128,49]`，依次估计起音、延音、前后 40 毫秒内是否有拨弦，以及当前帧是否有拨弦。两个复核输出与前两个输出共享输入，不能把它们当成四次独立测量。最终还要和分离轨的跟踪结果、起音相位、其他弦已经解释的谐波及前后音符相互核对。

先生成 48,000 个 2.56 秒的短片段，再生成 28,800 个带更强伴奏和更多实录乐句的短片段。缓存约 30 GiB。吉他和干扰乐器单独生成，混合后用同一分离模型处理。干净吉他仅用于训练或比对，推理时只读取输入录音和本机估计。模型从 `tracking-4926.pt` 初始化，复核网络在后 28,800 段上学习识别第一阶段的误检。随后用两个集合一起微调主网络。每个集合的开头 384 个片段均不用于梯度更新。

```bash
(
  export PYTHONPATH="$PWD/ortgpu:${PYTHONPATH:-}"
  export LD_LIBRARY_PATH="$(printf '%s:' "$VIRTUAL_ENV"/lib/python*/site-packages/nvidia/*/lib)${LD_LIBRARY_PATH:-}"
  python "$scripts/remaster.py" --stop 48000
  python "$scripts/remaster.py" --start 48000 --stop 76800 --calibrate
)
python "$scripts/train_recovery.py" --out band48 --steps 16000 --count 48000
python "$scripts/train_recovery.py" --verify --initial band48/recovery-16000.pt --start 48000 --count 28800 --steps 5400 --rate .00082 --out holdpass
python "$scripts/train_recovery.py" --refine --initial band48/recovery-16000.pt --steps 12200 --count 76800 --rate .000155 --out wide76
python "$scripts/recovery.py" wide76/recovery-12200.pt holdpass/calibration-5400.pt output/recovery.onnx
sha256sum output/recovery.onnx
```

合并后的网络有 604,588 个参数，导出文件为 2,499,447 字节。导出脚本检查 ONNX 结构、输出形状及数值，并在 CPU 上对照 PyTorch。应用只执行推理，训练脚本与训练缓存无需随客户端安装。

### 训练叠录与轻拨复核模型

这些步骤只用于研究。在独立训练机上准备足够的临时空间，单是 100,800 段叠录缓存就约 78 GiB。客户端不生成这些数据。已发布的权重可直接运行和构建，无需复训。

先保留上面生成的 `focus-12000.pt`、`parts-36000.pt`、技法模型、两份拨弦复核检查点和合成、实录样本。`overdub.py` 从 GuitarSet 00 至 04 号中挑选 120 对有对应主音和伴奏的录音。另 30 对未作为配对样本参与此阶段，但其单条录音可能已用于之前的逐音模型。混入 Guitar-TECHS P1、P2 的练习和合成音，覆盖休止、延迟、声像接近、弱主音与伴奏同音。前 38,400 段用于立体声掩码。接着加入 24,000 段混合练习和 38,400 段声像、音量更接近的叠录。模型在每段混音本机分离后的频谱上学习。没有将试听歌曲或程序用户的音乐库用于训练。

`stage` 的两路起音预测分别读取十通道幅度与声像、以及额外带六通道相位变化的输入。两路在应用 sigmoid 前按 40% 和 60% 加权。立体声掩码来自独立训练的分支。`compose_stage.py` 只保留所需计算，检查两个固定随机输入的输出，避免调整拨弦分数时意外改变掩码。`confidence` 再用 36 张对齐的概率图，联合检查两声部的起音、延音和相邻八度。它在多个旧检查点的输出上学习，不能把各次预测视为相互独立的投票。

以下给出复训方法。幅度分支使用 29,500 步，该次试验未保留全部优化器参数，下方学习率与稳定性参数用于复训参考。为恢复中断训练，使用同一个工作目录与相同的参数重新运行带 `--resume` 的命令。只需运行合并步骤时，可直接使用已有的三个 ONNX 分支。

```bash
(
  export PYTHONPATH="$PWD/ortgpu:${PYTHONPATH:-}"
  export LD_LIBRARY_PATH="$(printf '%s:' "$VIRTUAL_ENV"/lib/python*/site-packages/nvidia/*/lib)${LD_LIBRARY_PATH:-}"
  python "$scripts/overdub.py" --stop 100800
)
python "$scripts/adapt.py" focus-12000.pt --resume --focus --name duoFit --input overdubs --limit 38400 --steps 8400 --rate .000105
python "$scripts/stamp.py" --backup focus-12000.pt
python "$scripts/train_confidence.py" --out gate1 --steps 12000
python "$scripts/confidence.py" gate1/confidence-12000.pt output/confidence.onnx
python "$scripts/adapt.py" focus-12000.pt --resume --expanded --focus --name orbit2 --input overdubs --limit 100800 --steps 29500 --rate .000137 --stability .29
python "$scripts/adapt.py" focus-12000.pt --resume --expanded --focus --phase --name phase1 --input overdubs --limit 100800 --steps 35500 --rate .000137 --stability .29
python "$scripts/export_parts.py" duoFit-8400.pt duoFit.onnx
python "$scripts/export_parts.py" orbit2-29500.pt orbit2.onnx
python "$scripts/export_parts.py" phase1-35500.pt phase1.onnx
python "$scripts/compose_stage.py" phase1.onnx orbit2.onnx duoFit.onnx output/stage.onnx
sha256sum output/stage.onnx output/confidence.onnx
```

### 复现与校验

- 已有本地单音时可省去 `--download`，仍会逐个验证摘要。换一组样本时应新建工作目录以免错用旧缓存。
- 以批次 12 训练并保存指数移动平均权重。`BEGIN` 载入指定步数的权重并重新建立优化器。最后一阶段在 51,000 步重启，余下 3,500 步使用固定学习率 0.00008。训练日志的峰值匹配仅供观察收敛，正式评估请使用[一对一匹配](../../docs/Transcription.md#复测三档识谱)。
- 导出时在固定输入上核对 PyTorch 和 ONNX Runtime 的输出。不同设备与库版本的训练结果可能略有变化。下列 SHA-256 仅用于识别此次提交的权重。导出脚本不会改写客户端模型。

| 文件 | SHA-256 |
| --- | --- |
| pickup.onnx | `84a41b04fea6ea9d2d4492cb59b0a527a654a84761187cfbf192947423bebc61` |
| context.onnx | `860ba05a6c40bbd4b8d9f760f8a93c27a460a4de9f20492d8b870e2f73dcb653` |
| technique.onnx | `a148277f714e2948e52ca9052185d844becf362bbfe1f2ad28e61cc9ded004bc` |
| parts.onnx | `d7872d1599b389b82d55c340ddedebbdc82cbad131d96d47e74ec90ec5a9f6db` |
| tracking.onnx | `5b41ffe09524edcef9cc8958dc1087756f42a23c270664b03c48d8e86ed9dac4` |
| recovery.onnx | `e553add17a574540fc287e33ac37a2897fded4f512830ee6a99fd5b292b717c4` |
| stage.onnx | `4606b173d14f47396201cda6dc1e7b7f998aef501fb7dbfd75e337923eb645fd` |
| confidence.onnx | `4662f673208da4e4e6cf4d69806e9e408ed6ea43e72b02366dd809d02cdec555` |

播放器采样可用 `python "$scripts/../pack-electric.py" "$work"` 另行构建。此命令会改写仓库中的 `clean.bin` 和 `drive.bin`，执行前请确认需要重新生成。素材来源见[第三方说明](../../third-party/Attribution.txt)。
