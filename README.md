# AlphaBazaar — In-Game Advisor HUD & RL Agent Plugin

> 本地 CPU 即可运行的《大巴扎（The Bazaar）》王者级强化学习 AI 插件（Vanessa 专精，94 局实机排位从钻石一路打到全球传说 **`#5,903`**），支持 **游戏内可拖动黑金小悬浮窗 + 推荐卡牌/按钮呼吸感黄光提示**，一键切换 **关闭 / 仅提示（军师模式）/ 自动打**。
>
> **AlphaBazaar** is a local CPU-only Reinforcement Learning plugin for *The Bazaar* (Vanessa specialist, climbed from Diamond to Ranked Legend **`#5,903`** over 94 live runs), featuring a **draggable dark-gold in-game HUD**, **golden glow highlights** on recommended cards/buttons, and live **Off / Advisor / Auto** mode switching.

---

## 核心特性 / Features

- **黄光军师模式（默认推荐 / Advisor Mode）**：AI 实时读取当前商店、事件、升级与阵容局面，在推荐选中的卡牌或按钮（买 / 卖 / 刷新 / 离开 / 商人 / 野怪等）上叠加呼吸感金黄色外发光框，你自己手动点击，安全无侵入。
- **游戏内小悬浮窗（In-Game HUD）**：黑金半透明游戏内悬浮窗，可自由拖动、一键折叠：
  - 实时显示 **Top 1–3 推荐动作与置信度进度条**、当前阶段与胜场估值；
  - 顶部三档按钮实时切换：**`关闭`** / **`仅提示`** / **`自动打`**，无需重启脚本。
- **纯本地 CPU 推理**：PyTorch 本地推理 + C# 战前摆位与模拟器桥接，无需云端 API，开箱即用。

---

## 免责声明 / Disclaimer

- 本项目**默认并强烈推荐使用「仅提示（军师模式）」**，仅做本地局面分析与画面高亮提示，不向游戏发送任何操作指令。
- 「自动打（托管模式）」仅供离线研究与本地实验测试。在官方在线排位模式中使用自动化操作可能违反游戏用户协议并存在封号风险，请自行评估并承担责任。
- 本仓库**不包含任何官方游戏 DLL 或版权美术资源**，编译脚本仅从你本地已安装的 Steam 游戏目录读取引用。

---

## 目录结构 / Repository Layout

```text
├── plugin/                  # BepInEx 插件（StateDumpPlugin.cs：状态桥接 + 黄光高亮 + 悬浮窗 HUD）
├── bridge/                  # C# 沙盒与实机桥接（LiveRl/*.cs + BazaarSandbox）
├── python/
│   ├── live_rl/             # 推理驱动（drive.py, bridge.py）
│   └── bazaar_plugin/       # 状态读写与节拍控制
├── runtime/                 # 最小推理模型代码与配置（权重文件从 Releases 下载放入此处）
└── scripts/                 # 一键编译安装与启动脚本（setup.sh, run_advisor.sh）
```

---

## 快速开始（macOS）/ Quick Start

### 1. 环境依赖
- 已通过 Steam 安装 *The Bazaar* 且配置好 BepInEx 5（macOS 可直接参考 `plugin/bepinex_mac/build_install.sh`）
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- Python 3.10+

### 2. 一键编译并安装插件
```bash
chmod +x scripts/*.sh
./scripts/setup.sh
```
> 若游戏不在默认 Steam 目录，可在运行前指定：`BAZAAR_GAME="/path/to/The Bazaar" ./scripts/setup.sh`

### 3. 放入模型权重（GitHub Releases）
从本仓库 **Releases** 页面下载模型权重包（`alphabazaar-v0.1-weights.tar.gz`）并解压到 `runtime/` 下：
- `runtime/model/model.pt`（AlphaBazaar v0.1 策略权重，约 33 MB）
- `runtime/model/opponent_copies.tsv`
- `runtime/placer/{model.pt, critic.pt, card_text_emb.pt}`（Placement v3 摆位模型，约 14 MB）
- `runtime/data/{vocab_19_2.db, ghost_pool.jsonl}`

### 4. 启动游戏并开启黄光军师
重启 *The Bazaar* 进入一局 Vanessa 后运行：
```bash
./scripts/run_advisor.sh
```
游戏左上角会出现可拖动的 **AlphaBazaar** 悬浮窗，默认处于 **「仅提示」** 模式：推荐动作会以呼吸感金黄光标出，你也可以随时在悬浮窗上切换 **`关闭` / `仅提示` / `自动打`**。

---

## 模型说明 / Model Notes

- **AlphaBazaar v0.1（首个公开发布版本）**：
  - 英雄支持：Vanessa（当前版本专精）
  - 实机战绩：94 局排位从钻石一路打到全球传说 **`#5,903`**（钻石前 33 局场均 8.94 胜、十胜率 63.6%、PvP 胜率 73.2%）
  - 架构特点：RL 策略与胜场价值网络 + Placement v3 专职摆位神经网络 + 战前 32 套梯队对手陪练评估

---

## License / 开源协议（非商用）

- **代码与插件**：[PolyForm Noncommercial License 1.0.0](./LICENSE)（个人学习、游玩、研究完全免费，**严禁任何商业用途、付费打包或转售**）
- **预训练模型权重（Releases）**：[CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)（署名-非商业性使用-相同方式共享）
