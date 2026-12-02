# 🪟 WinMotion — 给 Windows 11 补上缺失的窗口动画

<p align="center">
  <img src="https://img.shields.io/badge/Windows-11-0078D4?logo=windows11&logoColor=white" alt="Windows 11">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/%E9%9B%B6%E6%B3%A8%E5%85%A5-no%20injection-7C5CE0" alt="零注入">
  <img src="https://img.shields.io/github/v/release/XxuCyprus/WinMotion?color=7C5CE0" alt="Release">
  <img src="https://img.shields.io/badge/License-MIT-7C5CE0" alt="License">
  <br>
  <img src="https://img.shields.io/github/stars/XxuCyprus/WinMotion?style=social" alt="stars">
</p>

> Windows 打开新窗口的方式是凭空出现。WinMotion 按 **「从哪来」** 重做这一刻：任务栏点的从那个图标起飞，开始菜单点的从菜单项起飞，文件夹里双击的从文件位置起飞。不注入任何进程，不修改系统文件，不 Hook 其他程序。

<p align="center">
  <img src="assets/open-animation.png" width="920" alt="打开动画关键帧：副本从点击的图标起飞">
</p>

---

## ✨ 它能做什么

- **打开窗口** — 窗口从你点击的位置飞出并落定，起点是**你实际点的那个对象**，不是窗口的某个比例
- **最小化 / 还原** — 默认交给 Windows 官方动画；设置里可切换为 **WinMotion 飞向任务栏图标**，一键 A/B 对比
- **打断动画** — 打开到一半再点图标，副本从当前位置直接反向收回；收起途中再点，从当前位置反向长回来
- **其余过渡** — 最大化、向下还原、贴边分屏、关闭，交给 Windows 官方动画

动画参数可调：内置 **macOS 风格**（平滑收敛）与 **iOS 风格**（二阶阻尼弹簧，按物理峰值过冲回弹），时长、曲线、起始大小、回弹强度都能调。

<p align="center">
  <img src="assets/settings.png" width="920" alt="设置页：预设、曲线、时长与手感微调，右侧实时预览与当前生效参数">
</p>

---

## 🔬 关键设计

### 交接：为什么用户看不见切换

副本是实时 DWM 缩略图，而窗口被取消最小化后的头几十毫秒自身没有有效帧（实测 WPS：`ShowWindow` 后 5ms 画面转白 20ms，再白 10ms）。实时缩略图会把这几十毫秒如实转播，表现为还原后闪一下。

处理方式：交接前先把副本所占的屏幕区域抓成位图，绘制在覆盖层自身；随后在副本**背后**恢复窗口的 alpha、移除临时样式、解除过渡抑制，200ms 后（应用已完成首帧绘制）撤图。位图与副本逐像素一致，所以那次切换在视觉上不存在。

<p align="center">
  <img src="assets/handover.png" width="920" alt="两段式交接时序：恢复动作全部发生在副本背后">
</p>

定格帧只适用于「已存在有效旧帧」的窗口。还原时窗口保留着最小化前的表面，可以定格；开窗时表面刚重建、应用尚未绘制，定格得到的是半成品，会把空白留满整个 hold 周期，因此开窗路径不使用该机制。

### 时序：判据是 f(0.2)，不是曲线名称

窗口运动应当是从静止加速 → 行进 → 减速停止，对应二阶阻尼弹簧（`Spring`，ω = 6.9/T，残余 0.06%）。`OutQuint` 在 20% 的时间走完 67% 的行程，剩下 80% 近乎静止，读感是瞬间到位后缓慢挪动 —— 曲线名字听起来很「非线性」，实际形态不对。

可量化的判据是 **f(0.2) 落在 0.35–0.45**：低于该区间显得拖沓，高于则接近瞬移。

<p align="center">
  <img src="assets/curve-comparison.png" width="920" alt="Spring 与 OutQuint 的位移曲线对比">
</p>

时长随距离调整但设上限：320ms 适合原地放大，跨越 1000px 的飞行意味着每帧 200px。超过 450px 后按时长线性拉伸，倍率上限 1.18 —— 更高的上限会让同一手势在不同距离上产生 340ms 与 459ms 的差异，破坏一致性。

### 几何：落点取可见边框

