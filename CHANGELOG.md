# Changelog

WinMotion 的对外变更记录。首个公开版本为 **v0.9.51**；在此之前为内部迭代阶段，不保留逐版本记录。

## v0.9.53

按完整审查报告重做点击/交接状态机，并修复认领判定、钩子存活、落地揭示与打开来源四条链路上的确认缺陷。

### 时长与设置：一个手势只用一个时长

- 删除随距离拉伸（超过 450px、上限 1.18×）、按点击间隔收缩（`BudgetedDuration`、还原 260ms 上限）与隐藏的 `×0.85`；打开、最小化、还原都直接使用设置时长 150–900ms，透明度与位移共用同一缓动，最小化不过冲。
- 删除未在界面提供的 `RestoreDurationMs`，最小化与还原共用“最小化 / 还原时长”；旧配置中的该字段被忽略，`ConfigVersion` 升到 3，`Sanitize` 将时长夹取到 150–900ms。
- 设置页「动画时长」滑杆下限由 80ms 改为 150ms，与 `Sanitize` 一致。
- 启动时清点已打开的窗口并预填矩形缓存（`RectCache.Seed`），`_currentFg` 也在此处初始化。

### 认领：鼠标移动和打字不再把正常还原判成“用户已离开”

旧 `EvaluateClaim` 把 `GetLastInputInfo` 当作“用户切走”的证据：飞行开始 50ms 后任何鼠标移动或按键都会让本次手势永久变成 `MovedOn`，窗口随后被放到当前前台下方且不激活，必须再点一次才到最上层。另外 `_currentFg` 在启动时没有初始化，`fgAtStart = 0` 必然判离开；按下目标直接取 `WindowFromPoint` 的根窗口，点任务栏时永远不等于目标 hwnd；打开窗口的 `ResolveClaimStartedByUser` 只看“最近 3 秒内有没有按过键”。

- `ClaimEvaluator.Evaluate` 改为事实判定：只有“手势开始后有一次落在别处的按压”或“前台变成另一个普通应用窗口”才算 `MovedOn`；鼠标移动、滚轮、打字不参与判定，`fgAtStart = 0` 不据此判离开，shell / 桌面 / 任务栏 / 覆盖层 / 自有进程不属于“另一个应用”。
- 手势开始时取实时 `GetForegroundWindow()`；watcher 就绪时同步 `_currentFg`。
- 按下目标映射到路由目标 hwnd，并记录锚点（任务栏按钮矩形、桌面图标矩形或启动点与按下时刻）；同一按钮、同一图标的后续按压仍视为对准本手势。
- 打开路径不再使用 `ResolveClaimStartedByUser`：只有创建时绑定到启动按压的窗口才算用户发起，其余为 `Background`。

### 层级与激活：正常手势先置顶再激活并验证，切走后保持安静

- `RaiseToFront`、`Reconcile` 与打开落地统一走 `RevealFrontAfterCover`：Claimed / AlreadyForeground 先 `SetWindowPos` 到目标 z 序（仅目标本身 topmost 才使用 topmost band），再 `TryActivate`。`TryActivate` 连接当前、前台、目标三个输入线程，检查 `SetForegroundWindow` 返回值，1–2 个合成周期后校验最终前台，失败时降级一次 `SwitchToThisWindow`，日志记录 fgBefore / fgAfter / attach / setFg / fallback。
- 打开落地只在撤掉封面、清 `Landing`、结束 flight **之后**才激活；旧实现只调 `RaiseZOrderOnly`，从不激活。
- `ShowGuardedAndRaise` 每次手势只评估一次认领并记录原因；等待首帧期间的重试只重新 `ShowGuarded`，不再反复武装抬升轮询。每次落地递增 `RaiseGen`，过期 token 的抬升直接退出，不会把窗口压到前台下方。
- `QuietPlaceBelowForeground` 在目标非 topmost、前台为 topmost 时改用 `HWND_TOP`，不把普通窗口插进 topmost 带。

