<div align="center">

<img src="docs/logo.png" width="120" alt="GamepadMouseBar logo">

# GamepadMouseBar

<p>
<a href="README.md"><b>English</b></a> | <a href="README.zh-CN.md"><b>简体中文</b></a>
</p>

### 客厅沙发上的手柄鼠标，Mac 和 Windows 都能用。

**v2.0** — 免费开源。macOS 原生 Swift，Windows 原生 1000 Hz .NET / Win32。没有 Electron，不用配映射方案，不用离开沙发。

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-black?logo=apple&logoColor=white)](#系统要求)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%2F11%20x64-0078D4?logo=windows&logoColor=white)](#系统要求)
[![Apple Silicon](https://img.shields.io/badge/Apple%20Silicon-arm64-0a84ff?logo=apple&logoColor=white)](#系统要求)
[![Native Swift](https://img.shields.io/badge/macOS-Native%20Swift-F05138?logo=swift&logoColor=white)](#从源码构建)
[![Native Win32](https://img.shields.io/badge/Windows-1000%20Hz%20Win32-512BD4?logo=dotnet&logoColor=white)](#从源码构建)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![GitHub Stars](https://img.shields.io/github/stars/JackLiu27/GamepadMouseBar?style=social)](https://github.com/JackLiu27/GamepadMouseBar/stargazers)
[![Release](https://img.shields.io/github/v/release/JackLiu27/GamepadMouseBar?color=blue)](https://github.com/JackLiu27/GamepadMouseBar/releases)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=flat&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/jackliu27)

<img src="docs/keyboard-preview.png" alt="GamepadMouseBar 屏幕键盘浮在明亮的视频网站上，纯白页面依然清晰，搜索框保持焦点" width="100%">

<sub>按下 <b>△ / Y</b>，内置屏幕键盘立刻出现。用摇杆或十字键操作，直接打进当前输入框（不会抢走焦点），纯白页面上也一样清楚。</sub>

<br><br>

<a href="#下载与快速开始"><b>⚡ 下载</b></a> ·
<a href="#为什么用-gamepadmousebar"><b>✨ v2.0 亮点</b></a> ·
<a href="#操作一览"><b>🎮 操作</b></a> ·
<a href="#macos-与-windows-对照"><b>📊 平台对照</b></a> ·
<a href="https://github.com/JackLiu27/GamepadBatteryBar"><b>🔋 GamepadBatteryBar</b></a> ·
<a href="https://buymeacoffee.com/jackliu27"><b>☕ Buy Me a Coffee</b></a>

</div>

---

## 为什么用 GamepadMouseBar

Mac mini 或客厅 PC 接到电视之后，点播放、切应用、搜片名、退回桌面，往往还得爬起来找鼠标。通用映射工具能模拟鼠标，却容易和游戏、串流抢同一只手柄。

GamepadMouseBar 就是为这张沙发做的：

### 1. macOS + Windows，两边都是原生应用

- **macOS：** Apple Silicon 菜单栏应用，原生 Swift，走 GameController + HID，光标循环 144 Hz。
- **Windows：** 自包含单文件 `GamepadMouseBar.exe`，原生 .NET / Win32 托盘应用，光标循环 1000 Hz。
- 两台机器同一套手感：摇杆、点击、键盘、语音输入、鼠标模式 ↔ 手柄模式。

### 2. 摇杆即推即走，没有蓄力延迟

- 瞬时响应曲线：摇杆推出去，光标马上跟上，没有按时间慢慢加速的蓄力。
- 两边都有四条曲线：**Wide**（默认）、**Balanced**、**Extra Wide**、**Linear**。
- 9% 圆形死区，斜向推动不会被吸到十字轴上。
- 默认曲线推满大约 **1850 逻辑像素/秒**。
- **Windows：** 1000 Hz 循环（空闲时 250 Hz）。默认（`cursorInjection: "absolute"`）用绝对坐标 `SendInput`（`MOUSEEVENTF_ABSOLUTE | VIRTUALDESK | MOVE_NOCOALESCE`）把光标放到精确像素上，与 macOS CGEvent 定位一致，Windows 的指针速度 / 「提高指针精确度」都不会改写手感。在 `config.json` 里写 `"cursorInjection": "relative"` 可改用相对位移 `SendInput`，亚像素累积与 macOS 一致，并临时切到 1:1 指针映射。**Cursor Speed**（控制台 › 指针，或托盘）为 `0.5x`–`2.0x`，另有 `1.1x` 档。**1.0x** 是锁定的 macOS 基准速度，并按 4K / 高 DPI 电视缩放。
- **macOS：** 144 Hz 按真实经过时间缩放，曲线和最高速度与 Windows 一致。**Cursor Speed** 在控制台 › 指针页（`0.5x`–`2.0x`，另有 `1.1x` 档）；已确认的手感保持为默认 **1.0x**，曲线不变。

### 3. 游戏和串流继续独占手柄

- **Windows 三层自动暂停：** Steam `RunningAppID`、全屏 / 无边框全屏游戏、以及你自己的 `pauseProcesses` 列表。浏览器和内置视频播放器白名单保持鼠标模式，全屏时十字键负责快进和音量。
- **macOS 串流让权：** Nightjar、Moonlight、Parsec、Steam Link 在前台时完全交出手柄。串流期间，Options 长按、Edge 背键、听写和 Fn 快捷键都不会把 Mac 端叫醒。
- **串流时远程语音输入（Mac → PC，Edge Relay）：** 串流不会把手柄麦克风传给 PC，所以改由 Mac 来听。Nightjar 在前台时，按住 Edge **左背键** 或 **麦克风键** 说话（≥ 0.35 秒，松开即结束），或者轻点一下免手持说话（只有再点一次才结束）。**什么时候结束由你决定：** 中途停顿多久都不会自动结束，也不会吞掉停顿前说的话；说超过一分钟也会无缝接着识别（Apple 单次识别约一分钟的上限由程序自动衔接），只有忘了关麦克风时 10 分钟后才安全结束。按住 **Create** 2 秒也能开始 / 结束。Mac 只以输入方式录 DualSense Edge 的麦克风（不碰手柄的输出，PC 的 HD 震动照常），用 Apple 语音识别普通话（zh-CN），再由 PC 在光标处输入文字（`SendInput` Unicode，不经过剪贴板）。PC 顶部 HUD 显示「语音聆听中…」和到目前为止说的全部内容的实时字幕，然后是「识别中…」「已输入」；手柄（PC 的 HD 触感 / 震动）在开始聆听时轻弹一下、文字输入后轻落一下、出错或取消时连落两下——和在 Mac 桌面上语音输入的手感完全一样。需要两边都开启 Edge Relay，并在 Mac 上授权下面的权限。想改回让 PC 打开 Windows 语音输入（Win + H）：`defaults write io.github.jackliu27.GamepadMouseBar edgeRelay.voiceMode win-h`。
- 按住 **Create + Options** 0.6 秒打开控制台（暂停 / 恢复在概览第一张卡片，以及菜单栏 / 托盘里）。macOS 上按住 **L1 + R1 + L3 + R3** 0.8 秒可离开 Nightjar / Moonlight 回到桌面。
- **串流时 PC 的手柄丢了？**（Vibepollo 虚拟 DualSense 失败，例如 `err=1167`。）Mac 的 HUD 会提示；按住 **Fn + L3** 1 秒即可通过 Edge Relay 用应急遥控鼠标操作 PC（左摇杆 = 指针，✕ / ○ = 左 / 右键，△ = 回车）。详见 [Edge Relay](#edge-relay串流时-mac--pc)。

### 4. 左右对称，DualSense Edge 也能直接用

| 侧 | DualSense Edge | 所有支持的手柄 |
| --- | --- | --- |
| **左侧 — 语音输入** | 左背键，或 **麦克风键** | 按住 **Create** 2 秒 |
| **右侧 — 鼠标 ↔ 手柄** | 按住右背键 0.5 秒 | 按住 **Options** 2 秒 |

- 语音输入在 Windows 上发送 **Win + H**。在 Mac 上使用和远程语音输入同一套语音识别（见 [macOS 语音输入](#macos-语音输入)）：灵动岛实时字幕，停顿不会结束也不会吞掉前面的话，文字直接输入到前台应用。麦克风键和 Edge 左背键支持按住说话、松手结束，也可以点一下开始、再点一下停止。按住 **Create** 2 秒则开始或停止。Windows 上停止时先发 Win + H，约 0.14 秒后（让最后一句文字上屏）若语音输入栏仍开着、且前台窗口没变，才用 Esc 关掉它；绝不会把多余的 Esc 发给游戏或对话框。
- Edge 右背键需要连续按住 **0.5 秒** 才切换模式，握持手柄时误碰不会切换。按满 0.5 秒立即切换一次（不用松手），按住不放不会重复；不到 0.5 秒松开则什么都不做。Mac 通过 Edge Relay 转发给 PC 时同样是按住 0.5 秒。
- Windows 游戏已经自动暂停鼠标模式时，右侧切换仍然可用，启动器或弹窗要点一下也不用放下手柄。
- DualSense Edge 的 **Fn + ↑ / ↓ / ← / →** 可从菜单栏 / 托盘指定四个应用，用来启动或切到前台。`Fn + △/○/✕/□` 仍留给手柄自己的配置切换。
- 按住 DualSense Edge 的 **Fn** 时，本工具不响应 △ ○ ✕ □、Options、Create，Edge 原生的 Fn + △○✕□ 切换配置不受影响。单按 FnL / FnR 默认无动作。
- 第一只手柄（1P）默认鼠标模式，之后接入的（2P+）默认手柄模式；每只手柄只切换自己的模式，1P 重连后自动恢复鼠标模式。震动反馈只发给按键的那只手柄。
- **控制台：** 菜单栏 / 托盘只保留状态、**打开控制台**、**暂停 / 恢复** 和 **退出**。任意手柄按住 **Create + Options** 0.6 秒即可打开控制台，不会抢走前台应用的焦点。控制台共 6 页（概览、指针、语音、快捷启动、反馈、按键与帮助），躺在沙发上用手柄就能全部操作：十字键 / 左摇杆移动，✕ 选择，○ 返回，L1 / R1 切页，右摇杆滚动。2P 只能修改自己的手柄。Windows 上的暂停从 Create + Options 移到了控制台、托盘菜单，或设为「暂停 / 恢复」的按键绑定。
- **DS5Dongle / USB 有线（完整能力）：** 用手柄自己的四声道音频（第 3/4 声道）做 HD 触感，手柄麦克风可用于听写，从蓝牙切换过来保留原座位。蓝牙或串流时回退到普通震动，增强功能在「手柄与能力」里显示「需要 DS5Dongle 或 USB 有线连接」。电视 / AirPods 始终保持为默认音频设备。详见 [docs/architecture.md](docs/architecture.md)。
- 支持 DualSense、DualSense Edge、Xbox 和 Switch。普通手柄同样支持 Create / Options 的 2 秒对称操作。麦克风键在 DualSense 和 DualSense Edge 上都可用。背键和 Fn 是 DualSense Edge 特有能力。DualSense 触控板手势适用于 DualSense 与 DualSense Edge。
- 多只手柄可以同时连着。第一只默认开启鼠标模式，后连上的默认关闭。右背键按住 0.5 秒或 Options 长按 2 秒只切换**这一只**手柄，2P 打开或关闭鼠标模式都不会把 1P 踢掉。

### 5. 客厅细节

- 屏幕顶部无边框灵动岛提示：**Mouse Mode**、**Gamepad Mode**、**Voice Typing**。
- DualSense 满功率震动和短促模式提示音，都可单独关闭。
- 不抢焦点的屏幕键盘：macOS 上紧凑高对比，Windows 上按 4K 沙发观看距离放大。
- 智能全屏：Windows 进入发 **F11**，退出先发 **Esc**，150 ms 后若仍全屏才补 **F11**。macOS 进入发 **⌃⌘F**，退出先发 **Esc**，必要时再补 **⌃⌘F**。

另外仍内置：DualSense 触控板、主机风格屏幕键盘、窗口切换、媒体键，以及菜单栏 / 托盘里的操作速查。

---

## 操作一览

![GamepadMouseBar 操作：鼠标模式与键盘模式](docs/controls.png)

**Create** / **Options** 短按保持原来的功能。按住 2 秒才是 v2.0 的新快捷键。

### 鼠标模式

| 输入 | macOS | Windows |
| --- | --- | --- |
| **左摇杆** | 移动光标（144 Hz） | 移动光标（1000 Hz） |
| **右摇杆** | 平滑滚动 | 平滑滚动 |
| **✕ / A** | 左键 / 拖拽 | 左键 / 拖拽 |
| **○ / B** | 右键 | 右键 |
| **△ / Y** | 屏幕键盘 | 屏幕键盘 |
| **□ / X** | 浏览器后退（`⌘[`） | 浏览器后退（`Alt+←`） |
| **十字键 ↑ / ↓** | 上一页 / 下一页 | 上一页 / 下一页 |
| **十字键 ← / →** | 音量减 / 加 | 音量减 / 加 |
| **L1** | 最小化（`⌘M`） | 最小化 |
| **R1** | AltTab 窗口切换 | Alt+Tab 切换 |
| **L2** | 显示桌面 | 显示桌面（`Win+D`） |
| **R2** | 播放 / 暂停 | 播放 / 暂停 |
| **Create** 短按 | 关闭窗口（`⌘W`） | 浏览器 / 标签式应用里关闭标签（`Ctrl+W`）；其他应用温和关闭当前窗口（`WM_CLOSE`，等同标题栏 ✕）。绝不发 `Alt+F4`，绝不关闭桌面、任务栏、开始菜单或锁屏 |
| **Create** 按住 2 秒 | 语音输入 | 语音输入（`Win+H`） |
| **Options** 短按 | 切换全屏 | 切换全屏（`F11` / `Esc`） |
| **Options** 按住 2 秒 | 鼠标模式 ↔ 手柄模式 | 鼠标模式 ↔ 手柄模式 |
| **麦克风键**（DualSense / Edge） | 语音输入 | 语音输入 |
| **Edge 左背键** | 语音输入 | 语音输入（可改键） |
| **Edge 右背键** 按住 0.5 秒 | 鼠标模式 ↔ 手柄模式 | 鼠标模式 ↔ 手柄模式（可改键；改成其他动作时按下即触发） |
| **Fn + ↑↓←→**（Edge） | 启动已指定的应用 | 启动已指定的应用 |
| **Create + Options** 0.6 秒 | 控制台 | 控制台 |
| **L1 + R1 + L3 + R3** 0.8 秒 | 离开 Nightjar / Moonlight，回到桌面 | — |
| **Fn + L3** 1 秒（串流时） | 开 / 关 PC 的应急遥控鼠标（Edge Relay） | 没有手柄时接收 |
| **单只 Joy-Con** | 十字键移动，A / X 点击 | — |

### DualSense 触控板

| 手势 | 作用 |
| --- | --- |
| **单指移动** | 1:1 移动光标，抬起再放下可离合，不会跳 |
| **单指轻点** | 左键 |
| **按下触控板** | 左键；按住移动即可拖拽 |
| **双指轻点** | 右键 |
| **双指上下** | 带惯性的自然滚动 |
| **双指向右 / 左滑** | 浏览器前进 / 后退 |

触控板灵敏度（**Fine**、**Standard**、**Fast**）在控制台 › 指针页切换（Windows 托盘里也有）。

### 全屏视频（自动）

支持的浏览器或播放器进入全屏后，十字键改为快进和音量：

| 输入 | 作用 |
| --- | --- |
| **十字键 ← / →** | 后退 / 快进 |
| **十字键 ↑ / ↓** | 音量加 / 减 |

macOS 播放器：Chrome、Safari、Edge、Firefox、Brave、Arc、Opera、Vivaldi、IINA、VLC、QuickTime、Apple TV、Infuse、Plex、mpv。  
Windows 播放器包括 Chrome、Edge、Firefox、Brave、Opera、Vivaldi、VLC、mpv、MPC-HC、PotPlayer、Plex，以及忽略列表里的哔哩哔哩、爱奇艺、腾讯视频、优酷、QQLive 等桌面客户端。

### 屏幕键盘

| 输入 | 作用 |
| --- | --- |
| **左摇杆 / 十字键** | 移动高亮 |
| **✕ / A** | 输入 |
| **□ / X** | 删除（按住连删） |
| **R1** | 空格 |
| **L1** | 一次性 Shift |
| **L2** | 切换输入法（Windows 为 `Win+Space`） |
| **R2 / Options** | 回车 |
| **R3** | 上下翻转 |
| **○ / B** 或 **△ / Y** | 关闭 |

键盘面板不会成为焦点窗口，原来的输入框会继续保住光标。

**Windows 11 开始菜单 / 搜索。** 开始菜单、搜索、通知中心和快速设置由系统外壳画在所有普通“置顶”窗口**之上**（只有装在 Program Files、经过签名的 `uiAccess` 程序才能更高），以前会挡住键盘中间。现在键盘会主动让开：键盘打开期间每 200 毫秒检查一次是否有显示中的系统弹出面板（`StartMenuExperienceHost`、`SearchHost`、`ShellExperienceHost` 等进程的窗口：可见、未被 DWM 隐藏，取真实边框位置）。新版 Windows 11 把开始菜单 / 搜索画在一个和屏幕一样大的透明窗口里，所以这种窗口在前台时，会在后台用 UI 自动化读出真正的面板位置（不会卡住键盘）；读出来之前，键盘先避开开始 / 搜索面板通常所在的位置（按任务栏居中或靠左、紧贴任务栏上方、按当前缩放的 Windows 11 尺寸）。触摸键盘 / 输入法候选框（`TextInputHost`）永远不算弹出面板。若与键盘重叠，就移到能放下的最大空位——在 4K 电视 200% 缩放下就是开始 / 搜索面板的**正上方**，约 60–66% 大小，搜索框就在键盘下方、始终看得见（也考虑了手机连接侧栏、多显示器、居中 / 靠左任务栏）。面板关闭后键盘以原大小回到原位（等 0.3 秒，从开始菜单切到搜索时不会来回跳）。如果你拖动或翻转过键盘，那个位置就是它的“原位”：从那里让开，之后也回到那里。移动键盘不会抢焦点，开始菜单 / 搜索保持打开并继续接收按键。日志在键盘打开时记录 `keyboard: flyout scan at show: …`，有面板打开 / 关闭时记录 `keyboard: flyout scan changed: …`（每个系统窗口的进程、类名、位置、是否可见、cloak 状态，以及为什么采用或排除），然后是 `keyboard: moved out of the way of …` / `keyboard: shell flyout gone; restored …`。

---

## macOS 与 Windows 对照

| | **macOS** | **Windows** |
| --- | :---: | :---: |
| 原生运行时 | Swift 菜单栏应用 | 自包含 .NET / Win32 托盘应用 |
| 光标循环 | 144 Hz | 1000 Hz（空闲 250 Hz） |
| 响应曲线 | Wide / Balanced / Extra Wide / Linear | 同样四条 |
| Cursor Speed 倍率 | 控制台：0.5x–2.0x（默认 1.0x） | 控制台 / 托盘：0.5x–2.0x（默认 1.0x） |
| 指针路径 | CGEvent 移动光标 | 绝对坐标 `SendInput`（默认）或相对位移 + `MOVE_NOCOALESCE` |
| DualSense / Edge HID | 共享读取，不独占 | 共享读取，不独占 |
| Xbox / Switch | GameController | Xbox 及其他 XInput 手柄；Switch 在系统把它暴露为 XInput 时可用 |
| DualSense 触控板 | ✅ | ✅ |
| 语音输入 | Apple 语音识别，输入到前台应用（可改回系统听写） | `Win+H` |
| Create / Options 按住 2 秒 | ✅ | ✅ |
| Edge 背键、麦克风、Fn 启动器 | ✅ | ✅ |
| 自动暂停 | 串流让权：Nightjar、Moonlight、Parsec、Steam Link | Steam 游戏、全屏 / 无边框游戏、`pauseProcesses` |
| 视频播放器白名单 | 全屏十字键媒体模式 | 全屏十字键媒体模式 + 忽略列表 |
| 灵动岛提示 | ✅ | ✅ |
| DualSense 震动 + 提示音 | ✅ | ✅ |
| 屏幕键盘 | 紧凑、不抢焦点 | 4K 缩放、不抢焦点 |
| 安装方式 | 解压后把 `GamepadMouseBar.app` 移到应用程序文件夹 | 便携 `GamepadMouseBar.exe` |
| 额外权限 | 辅助功能；麦克风 + 语音识别（语音输入；只有改用 `system-dictation` 时才需要打开听写） | 首次运行可能遇到 SmartScreen / 解除锁定；可选 SYSTEM 输入服务（UAC 提示） |

---

## 系统要求

**macOS**

- Apple Silicon（M1 或更新），macOS 13 Ventura 或更新
- 辅助功能权限
- 若要用语音输入：第一次使用时允许 **麦克风** 和 **语音识别**（改用 `system-dictation` 时则需打开 **系统设置 › 键盘 › 听写**）
- 若要向 PC 远程语音输入（Edge Relay）：**麦克风** 与 **语音识别** 权限
- 使用 Edge Relay：Mac 与 PC 的时钟相差不能超过 **±30 秒**（两边都打开自动网络校时）
- GameController 兼容手柄（DualSense、DualSense Edge、Xbox、Switch 等）

**Windows**

- Windows 10 或 11，64 位
- DualSense（`VID_054C&PID_0CE6`）、DualSense Edge（`VID_054C&PID_0DF2`），或 XInput 手柄
- 发布的单文件 exe 不需要另外安装 .NET

---

## 下载与快速开始

请到 [**GitHub Releases**](https://github.com/JackLiu27/GamepadMouseBar/releases) 下载最新版本。也可以按下面步骤从 `main` 自行构建，或到 [Actions](https://github.com/JackLiu27/GamepadMouseBar/actions) 下载最近一次成功的 **Build macOS** / **Build Windows** 产物。

### Windows

1. 从 [GitHub Releases](https://github.com/JackLiu27/GamepadMouseBar/releases) 下载 `GamepadMouseBar.exe`（或 `GamepadMouseBar-v2.0.x-win-x64.exe`）。
2. 若出现 SmartScreen，选 **更多信息 › 仍要运行**。也可以右键 exe › **属性 › 解除锁定**。
3. 运行后托盘会出现图标，再连接手柄。
4. 可选：托盘 › **Start with Windows**。

配置和日志在 `%APPDATA%\GamepadMouseBar\`（`config.json`、`GamepadMouseBar.log`）。

### macOS

1. 从 [GitHub Releases](https://github.com/JackLiu27/GamepadMouseBar/releases) 下载 `GamepadMouseBar-v2.0.x-macos-arm64.zip` 并解压。
2. 把 `GamepadMouseBar.app` 移到 `/Applications` 或 `~/Applications`。
3. 打开应用。若 Gatekeeper 拦截临时签名版本，到 **系统设置 › 隐私与安全性 › 仍要打开**。
4. 允许 **辅助功能**；第一次按语音输入时会请求 **麦克风** 和 **语音识别** 权限。

若要登录时自动启动、崩溃后自动拉起，运行 `scripts/install.sh`（发布压缩包里也有）：它会安装带 `KeepAlive` 的 LaunchAgent（崩溃后约 5 秒内重新启动；菜单 **退出** 后不会被拉起）。LaunchAgent 和登录项**二选一**，不要同时使用。GamepadMouseBar 本身也不会同时运行两份（第二份会记日志后退出），但只保留一种启动方式更省心。如果之前在 **系统设置 › 通用 › 登录项** 里加过它，运行 `install.sh` 后请把那一项删掉。

### 从源码构建

**macOS**（需要 Xcode 或命令行工具）：

```bash
git clone https://github.com/JackLiu27/GamepadMouseBar.git
cd GamepadMouseBar
./scripts/build.sh
./scripts/install.sh
```

**Windows**（需要 .NET 8 SDK）：

```bat
dotnet publish windows\src\GamepadMouseBar\GamepadMouseBar.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o windows\publish
```

---

## 权限与首次设置

### macOS 辅助功能

![辅助功能设置](docs/accessibility-setup.png)

1. 点击菜单栏图标。若显示 **Accessibility: Not allowed**，点它，或自行打开 **系统设置 › 隐私与安全性 › 辅助功能**。
2. 打开 **GamepadMouseBar**。如果列表里没有，点 **+**，选择 `~/Applications/GamepadMouseBar.app`。
3. 用触控 ID 或密码确认。应用会在一秒内识别到权限。

如果辅助功能权限缺失或被撤销，菜单栏图标会变成黄色警告三角，屏幕上方出现常驻 HUD 提示（权限恢复前一直显示，即使关闭了 HUD 设置也会显示；串流客户端在前台时暂时隐藏），手柄轻震三下。按住的鼠标键会立刻松开。权限恢复后一切自动还原。

#### 更新后保留辅助功能权限（本机稳定签名）

临时（ad-hoc）签名的版本（CI 产物、没有证书时的本地构建）每次构建身份都会变，macOS 因此在每次更新后丢掉辅助功能授权。在 Mac 前用键盘鼠标执行一次即可根治：

```bash
./scripts/setup-local-signing.sh           # 在登录钥匙串中创建 “GamepadMouseBar Local Signing”
./scripts/setup-local-signing.sh --verify  # 检查状态
```

脚本会询问登录钥匙串密码（让 `codesign` 使用私钥时不再弹窗），macOS 也会请你确认信任该证书。之后 `build.sh` 会用这张证书签名，并使用固定的 designated requirement（`identifier "io.github.jackliu27.GamepadMouseBar" and certificate leaf[subject.CN] = "GamepadMouseBar Local Signing"`）；`install.sh 路径/GamepadMouseBar.app` 安装 CI 构建时会先用它重新签名（`scripts/resign-local.sh` 可对任意副本做同样的事）。换成新签名后的第一次安装需要最后再授权一次辅助功能，之后的更新都会保留授权。只有签名身份真的变化时 `install.sh` 才会提示。没有证书时（例如 GitHub Actions）会回退到临时签名并给出说明。

### macOS 语音输入

Mac 桌面上的语音输入和远程语音输入用的是同一套流程，所以不管在 Mac 上打字还是串流时在 PC 上打字，手感都一样：用手柄麦克风（DS5Dongle 的纯输入 DualSense 设备，没有时用默认输入）录音，Apple 语音识别普通话（zh-CN，夹杂的英文单词也能识别），灵动岛显示到目前为止说的全部内容的两行实时字幕；松开（按住说话）或再点一次（免手持）后，文字以 Unicode 按键事件**只输入一次**到前台应用（不经过剪贴板，不经过也不切换输入法）。停顿不会结束会话，也不会吞掉前面的话（Apple 识别器在停顿后会重新开始一段，程序会保留之前说的内容）；超过一分钟自动无缝换到新的识别任务；忘了关时 10 分钟后安全结束。开始聆听时手柄轻弹一下，文字输入后轻落一下，出错或取消时连落两下。第一次使用会请求麦克风和语音识别权限。

想改回 Apple 系统听写（旧行为：静音后自动停止，跟随当前键盘输入法）：`defaults write io.github.jackliu27.GamepadMouseBar voice.localEngine system-dictation`（改成 `speech` 或删除该项即恢复）。使用系统听写时，按一次开始、再按一次停止并提交；GamepadMouseBar 会优先点前台应用「编辑」菜单里的 **开始听写** / **停止听写**，找不到时再回退到完成 / 回车，或系统听写快捷键（没有 Apple 键盘的 Mac mini 上，常见是连按两下 Control）。系统听写跟随当前键盘输入法；菜单栏里的 **Voice Typing Input Source**（默认 **Follow Current**）可以在听写前切到拼音等指定输入法，结束后再恢复原来的输入法。

### macOS 麦克风与语音识别（远程语音输入）

只有串流到 PC 时的远程语音输入会用到。第一次触发时，macOS 会为 GamepadMouseBar 申请 **语音识别** 和 **麦克风** 权限。弹窗出现在 Mac 上（可能在串流画面后面），请切回 Mac 点一次允许。若之前拒绝了，到 **系统设置 › 隐私与安全性 › 麦克风** 和 **› 语音识别** 里打开；在此之前 PC 的 HUD 会提示「请在 Mac 授权麦克风与语音识别」。临时签名的更新可能让权限失效，HUD 再次出现这条提示时重新允许即可。macOS 提供普通话本机识别时优先在本机识别（更快、不走网络）；本机识别失败或没有结果时自动改用 Apple 语音服务器。不按触发键就不会录音，结束聆听后立即释放麦克风。

### Windows SmartScreen

exe 是普通的未签名桌面程序，第一次运行时 SmartScreen 可能会提示。选 **更多信息 › 仍要运行**，或在文件属性里 **解除锁定**。

### Windows UAC 安全桌面（可选）

UAC 提示（变暗的安全桌面）和锁屏运行在 Winlogon 安全桌面上，普通程序无法点击。可选的 **安全桌面输入服务**（托盘子菜单，或 `GamepadMouseBar.exe --install-input-service`）是一个和 Sunshine 同架构的小型 SYSTEM 服务：安装后鼠标模式在 UAC 提示和锁屏上也能点击，其他时候仍走原来的直接 `SendInput` 快速路径，游戏中不参与。卸载：托盘子菜单，或 `GamepadMouseBar.exe --uninstall-input-service`。细节与安全模型见 [windows/README.md](windows/README.md#uac-secure-desktop--lock-screen-optional-input-service)。

### Edge Relay（串流时 Mac → PC）

Edge Relay 是 Mac 在 Nightjar / Moonlight 位于前台时发给 PC 的一条带签名的 UDP 旁路（端口 **47891**），传串流本身传不了的东西：Edge 背键（`toggle_mode`、语音）、Fn + 十字键（`fn_slot`）、远程语音输入（`type_text`、`voice_status`），以及 v2 新增的 PC 健康心跳和应急遥控鼠标。

**设置。** Mac：`defaults write io.github.jackliu27.GamepadMouseBar edgeRelay.targetHost 192.168.x.y`（PC 的局域网 IP）和 `edgeRelay.secret <共享密钥>`，再在控制台（概览）里打开 **Edge 按键中继**。PC：`config.json` 里设 `"edgeRelay.enabled": true`、`"edgeRelay.secret": "<同一个密钥>"`（端口 `edgeRelay.port`，默认 47891），并在 Windows 防火墙里允许 GamepadMouseBar 的 UDP 入站。每个包都是规范化 JSON + 共享密钥的 HMAC-SHA256；PC 只接受私有 / 链路本地地址的来源，两端都会拒绝重放（每个发送方的序号必须递增）以及时间戳相差超过 **±30 秒** 的包——**请让两台机器都使用自动网络校时**。Mac 不需要开放端口：PC 沿 Mac 自己发出的那条 UDP 流回复。

**心跳（v2）。** 串流时 Mac 每 2 秒发一个 `ping`，PC 回一个签名的 `pc_status`（可用手柄数、鼠标模式、安全桌面输入服务 `ok` / `degraded` / `not_installed`、程序版本，以及没有手柄时最近一次 HID 打开错误码，例如 `1167`）。所以 Mac 控制台显示的是上一次串流的真实状态——「已连接 · PC 在线 · 1 只手柄 · 延迟 3 ms」「PC 手柄未连接！(err=1167)」「PC 无响应」（6 秒没有回复）、旧版 PC 程序，或时钟偏差提示——而不是笼统的「正在中继」。如果 PC 在线但 **手柄数为 0 超过 3 秒**，屏幕上方会出现不抢焦点的 HUD 提示，并告诉你应急组合键；手柄恢复后提示自动消失。

**应急遥控鼠标（v2）。** Vibepollo 没能在 PC 上建立虚拟 DualSense 时，坐在沙发上就完全没法操作 PC。串流时按住 **Fn + L3 1 秒**（任一 Fn 键），Mac 上的手柄就变成 PC 的遥控鼠标；同样的组合键再按一次关闭。HUD 显示 **应急遥控鼠标：开** 和按键说明：

| 按键 | 应急遥控鼠标 |
| --- | --- |
| 左摇杆 | 移动指针（相对位移，每秒约 70–100 次） |
| 右摇杆 | 滚动（上下、左右） |
| ✕ / ○ / □ | 左键 / 右键 / 中键（按住 ✕ 可拖动） |
| △ | 回车 |
| 十字键 ← / → / ↑ / ↓ | Esc / Tab / Win / Alt+Tab |

为什么选这个组合键：Fn + △○✕□ / Fn + Create / Fn + Options 属于 Edge 固件，Fn + 十字键是快速启动（`fn_slot`），L1 + R1 + L3 + R3 是返回桌面（按下 L1 / R1 / R3 会取消这个组合键），背键 / 麦克风键 / Create 仍保持原来的中继功能（应急鼠标开着时照样能语音输入）。应急鼠标开着时 Fn + 十字键仍是快速启动。只有 PC 回了 `pc_status` 且报告 0 个手柄时才能开启；PC 一报告有手柄就**自动关闭**（绝不和恢复后的虚拟 DualSense 抢），串流离开前台或关闭中继时也会关闭。PC 只在（a）该 Mac 有已开启的应急会话（每 0.5 秒保活）**并且**（b）PC 上 0 个手柄时才注入；有手柄时所有应急包一律拒绝。按键是固定白名单（Esc、回车、Tab、Win、Alt+Tab），其他任何键都打不出来；位移会被限幅，每种包都限速，2 秒收不到包时仍按着的键会被松开。注入走与鼠标模式相同的输入路径，装了可选的安全桌面输入服务后，在 UAC 提示上也能点击。

**边说边看到字（v3）。** 按住背键说话时，PC 的灵动岛会展开成两行实时字幕，到目前为止说的全部内容（包括停顿之前的）即时显示（和 Mac 听写、实时字幕一样），最新一行在下方、随说随往上滚，更早的内容用“…”表示。它只是预览：松开后最终文本仍像以前一样**只输入一次**、干干净净——不会往 PC 输入框里边打边退格，所以输入法、开始菜单 / 搜索的联想和网页输入框都不受干扰。Mac 最多每秒约 7 次发送有变化的识别结果（`voice_status` 的 `partial`，带 `session` 编号，迟到或丢失的数据包绝不会让旧字重新出现）；串流时 Mac 自己不显示任何 HUD，所以电视上只有一个提示，不会叠两个。长时间停顿时 Mac 每 5 秒重发一次 `listening`，PC 的提示在整个会话期间都不会消失（Mac 掉线时 35 秒内仍会自动隐藏）。旧版 PC 会直接忽略字幕包；旧版 Mac 不会发送。

**语音输入确认（v2）。** PC 会确认收到的每个 `type_text` 分块（`type_text_ack`）；Mac 收到确认后不再重发该分块；如果 v2 的 PC 一直没有确认，Mac HUD 会提示 **PC 未确认输入**。不会回确认的旧版 PC 照常工作。

新旧版本混用是安全的：两端都会忽略不认识的包类型；旧版 PC 用旧的 `pong` 回应 ping（控制台显示「旧版 PC 程序」）；旧版 Mac 不发 ping。协议规格在 [`protocol/edge-relay.json`](protocol/edge-relay.json)（常量、消息、HMAC 测试向量），macOS 和 Windows 两端的单测都读取它。

---

## 疑难解答

| 问题 | 处理 |
| --- | --- |
| Mac 上光标不动 | 打开辅助功能。确认菜单显示 Active，并且已连接手柄。 |
| Mac 更新后光标不动 | 到辅助功能里开关一次 GamepadMouseBar（签名变了，`install.sh` 会提示）。执行一次 `scripts/setup-local-signing.sh`，以后的更新就会保留授权。 |
| Mac 语音输入没反应 | 在「系统设置 › 隐私与安全性」里允许 GamepadMouseBar 使用麦克风和语音识别，让文本框保持焦点，并允许辅助功能。若设置了 `voice.localEngine = system-dictation`，还要打开听写。 |
| Windows 语音输入没反应 | 先点进文本框，再按麦克风键 / Create 2 秒 / 左背键。系统需能使用语音输入（`Win+H`）。 |
| Windows 上 UAC / 游戏启动器窗口里光标点不了 | 该窗口为管理员权限，Windows 会拦截普通权限程序的输入（`SendInput` err=5），HUD 会提示。在控制台 → 概览 → 权限里点 **以管理员重启**，或开启 **以管理员权限自启**（通过任务计划在登录时以管理员启动，替代普通开机启动）。UAC 安全桌面（屏幕变暗）和锁屏需要安装可选的 **安全桌面输入服务**。 |
| Windows 游戏里光标还在动 | 自动暂停需要 Steam `RunningAppID`、全屏 / 无边框游戏，或 `pauseProcesses` 里的进程名。游戏里偶尔要点鼠标时，按住 **Options** 2 秒。 |
| 串流时 Mac 和 PC 抢手柄 | 让 Mac 上的 Nightjar、Moonlight、Parsec 或 Steam Link 处于前台。串流让权看的是前台应用。 |
| 远程语音输入在 PC 上没有打出字 | 两边都要开启 Edge Relay（密钥一致）。Mac 上允许麦克风与语音识别（见上文）。先在 PC 上点进文本框。PC HUD 的错误提示会说明哪一步失败；`~/Library/Logs/GamepadMouseBar.log` 里有 `voice relay:` 记录。 |
| 控制台显示「PC 无响应」 | 检查两边的 PC IP、端口 47891 和共享密钥；在 Windows 防火墙里允许 GamepadMouseBar（UDP 入站）。Mac 不需要开放入站端口：PC 沿 Mac 自己发出的那条 UDP 流回复。 |
| HUD 提示 PC 手柄未连接 | Vibepollo 的虚拟 DualSense 失败了（例如 `err=1167`）。按住 **Fn + L3** 1 秒开启应急遥控鼠标，在 PC 上处理好后退出串流再重新进入。 |
| HUD 提示 Mac 与 PC 时钟相差 N 秒 | Edge Relay 会拒收时间相差超过 ±30 秒的包。两边都打开自动校时（Windows：设置 › 时间 › 立即同步；Mac：系统设置 › 通用 › 日期与时间）。 |
| 串流时 Mac 上 Options 按住 2 秒没反应 | 这是故意的。先离开串流，再切换模式。 |
| SmartScreen 拦截 exe | 更多信息 › 仍要运行，或解除锁定。 |
| 键盘挡住输入框 | 按 **R3** 翻到另一侧，或拖顶部条。 |
| 打开开始菜单 / 搜索时键盘变小、换了位置（Windows） | 这是有意的：这些面板由系统画在所有应用窗口之上，键盘会移到它们上方的空位，面板关闭后自动回到原位。日志里有 `keyboard: flyout scan …`（看到了哪些系统窗口、用了哪个、为什么排除）、`keyboard: moved out of the way of …` 及面板位置。 |
| Windows 认不到 DualSense | 用蓝牙配对或 USB 连接。DualSense / Edge 走 HID；其他手柄需要 XInput。 |

macOS 日志：`~/Library/Logs/GamepadMouseBar.log`  
Windows 日志：`%APPDATA%\GamepadMouseBar\GamepadMouseBar.log`

### 自定义自动暂停

**macOS** — 串流客户端写在 `Sources/main.swift` 顶部（`pauseBundleIDs`、`streamClientNames`）。

**Windows** — 编辑 `%APPDATA%\GamepadMouseBar\config.json`：`pauseProcesses`、`ignoreProcesses`、响应曲线、光标速度、Edge 按键和 Fn 快捷键。

---

## 卸载

**macOS**

```bash
bash scripts/uninstall.sh
```

**Windows** — 从托盘退出，删除 `GamepadMouseBar.exe`，如有需要再删 `%APPDATA%\GamepadMouseBar\`。若开过开机启动，先在托盘里关掉。若装过安全桌面输入服务，先在托盘子菜单里卸载（或运行 `GamepadMouseBar.exe --uninstall-input-service`）。

---

## 项目结构

```
Sources/                 macOS 原生 Swift 应用
windows/                 Windows 原生托盘应用
scripts/build.sh         构建 macOS .app 和发布 zip
scripts/install.sh       安装到 ~/Applications 并设置登录启动（KeepAlive）；会用本机证书重签 CI 构建
scripts/uninstall.sh     移除 Mac 应用和 LaunchAgent
scripts/setup-local-signing.sh  一次性创建本机稳定签名证书（更新后保留辅助功能权限）
scripts/resign-local.sh  用本机证书重新签名 GamepadMouseBar.app
protocol/edge-relay.json Edge Relay 共享协议规格与 HMAC 测试向量（两端单测都读取它）
docs/                    架构说明、Logo 和 README 配图
```

---

## Mac 沙发游戏套件

| 工具 | 作用 |
| --- | --- |
| **GamepadMouseBar**（本仓库） | 客厅 Mac / PC 上的手柄鼠标、DualSense 触控板、屏幕键盘、语音输入，以及鼠标 ↔ 手柄切换 |
| [**GamepadBatteryBar**](https://github.com/JackLiu27/GamepadBatteryBar) | 在 Mac 菜单栏显示 PS5 / Xbox / Switch 手柄电量，低于阈值时提醒 |

---

## 参与贡献

欢迎提 Issue 和 Pull Request。

## 许可证

[MIT](LICENSE) © 2026 JackLiu27

## 支持这个项目

<div align="center">

这套工具是为客厅里的 Mac mini、沙发上的 PC 和 144 Hz 电视做的。如果它让你少跑几趟去拿鼠标，点一颗 ⭐ **Star** 或请一杯 ☕ **Buy Me a Coffee**，都能帮上下一个版本。

<br>

<a href="https://buymeacoffee.com/jackliu27"><img src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black" alt="Buy Me a Coffee" height="40"></a>
&nbsp;
<a href="https://github.com/JackLiu27/GamepadMouseBar"><img src="https://img.shields.io/github/stars/JackLiu27/GamepadMouseBar?style=for-the-badge&label=Star%20on%20GitHub&color=black" alt="Star on GitHub" height="40"></a>

</div>