`GetWindowRect` 在 Windows 10/11 上包含不可见的拖拽边框（实测每边 10~11px），而 DWM 缩略图的源尺寸等于 `DWMWA_EXTENDED_FRAME_BOUNDS`。用窗口矩形当落点会使副本放大一圈，真窗口显示后回缩，表现为落地跳动。

最后一个采样点强制取 `e = 1`：阻尼弹簧在 p = 0.99 时仍残留约 0.2%，在 700px 窗口上即 1~2px 的抖动。

---

## 🛡 安全边界

样式接管有硬边界：**不对已经可见的窗口下手**。

`WS_EX_LAYERED` 会使 Chromium / Electron 系应用渲染为纯灰或纯黑，且仅重启应用可恢复。当前实现遵守的边界：

| 时机 | 条件 |
|------|------|
| **CREATE** | 仅当窗口尚不可见（或 UWP cloaked）才压暗（`TryDimAfterCreate` 第一道门） |
| **SHOW** | 仅当事件延迟落在一个合成周期内（`WithinTakeoverBudget`，60Hz 下约 16ms + 16ms 量化余量）才压暗；超出即说明窗口已被合成，放弃接管走原生 |
| **此后** | 所有操作仅作用于 WinMotion 自己的覆盖层，不再碰目标窗口的样式 |

另外两条不可协商的约束：

- **不修改系统动画开关** —— 被压暗的窗口已带 layered 与过渡抑制（均跨进程生效），本就得不到 DWM 原生过渡，无需全局关闭 `MinAnimate`
- **隐身状态带身份指纹** —— HWND 会被系统回收，恢复前比对 pid 与窗口类名，不匹配一律不处理

---

## 🛠 技术栈

| 类别 | 技术 |
|------|------|
| 语言 | C#（.NET 10） |
| UI | WinForms + GDI+ 自绘（设置页为单画布） |
| 合成 | DWM 缩略图（`DwmRegisterThumbnail`）、分层窗口、`DwmFlush` 帧同步 |
| 元素定位 | UI Automation（任务栏按钮、桌面图标） |
| 系统接口 | Win32（user32 / dwmapi / shcore），P/Invoke |
| 依赖 | 无第三方库，仅 BCL |

---

## 📂 项目结构

```
WinMotion/
├── src/
│   ├── WinMotion/                    # 主程序（托盘应用）
│   │   ├── Core/
│   │   │   ├── MotionOrchestrator.cs # 编排：创建/显示/最小化/还原的所有时序
│   │   │   ├── WindowDimmer.cs       # 跨进程压暗与恢复，带身份指纹账本
│   │   │   ├── AnimationEngine.cs    # 弹簧曲线、时长预算、帧驱动
│   │   │   ├── OverlayHost.cs        # 飞行副本所在的覆盖层窗口
│   │   │   ├── TaskbarLocator.cs     # 任务栏按钮 / 桌面图标的 UIA 定位
│   │   │   ├── SplashCard.cs         # 冷启动首帧的启动卡片
│   │   │   └── Guardian.cs           # 卡死检测与自救
│   │   ├── Native/NativeMethods.cs   # 全部 P/Invoke 声明集中于此
│   │   ├── Settings/                 # 配置、自启、快捷方式、原生动画开关
│   │   ├── Tray/                     # 托盘宿主与设置页
│   │   ├── ProbeRunner.cs            # --probe / --measure 诊断命令
│   │   └── SelfTest.cs               # 197 项纯断言自检
│   └── WinMotionDemo/                # 「体验动画」启动的演示进程
├── tools/
│   ├── ClickProbe/                   # 真实点击序列的压测工具
│   └── make_icon.py                  # 图标生成脚本
├── scripts/                          # 构建、自检、端到端回归
├── assets/                           # README 图示
└── docs/STATUS.md                    # 支持范围与已知限制
```

---

## 🚀 使用方式

### 直接下载（推荐）