### 点击钩子：存活判定改为按下序号，长按不再重挂

旧存活判据先等 80ms，再判断“距上次 hook 按下是否 ≥80ms”——此时该按下必然已超过 80ms，守卫恒失效；任何按住超过约 110ms 的点击都会在点击中途重挂钩子（一次会话 40 次 `re-arming`）。

- 新 `ClickLiveness` 比较按下序号：物理按住 200ms 而钩子未见到本次按下时恰重挂一次；短按由采样看到按下而钩子无记录时补挂一次；钩子已见到的长按 0 次重挂。`_lastHookPressTick` 不再参与判据。
- `RestartHook` 加锁串行，先装新钩再拆旧钩，旧代回调直接透传，委托引用最多保留两代。
- `HandOffToShell` 保证按下与抬起成对：物理抬起先于注入按下到达时吞掉抬起，由后台线程依次注入按下与抬起，避免 Explorer 收到孤立事件。
- `VerifyAlive` 返回真实安装状态；看门狗发现缺失即重挂；Guardian 判定卡死后调用 `EmergencyUnhook` 置挂起位，恢复后 `Resume`，卡死期间的存活采样与重试不再抢装钩子。

### 落地揭示：撤销屏幕采样“首帧检测”，改为固定类别保持 + 可见性/对齐校验

旧 `FirstPaint` 在封面仍覆盖窗口时抓屏采样，读到的是封面自身（且基线点与采样点存在 1px 偏移），结果是与内容相关的随机信号；280ms 到点即强制撤封，即使窗口仍 iconic；4s 兜底因缩略图已提前注销而立即返回；打开路径恢复前没有冻结封面，移除 `WS_EX_LAYERED` 时的白帧被直播。

- 删除屏幕采样。封面按窗口类别固定保持：普通 Win32 100ms；Chromium / Electron / WinUI / UWP 与无标题窗口 240ms；上限 280ms。到期后仍须满足非 iconic、可见且 live rect 与封面矩形差 ≤1px 才撤封面。
- 280ms 仍未就绪时保留封面并交给 `LandingRescue`；救援按 `LandingGen + Landing` 判断存活，不再依赖已注销的缩略图句柄；所有退出路径统一清理封面、`Landing`、过渡抑制与 flight。
- 冻结抓图移到后台（`FreezeAtAsync`）；撤封前按 `GetVisibleRect` 对齐冻结封面（`AlignFreeze`），对齐后等一个合成周期复查。
- 打开路径在 `RestoreAsync` 前也冻结最后一帧；`coverUntil` 从 `RestoreAsync` 完成时刻起算并增加 2 个合成周期（旧实现从 `BeginLanding` 起算，实测仅剩 29ms）。
- 仍未实现 Windows.Graphics.Capture + D3D11 帧比较；本版没有任何“检测到首帧”的声称，README 与状态文档已按实际行为改写。

### 打开来源：单槽 intent 改为按压环，创建时绑定

- 启动面按压（任务栏、桌面、Start 等 shell 表面）保存在容量 8 的不可变环内；应用内部点击不入环、不覆盖已有 intent。双击按系统双击时间与拖动阈值合并，并更新 `LastPressSeq`。
- `OnObjectCreate` 把不晚于 `CreatedMs` 的最近按压绑定到窗口（`BoundLaunch`、`LaunchPressSeq`、`LaunchFgAtPress`）；`ResolveAnchor` 只读该绑定。回退顺序改为：绑定 launch → 记录的按压位置 → 配置回退 icon-cache → 窗口中心。
- 任务栏起跳矩形与按钮名在按下时随 intent 记录；跨显示器时把起点夹到窗口所在显示器。
- 桌面探测只在按压落在桌面时启动，改用单次 `AutomationElement.FromPoint` 取代全量 `FindAll`；未完成时按按下点作 `press-estimated` 起跳。

### 状态机、任务栏与路由

- `PublishRoutes` 的 `Own` 改用实时 `IsIconic`、飞行状态与前台；`Reconcile` 对要求可见但已经可见的窗口执行置顶与激活，不再静默丢点击；稳定态下前台、显示、隐藏事件同步 `Desired`。
- 自发 `SW_MINIMIZE` / `SW_RESTORE` 的归属改为单调序号 `SelfMinimizeReq / SelfRestoreReq`，不再取决于 `Epoch` 是否相等。
- 任务栏身份增加窗口属性存储读取 AUMID（`SHGetPropertyStoreForWindow` / `PKEY_AppUserModel_ID`），进程 AUMID 与可执行路径作为回退；补充 Explorer 与“应用接力”别名；Explorer 不使用标题到按钮名的匹配。
- 快照与路由行从同一个不可变 `SnapshotBundle` 读取；hook 要求 `RouteRow.SnapshotAtMs` 等于当前快照、快照晚于最近一次布局变化、年龄不超过 1000ms（`RouteFreshness`）。
- 快照循环按开始时间计时（约 250ms 一轮）；`RefreshSnapshot() == -1` 时 25ms 后重试；窗口创建、显示、隐藏、销毁触发的补刷改为立即一次，再在 300ms 后补一次稳定快照。
- 全部 UIA 调用收口到单 STA worker（`Core/Uia.cs`）串行执行；空快照不再覆盖已有好快照；`TryGetIconForWindow` 增加按 hwnd 缓存与快照代次。
- `GetRestoreRect` 识别 `WPF_RESTORETOMAXIMIZED`（最大化后最小化按工作区恢复，全屏按显示器矩形），逻辑抽为纯函数 `ResolveRestoreRect`。
- 合成周期采样只在活动飞行期间进行，避免空闲抖动拉偏帧周期。

### 可靠性与诊断

- **压暗链**：`DimChain` 覆盖整个重试退避过程，SHOW 与延迟重查以链状态为准；`TryDimAfterCreate` 每次重试重新计算 Prime；`ArmShowWatch` 对所有已落地压暗且未显示的窗口生效（60s 过期）；`OnObjectUncloak` 先做 `IsOpenAnimatable` 判定，否决即撤销压暗并记原生跳过；新增 explorer 辅助窗口类过滤。
- **账本写入**：`AtomicFile` 使用含 pid 与 guid 的唯一临时名，对 IO 与权限错误重试 4 次并清理临时文件；失败日志带 hwnd、类名与错误，并计入 `dim-ledger-failed`。
- **跨进程写入**：`CrossProc` 所有任务改走最空闲 lane，同一 hwnd 通过独立队列保持先后顺序；`SetWindowLong` 前先发 20ms `WM_NULL` 探测，超时跳过该窗口，避免堵住其他窗口。
- **watcher 与 guardian**：启动等待事件钩子安装与点击钩子就绪（有界 1.2s），暴露 `Faulted` 事件并由托盘气泡提示；钩子缺失每 5s 重试；Guardian 卡死时恢复所有压暗、挂起钩子、以线程信息模式写 dump 并检查返回值与错误码。
- **UI 线程异常**：只恢复无主压暗（`RestoreOrphansAsync`，飞行或落地中的压暗不算孤儿），不再撤销全部正在进行的打开动画。
- **禁用与退出**：`SetEnabled(false)` 与 `Dispose` 共用 `CleanupAllFlights`（反注册落地副本、调用释放、清冻结帧与过渡抑制）；重新启用立即 `PublishRoutes`。
- **诊断**：托盘菜单新增“导出诊断摘要”（写入 `%LOCALAPPDATA%\WinMotion\diagnostics.txt`）；`gesture`、`claim`、`activate`、`open intent`、`open native`（带 `[process|class]`）、`landing revealed` 等关键日志升为 Info；summary 增加 `open-landed`、`open-cancelled`、`iconic-native`、`dim-ledger-failed`、`rearm-count`、`stale-routing-native`。
- **清理**：删除无调用点的 PreArm 整套代码、`FinishStaleSwallow`、`OwnClickFor*`、`ArmRestoreWatchdog`、`PendingGesture`、`RaiseZOrderOnly` 等失效路径。