前往 [Releases](https://github.com/XxuCyprus/WinMotion/releases/latest) 下载
`WinMotion-0.9.52-win-x64.zip`（64.6 MB）。**包内自带 .NET 运行时，不需要安装 SDK 或任何依赖。**

1. 解压到任意目录（避免需要管理员权限才能写入的路径）
2. 双击 `WinMotion.exe`，程序驻留系统托盘
3. 右键托盘图标 → **设置**，调整曲线与时长
4. 点 **「▶ 体验动画」** 会启动一个真实的新窗口，当场验证效果

`WinMotionDemo.exe` 是「体验动画」调用的演示进程，需与主程序放在同一目录。

<p align="center">
  <img src="assets/demo-window.png" width="760" alt="体验动画会打开的真实窗口，底部显示本次实际生效的参数">
</p>

### 从源码构建

```powershell
# 需要 .NET 10 SDK；scripts/install-dotnet.ps1 可装便携版，无需管理员权限
dotnet build src/WinMotion/WinMotion.csproj -c Release
dotnet build src/WinMotionDemo/WinMotionDemo.csproj -c Release

# 纯断言自检，不碰桌面，退出码 0 = 全绿
src\WinMotion\bin\Release\net10.0-windows\WinMotion.exe --selftest

# 一条命令跑完：构建 → 自检 → 真机冒烟 → 断言退出后无残留
powershell -File scripts/verify.ps1
```

`scripts/` 下另有三个端到端回归脚本，判据是**结果**而不是日志：

| 脚本 | 验的是 |
|------|--------|
| `restore-e2e.ps1` | 点任务栏图标后，窗口是否真的回到屏幕上 |
| `minimize-e2e.ps1` | 最小化后，窗口是否真的收起 |
| `drag-e2e.ps1` | 拖动窗口期间不产生动画、松手后状态正确 |

---

## ⚠️ 已知限制

**平台**

- 仅 Windows 11（25H2 实测）。实现依赖 Win11 的 DWM 合成器行为，不支持 Windows 10 及更早版本
- x64；ARM64 未验证
- 混合 DPI 多显示器未系统验证（单显示器已实测）

**接管边界**

- 以管理员权限运行的窗口不允许修改样式 → 原生显示（不闪、无动画）
- **创建即显示**的窗口（WinForms `Application.Run(form)` 这类把 `WS_VISIBLE` 写进创建参数的）：外部进程无法在创建与显示之间插入 → 原生显示
- 事件在队列里滞留超过一个合成周期（系统极忙时）→ 原生显示
- 全屏独占游戏自动跳过
- 检测不到来处的窗口（开机自启、后台弹窗）按设置的回退方式播放

**还原路径**

- 还原动画依靠**接管任务栏的那一次点击**：点中「已识别且当前最小化」的窗口图标时，该点击不传给 Windows，窗口保持最小化直到副本落地。若飞行未能启动，独立看门狗会在 420ms 后强制设回可见 —— 宁可没有动画，不能点不动
- 还原飞行上限 **260ms**：为保证连点可靠，时长由点击间隔推导并封顶，设置中的「还原时长」高于该值时不再生效
- **≤300ms 的连点**无法保证每次点击独立生效：交接期物理下限约 375–450ms（含目标应用映射首帧）
- 用键盘还原（Win+数字、Alt+Tab）没有点击可接管，走 Windows 自身的还原动画

**配对与显示**

- 任务栏按钮配对依赖 UIA：同名多窗口场景可能无法唯一配对，此时交回系统原生行为
- 任务栏按钮显示名被本地化的应用（记事本、计算器、画图）无法按名匹配；光标在其图标上停留过之后即可匹配
- Electron / Chromium 应用还原时首帧有延迟（实测 107–183ms），该窗口由定格帧覆盖，属预期行为
- 光标从未在标题栏按钮上停留过（纯键盘 Win+D、脚本触发）时，最小化会有一帧空白

**其他**

- 无障碍支持不完整：读屏与全键盘操作尚未覆盖全部控件
- 不实现关闭动画：窗口销毁快于跨进程事件送达（`EVENT_OBJECT_DESTROY` 到达时句柄已失效），仅剩的可行方案是内容滞后的快照或进程注入，两者都不采用

---

## 🙏 致谢

设计时研究了 [Windhawk 的窗口动画 mod](https://windhawk.net/mods/windows-animations)（[源码](https://github.com/ramensoftware/windhawk-mods)），其通过进程内注入达到更彻底的效果。其中两点被本项目采用：

- `DWMWA_TRANSITIONS_FORCEDISABLED` 可跨进程抑制原生过渡
- 来处解析只依据最近一次点击，而非当前光标位置

若需要 genie 最小化等效果，建议直接使用该 mod。

---

## 📄 许可证

本项目采用 [MIT](LICENSE) 许可证。