### 已知限制（本版）

- 覆盖层为单飞行层加独立停放层：每次飞行与落地按目标及认领结果摆放在对应 z 序带，但两个窗口同时飞行时仍共用同一个飞行层 z 序；逐飞行独立层尚未实现。
- 创建即显示（create-visible）的窗口、管理员窗口，以及预压暗未赶在首次显示前落地的窗口仍走原生显示；未实现 LaunchGhost。
- 独占全屏与游戏探针、任务栏分组按钮的整组行为尚未在真机逐项对照。

### 验证

- `dotnet build -c Release`：0 警告 0 错误。
- `--selftest`：260 项通过（新增认领事实判定、`ClickLiveness` 序号、`RouteFreshness` 代次/脏标记/时效、`DimChain`、`ResolveRestoreRect` 等纯模型断言；移除同义反复与死代码断言）。
- `--taskbar-dump`：快照配对结果与窗口的 AUMID / exe 路径一并输出，未配对项给出原因。
- **未在本机执行真机 E2E 与连点矩阵**（避免抢占当前桌面会话）。`scripts/restore-e2e.ps1` 新增 `-QuitRunning` 开关（默认拒绝关闭正在运行的实例）、不再依赖 `--verbose`、`Clicks=1` 也校验手势数，并对 `rearm-count`、`late-dim-after-show`、`landing-rescue-stuck` 与新 summary 字段做断言；真机验收需按审查矩阵逐项执行。

## v0.9.52

这一版不新增功能，只修可靠性：一个会抛异常的取值区间、一个把点击交错的时机、一处会还原错窗口的配对。

### 修复：交接期点击被交回系统

还原飞行结束、副本仍在揭示窗口的那段时间里，按任务栏图标的点击原本 `return false`，也就是交给 Explorer。但这次还原的点击是我们吞掉的，Explorer 的任务栏按钮仍然认为窗口是最小化——它执行「还原」是空操作，或者把刚出现的窗口又收起来（实测 33 次落在该分支：18 次无效果，15 次窗口出现约 24ms 后消失）。

现在该分支接管点击：落地被取消（`rec.Minimized` 会让 `LandRestoreVisual` / `RevealWhenStable` 丢弃副本），窗口保持最小化。偶数次点击回到原状这一条不再从这里被破坏。

### 修复：还原时长 80–149ms 会抛异常并撤掉全部压暗

`BudgetedDuration` 原本写成 `Math.Clamp(min(planned, budget), 150, planned)`。当 `planned < 150`（滑杆下限是 80）时 `min > max`，`Math.Clamp` 抛 `ArgumentException`。异常发生在 `BeginOnHost` 回调里，即 UI 线程，全局处理器随后调用 `WindowDimmer.RestoreAllAsync()`——请求还原的那次点击蒸发，同时所有正在打开动画的窗口失去压暗，表现为闪一下。

- 夹取区间改为不会倒置的形式；
- `AppSettings.Load` 新增 `Sanitize`：时长、过冲、起始透明度、起始缩放统一夹到合法区间，手改配置与旧配置同样受益；
- 设置页「最小化 / 还原时长」下限由 80 改为 150，UI 不再提供一个会被引擎改写的值。

### 修复：分组任务栏按钮被当作单窗口

`"微信 - 2 个运行窗口"` 这类按钮代表一组窗口，但配对只做名称/AUMID 打分。只要其中一个窗口得分领先 0.05 以上就会配上，点击被吞下并直接还原该窗口——用户等的是系统的缩略图选择器。

现在解析按钮名中的计数：计数大于 1 的按钮不再绑定窗口身份（图标矩形仍然记录，最小化落点不受影响），点击交回系统。

### 修复：迟到的「陈旧点击」与更新的飞行互殴

`FinishStaleSwallow` 的 watcher 闭包只校验代数，不校验是否已有新飞行。若在 release 与闭包执行之间又起了一次飞行，闭包会用原生 `ShowWindow` 抢真窗口，同时清掉飞行仍需要的过渡抑制。

现在闭包先看 `rec.Animating`：有飞行在跑就按点击意图做反向（与飞行中点击同一套判断），不再发原生调用。

### 修复：打断时透明度被抬到 0.35

收起动画从 72% 处开始淡出，后段被打断时副本可能只有 0.18 的透明度。原实现 `Math.Clamp(adoptedOpacity, 0.35, 1.0)` 会把它一帧抬到 0.35，形成亮度跳变。现在按副本真实透明度继续，位置、速度、透明度三条通道都连续。

### 验证

- `dotnet build -c Release`：0 警告、0 错误。
- `--selftest`：197 项通过（覆盖曲线、几何、设置夹取、文件、过滤）。
- 交接期点击与分组按钮属于任务栏交互，自检无法覆盖；复核请逐次运行 `scripts/restore-e2e.ps1 -Clicks 5 -GapMs 500` 等单值参数（脚本参数为 int）。

## v0.9.51

### 还原时序：飞行时长由点击间隔决定

一次还原的完整交接期是：起飞（约 70ms）+ 飞行 + 目标应用映射首帧（Electron 实测 107–183ms）+ 定格（48ms）。使用默认飞行时长时合计 588–664ms，因此当用户以 ≤500ms 的节奏连点任务栏图标时，下一次点击必然落在交接期内，无法被独立响应。

- 单次点击预算 260ms；连点按 `点击间隔 − 300ms` 收缩（下限 150ms）——**该机制已在未发布版本中删除**，飞行时长改为直接使用设置值。
- 历史限制（v0.9.51）：还原飞行因此被限制在 ≤260ms，设置中的「还原时长」高于 260 时不再生效。

### 修复

- **还原动画可能飞向最小化哨兵矩形**（`-32000,-32000 314x50`）。最小化窗口对 `GetWindowRect` / `DWMWA_EXTENDED_FRAME_BOUNDS` 一律返回该值，而尺寸检查会放行，导致下一次还原的目标离屏 32000px，表现为「没有动画、窗口凭空出现」。新增 `IsOnScreen` 判定，并在记录可见矩形时跳过最小化状态。
- **过渡抑制未记账**：中断式最小化路径写入了 `DWMWA_TRANSITIONS_FORCEDISABLED` 却未登记，导致该窗口后续的还原没有过渡动画。该属性只写不可读，必须由调用方记账。
- **设置页曲线按钮换行不均衡**：贪心填充在宽窗口下把 7 个曲线按钮排成 6 + 1，最后一行只剩一个。改为按宽度均衡分成两行。
- **设置页预览曲线错位**：路径缓存的键只包含尺寸、不包含位置；窗口最大化后预览卡尺寸不变、仅位置改变，于是复用了旧坐标的路径，曲线画在卡片原来的位置上。

### 验证手段

- 内置自检 `--selftest`（197 项，纯函数与时序常量断言）。
- `scripts/restore-e2e.ps1`、`minimize-e2e.ps1`、`drag-e2e.ps1`：真实窗口的端到端回归。
- `scripts/duo-matrix.ps1`：双窗口交替点击压测，逐次采样两个窗口的状态翻转。

## 设计约束（不随版本变化）

- 不向其它进程注入代码，不修改系统动画开关。
- 无法确定目标几何时不做动画，交回系统原生行为，而不是猜一个位置。
- 接管一个窗口的点击时，必须同时接管它的全部后续手势，不允许两个执行者同时驱动同一个窗口。
