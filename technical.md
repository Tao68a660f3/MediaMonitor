# MediaMonitor 技术实现说明

> 本文收录 **代码层面 / 硬件对接层面** 的技术细节：模块分层与关键实现、配置分发链路、全链路延迟测试的算法与统计口径、Python mock 模拟器、STM32 端 `0xAF` 实现，以及延迟测试排障表。
>
> **分工**：[readme.md](readme.md) = 怎么用（核心特性、协议表、配置入口生效时机、快速开始）；**本文 = 怎么实现、怎么对接、怎么排障**。

---

## 1. 项目架构与关键模块

* **Transport 层**：抽象 `IMediaTransport` 接口，解耦业务逻辑与底层物理链路（Serial/UDP）。
* **上行指令处理**：`Services/BackControlService.cs` 解析 `0xAB` 帧（自持接收缓冲：搜 `0xAB` 头 + Len 越界防御 + XOR 校验），再交 `Tools/MediaKeyInvoker.cs` 执行系统媒体键。
* **同步核心**：`Core/PackageMaster.cs` 统筹状态抓取与发包频率控制。
* **配置**：`Services/ConfigService.cs` 逐项容错地读写 `config.json`，启动时注入各消费者；静默项的生效时机见 readme「⚙️ 配置项生效时机」。
* **UI 辅助**：`UI/LatencyTestController.cs`（测延迟交互）、`UI/WindowPlacement.cs`（窗口布局持久化：关闭时写入、启动时校验后应用）。

### 1.1 发送通道：`Send`（入队节流）vs `SendImmediate`（直发）

`TransportManager` 自身实现 `IMediaTransport`，对外统一封装"当前挂载的引擎"（串口 / UDP），业务层只跟它打交道：

| 方法 | 行为 | 用途 |
| :--- | :--- | :--- |
| `Send(byte[])` | 入 `BlockingCollection` 队列后立即返回；常驻后台线程 `SenderLoop` 按 `SendIntervalMs`（默认 `10`，0~200 可调）节流后真实发送 | 常规业务包（`0x10` / `0x11` / `0x12`~`0x15`） |
| `SendImmediate(byte[])` | **不入队**，直连引擎 `Send()` | 探测帧（`0x1F`）等对排队偏置敏感的场景 |

* 切换传输引擎（`SetTransport`）时会**清空积压队列**，避免旧链路的数据发到新链路；
* `ApplyConfig()` 只做引用赋值（原子），发送循环只会读到"旧配置"或"新配置"，不会读到半份配置。

### 1.2 SmtcService：会话管理、进度外推与"残留信息"清理

* **会话同步（事件 + 去抖 + 对账）**：`SessionsChanged` 只置脏，250ms 去抖后 `ReconcileSessions()` 重新 `GetSessions()` 并与上次快照 diff；UI 定时器每秒再调一次对账兜底。只有快照真的变化才触发 `SessionsListChanged`，`GetSessions()` 返回缓存快照（UI 不再直接跨进程查询）。这样即使事件回调时刻的快照还没反映增删，也会在下一轮自动纠正，解决“关闭播放器后偶尔残留 / 新开播放器偶尔不显示”。
* **媒体事件排序（`MediaUpdateGate`）**：每次读取先确认 `sender == _currentSession` 再取号；只有“真正应用”的事件才推进已应用水位，切歌过渡期的空 Title 事件、旧会话的在途回调都不推进。封面等旁支结果只接受与当前水位相同的事件；切会话/会话消失时 `InvalidateAll()` 让全部在途读取失效。**不能用“最后发出的序号”作判据**——空事件/旧会话事件会把同曲目有效读取作废（表现：切歌后标题不更新、封面长期 `NOT_READY`）。
* **曲目身份判定（`TrackChangeDetector`）**：只用两个信号——① `Title/Artist/Album` 变化 → `Metadata`；② 标签相同、两边时长都有效且差 ≥1s → `Duration`。`0 → 有效` 是时长补全、`有效 → 0` 是本次没读到，都只更新内部值、不通知。不使用时间窗口 / 位置回绕 / 播放状态过渡去猜“加载完成”；同标签、同时长、不同文件（FLAC/MP3 副本）在 SMTC 层没有可判据，明确不判。上层按 kind 响应：只有 `Metadata` 才重扫歌词目录；`Duration` 不重扫但仍 `Invalidate` + 0x10/0x11（Legacy 滚动缓冲区）或 MEDIA + TIMELINE（新协议）。切会话/用户选中空会话时 `Reset()`。
* **空会话 / 无媒体**：用户主动选中没有标题的会话时**立即**清空元数据与封面并触发 `MediaCleared`；运行期收到空 Title 事件**不清场**（保留最后有效状态），真正的清场只由“会话从 `GetSessions()` 消失”驱动（播放器退出/关闭）。这样切歌过渡的“设置新元数据 → 清空 → 重新设置”不会被拆成两次 `Metadata`。`MediaCleared` 只在上层确实持有媒体时触发一次。
* **封面填充方式（`ArtworkFit`）**：新协议只在 `config.new.json` 里配（**UI 无入口**，关程序改文件再启动才生效）。`Fill` 等比填满+居中裁剪（默认，历史行为）、`Fit` 等比适应+居中留边、`Stretch` 直接拉伸。三种模式的输出尺寸**永远严格等于对端请求的 W×H**；留边颜色跟格式走——PNG 是唯一带 alpha 的格式，留边**透明**；JPEG / RGB565 没有 alpha，留边是**不透明黑**（显式写入，不依赖编码器丢 alpha 的行为）。实现只在 `Tools/ArtworkProcessor`，封面预览窗口也按同一配置出图，保证"预览=实发"。手写成未知枚举值时 `ConfigService` 只回退该项到 `Fill`。
* **切会话**：`SelectSession()` 先解绑旧会话的事件（`MediaPropertiesChanged` / `PlaybackInfoChanged`）并让在途读取失效，再绑定新会话，然后**在线程池上**立即读取一次属性（不捕获 WPF 同步上下文，避免歌词目录扫描/封面解码卡 UI）。同 AUMID 的**会话对象重建**（播放器切歌常见）走平滑迁移：保留标题/歌词/封面，等属性事件再判是否换曲，不触发 `MediaCleared`。注意新会话的 timeline 会从 0 附近重新上报，`GetCurrentProgress()` 因此可能短暂回退——Legacy 侧表现为一次 cIdx 回退 → `isJump` 整屏重发，属播放器行为，不是换曲误判。
* **进度外推（事件缓存）**：Playing 状态下按 `timeline.LastUpdatedTime + PlaybackRate` 持续外推（Chrome 等不频繁刷新 Timeline 的播放器也能得到连续进度）；进入 Playing 的瞬间用 `_resumeBasePosition/_resumeBaseTime` 作锚点，消除“暂停→恢复”时把整段暂停时长虚增进首个同步包的问题。时长取 `EndTime - StartTime`，仅在时长已知（>0）时才把位置钳位到 `EndTime`，直播/网页源 `EndTime=0` 时不会把进度钉在 0。**进度数据改为事件缓存**：Timeline/Playback 事件更新缓存，`GetCurrentProgress` 只做内存外推；超过 1 秒没有任何事件时兜底刷新一次（约 2 次 COM/秒），不再由 10ms/100ms 循环反复查 SMTC。
* **残留清理（重要）**：若当前会话已不在最新会话快照中（播放器退出 / 会话被关闭），`ReconcileSessions()` 会执行解绑 → 重置播放状态与锚点 → **清空 `CurrentTitle` / `CurrentArtist` / `CurrentAlbum`** → 触发 `MediaCleared`。不清场的话，三个缓存字段会一直保留上一首的值，界面与托盘会“假装还在播放”，而 `GetCurrentProgress()` 其实已经返回 `null`。
* **封面状态（`ThumbnailState`）**：换曲时**同步** `Reset()`（`ready=false` / `data=null` / 摘要=null），新曲目读取完成前资源层只回 `ACK(NOT_READY)`；读取结果在锁内校验 `sender/事件水位` 后原子写入。`TryGetThumbnailForCurrentTrack()` 是唯一判据：`false` = 还没读，`true + null` = 确实无封面（§11 空资源），`true + bytes` = 正常资源。**读取失败 ≠ 没有封面**：`OpenReadAsync` 抛异常时做 2 次短重试，仍失败就保持 not-ready（不谎报“本曲无封面”）；只有 `reference == null` / 流为空才写 `ready + null`。
* **上层约定**：`PackageMaster` 订阅 `MediaCleared` 后**只清上位机侧状态**（复位统计量 → `LyricService.LoadAndParse("", "", "")` 发布空歌词 → `Invalidate()` 清账本 → 主动触发一次 `LyricChanged(-1, 空行)` 清掉界面预览），**不向硬件下发任何清场/停止包**，硬件保留最后一帧画面。
* **清屏/复位走既有通路**：新协议 `NewProtocolStack.OnMediaCleared` 会 `AbortCurrent` + 发空元数据（三字段全 0）请硬件复位；Legacy 仍是“无歌曲状态下重新点一次「开始连接」补发空元数据” —— 见 readme 协议说明里的注记。
* **媒体源下拉框**：`ItemsSource` 只绑定一次（`ObservableCollection<SessionListEntry>`），之后按会话身份原地增删/改状态文本，保留用户选择；只有“原本没有选择”时才自动选第一个，绝不因为别的会话出现/消失而改媒体源。`HideClosedSessions`（默认 true，两份配置同步写）控制是否隐藏 `PlaybackStatus=Closed` 的会话，**当前选中的会话永远保留**；暂停/停止不会被隐藏。
* **媒体源选择记录（用户 vs 程序）**：稳定 key = `AUMID[#n]`，会话对象重建只更新 `SessionListEntry.Session`，不触发 `SelectionChanged`。`_userSelectedSessionKey` 只记录用户亲手选择，`_internalSelectedSessionKey` 记录程序恢复/自动选择；刷新时优先用户 key，其次内部 key，用户 key 对应的会话重新出现会自动选回。
* **会话重建迁移 + 原子发布闸门**：同 AUMID 的新会话视为“同一媒体源重建”，`ReconcileSessions` 平滑迁移（解绑旧、绑定新、保留旧标题/封面，不触发 `MediaCleared`）；媒体属性读取/应用期间 `MediaUpdatePending=true`，`PackageMaster` 暂停发送，并在 `CurrentSession` 变化的第一帧重置 Seek 基线与账本，保证顺序是 `MEDIA → SYNC → 新歌词`，不会先发 Seek 包或旧账本差分帧。

### 1.3 歌词：LyricService（快照）+ LyricMatcher（元数据匹配）+ LyricParser（格式插件）

* **分层**：`Services/LyricService.cs` 只做编排（校验元数据 → 找候选 → 解析 → 原子发布）；
  `Services/Lyrics/LyricMatcher.cs` 按 Title/Artist/Album 评分；
  `Services/Lyrics/LyricParsers.cs` 是解析器注册表 + LRC 实现。
  **LRC 只是插件之一**：接 KRC/QRC/SRT 时实现 `ILyricParser` 并
  `LyricParserRegistry.Shared.Register(...)` 即可，匹配器与 `LyricService` 一行不用改。
* **不可变快照**：解析期间只在局部 `newLines` 上构建，完成后由 `PublishLyrics()` 一次性替换 `Lines` 引用并 `Generation++`。读取方（10ms 帧循环）每帧捕获一次引用，整帧基于同一实例 —— 读方无需加锁，也绝不会读到"新旧混杂"的半成品。
* **搜索不再依赖文件名 pattern**（`FileNamePatterns` 已删除）：
  1. 规范化：剥掉元数据/文件名尾部混入的音频扩展名（`Song.mp3` → `Song`）、去前导音轨号（`01.` / `[01]`）、剥括号得主干（括号内容仍参与歌手判断）、NFKC 全角→半角、小写、标点折叠；
  2. **标题是唯一硬条件**：精确 60 / 连续包含 55~50 / token 全出现 45~40 / 相似度 30~22；没有标题信号的文件直接淘汰；标题主干之外的限定词（如 `Song (Live)` 里的 `live`）命中 +4、缺失 −4，保证元数据明确是 Live 时优先选 Live 版；
  3. 歌手：文件名或目录命中歌手变体 +25；专辑：专辑目录 +20、文件名命中 +15、目录+文件名 +5、路径上下文 +8；同一桶内同名完整值重复出现按 1、1/2、1/4… 几何衰减（封顶 +base），标题作为硬锚点不做重复奖励；
  4. **没有歌词词表**：文件名里没被 Title/Artist/Album 解释的 token（`live`、`320k`、`feat`…）每个 −2（最多 −10）。录音室版因此会以 2 分之差压过 Live 版；如果目录里只有 Live 版，它仍是标题命中，照常加载；
  5. 歌手/专辑匹配不到**只影响排序，不淘汰** —— 标题命中即可回退加载；
  6. 模糊匹配只在没有任何精确/包含候选时启用；候选按分数从高到低逐个解析，某个文件解析出 0 行会自动落到下一个，全部失败才占位。
* **专辑的作用**：`LyricFolder/歌手/专辑/标题.lrc` 这类结构由"专辑目录 +20 / 路径 +8"利用；SMTC 专辑为空时该维度直接跳过，不影响召回。
* **格式插件**：`ILyricParser.Parse` 返回统一的 `LyricParseResult`（行列表 + 格式自带偏移 + 格式名）；匹配器的扫描扩展名来自 `LyricParserRegistry.Extensions`，加格式不用改扫描逻辑；`LyricService.CurrentParserName` 记录实际使用的格式，新协议日志会以 `[LRC]` / `[KRC]` 标出。
* **时间戳与多行标签**：`LrcLyricParser` 先把整份文件预处理成**毫秒数值**（`mm:ss` / `mm:ss.ff` / `mm:ss.fff`，分钟允许 **> 59**，如 `62:15.00` → 1:02:15；解析与区域设置无关，不再用 `TimeSpan.TryParse` 拼 `00:mm:ss`）；一行多个**方括号**行时间标签（`[00:21.10][00:45.10]副歌`）按“同一句在多个时间重复”展开成多条同内容行。增强型 LRC 的逐字标签是**尖括号** `<mm:ss.xx>`，即使紧贴行标签也不会被当成第二个行时间标签。
* **`[offset:N]` 头标签**：现在属于 `LrcLyricParser` 内部实现，语义不变 —— `ParseHeaderOffset()` 只扫描到**首个带时间戳的行之前**，取出的**原值**存入 `CurrentOffsetMs`，实际平移量为 `-offset`：
  * `N < 0` → 歌词偏快（唱早了）→ 整行**延后** `|N|`；
  * `N > 0` → 歌词偏慢（唱晚了）→ 整行**提前** `N`。
  即 `新时间 = 标签时间 - offset`（例：`[offset:-2800]` + `[00:00.20]` → `00:03.00`）。
* **平移细节**：`ApplyOffset()` 在排序前对每行（含行内逐字）整体平移；逐字与整行共用同一 delta，保证 `w.Time - line.Time` 的相对节奏不变；若某行会被推到 0ms 之前，则只把**该行**收敛到 0ms 起（否则 `(uint)` 强转会变成约 42.9 亿 ms 污染硬件）。运算全程用 `long` 的 Tick 整数，避免 `-offset` 在 int 域溢出。逐字时间另外钳到**本行起点**：源文件里个别词早于行首属于异常轴，平移后不会算出负值（下游 `0x14` 的逐字偏移是 `ushort`/`uint`，负时间会被截断成巨大值）。
* **编码**：`LyricTextFile` 先认 BOM（UTF-8/UTF-16），再严格 UTF-8，失败回退 GB18030（App 启动时已注册 CodePages provider），最后才用 UTF-8 替换字符兜底 —— 老 GBK 歌词不会整片乱码。
* **翻译行配对**依赖**平移前**的时间戳：只有与**紧邻上一行**的行时间标签**完全相同**（毫秒数值相等，不是字符串比较；`[00:10.00]` 与 `[00:10.000]` 视为同一时间）、且本行**不带逐字标签**的纯文本行才作为外挂译文；平移因此必须发生在解析之后（LRC 解析器内部）。
* **每行只支持一个译文**：模型只有一个 `Translation` 槽；同一时间戳上多于一个译文行（一原文多译文等多语言写法）**不在支持范围，第二行起直接丢弃**，同时间戳的空占位行同样丢弃。多时间标签的原文与译文按整组时间标签配对，展开后每处重复共用同一个译文；最后用**稳定排序**保证同时间戳的并列行保持文件顺序。
* **占位歌词**：`LoadAndParse()` 的收尾统一走 `PublishLyricsOrPlaceholder()` —— 一行都没解析出来（没搜到文件 / 歌词目录不可用 / 文件里没有可解析的时间戳）且能拼出歌曲信息时，发布 **1 行** `Time = 0ms`、`Content = "歌名 - 歌手"` 的占位歌词（`IsPlaceholder = true`、`CurrentLyricPath = null`）。终点时间不写死：它就是末行，由 `GetEndTime()` 返回**曲目总时长**，因此 0ms 显示到曲尾。
* **空属性**（`LoadAndParse("", "", "")`，会话消失时调用）走闸门 1 → 发布空歌词，**不**产生占位行。
* **诊断**：`LyricService.LastMatch` 记录本次命中的文件/分数/原因（`title=…, artist=hit, album=dir, extras=…`），新协议日志会打印它；仅用于排查，不参与发送逻辑。

### 1.4 PackageMaster：10ms 帧循环与"账本门控"

* **帧循环**（`_frameInterval = 10ms`）：取 SMTC 进度 → `UpdateStatistics()` → 原子捕获 `Lines` 快照 → `cIdx = FindLastIndex(Time <= position)` → 触发 `LyricChanged` → 按 `SyncIntervalMs`（或 Seek / 切歌）发 `0x11` → `HandleOutput()` 发歌词行。
* **账本门控（差分增量）**：视野槽位 `targetSlots` 与已发账本 `_syncedSlots` 求差集，只发新槽位；`Invalidate()` 清账本并把 `_lastProcessedCIdx` 置 `-2` 强制下一帧整屏重发；歌词代际号 `Generation` 变化（切歌/换歌）同样失效账本。
* **`0x15` 的结束时间是账本门控的**：`GetEndTime()` 中间行取下一行开始时间，末行取曲目总时长（不合理时兜底 `+5s`）。因此 `UpdateStatistics()` 只在「**最后一行普通歌词(0x15) 已经在账本里** 且总时长变化 ≥1s」时 `Invalidate()` 整屏重发（屏幕是滚动窗口，改内容必须重发）；中间行/0x14/0x13 不依赖总时长，全屏逐字时不会重发。
* **发送路径**：业务包走 `TransportManager.Send()`（入队 + 节流），探测帧走 `SendImmediate()`（直发）。

---

## 2. 配置分发链路与逐项容错

配置只有一个来源、一个分发点：

```text
config.json --(启动 Load，逐项容错)--> ConfigSvc.Current --(启动注入一次)--> TransportMgr / Master / Lyrics / LatencyTestController
                                                          --(界面保存时再注入)--> 同上
```

`ConfigService.Load()` 与"整体反序列化 + 一个 catch 全丢"的区别：

1. 先构建默认配置，再用 `JsonDocument` **逐项**覆盖；
2. 某一项类型/格式非法（如 `"LineLimit": "abc"`、`"TargetSerialMaster": "0xZZ"`）时**只回退该项到默认值**并在控制台说明原因，其余项全部保留；
3. `config.json` 里出现未知键（改名/废弃项）只提示并忽略；
4. 只有 JSON 结构本身损坏（括号不闭合等）才会整体回退默认配置。

> `Save()` 是**整体写回**，这也是 readme「两条使用铁律」里"运行中不要手改 `config.json`"的代码层原因：任意一次界面操作都会把内存配置覆盖写盘。

---

## 3. 全链路延迟测试：算法与实现

> 功能入口、使用步骤与可调项见 [readme.md](readme.md) 的「📶 全链路 UDP/UART 延迟测试」；本节说明算法、精度与统计口径。

### 3.1 RTT 双向测距 + 处理耗时扣除

上位机按固定间隔下发 `0x1F` Ping（携带毫秒时间戳 `T1`），硬件**原样回传 `T1`** 并附上自己"从 DMA 接收中断打点 → 主循环组包完成"的微秒耗时 `proc_us`：

```text
RTT      = T2_Recv - T1_Send
OneWay   = (RTT - proc_us / 1000.0) / 2
```

| 处理 | 作用 |
| :--- | :--- |
| 减去 `proc_us` | 剔除 STM32 主循环排队/组包耗时，只留链路与协议本身的耗时 |
| 除以 2 | 单向 ≈ 往返的一半，同时消除两端晶振不同步与上下行不对称 |

> **精度说明**：协议里的 `T1` 仍是 `uint32` 毫秒（硬件零改动），但上位机用 `Stopwatch` 单调时钟打点，并维护 `T1 → 精确发送时刻` 映射把 RTT 还原到微秒级，
> 从而避开 `Environment.TickCount64` 在 Windows 上约 **15.6ms** 的量化误差（实测 RTT 抖动只有 0.1ms 级）。

### 3.2 统计口径（滑动窗口 30 样本，默认 100ms/包）

| 指标 | 定义 | 用途 |
| :--- | :--- | :--- |
| **Base 固化延迟** | 窗口内**最小值** `min(L)` | 物理极速链路，可作为 `D_base` |
| **Avg 平均延迟** | 窗口内均值 | 观察典型表现 |
| **Jitter 网络抖动** | 窗口内样本偏离基线(Base)的平均偏差 `mean(\|L_i - Base\|)` | 判断链路稳定性 |

- 集满 30 个样本（约 3 秒）自动结束；测量中再点一次按钮可**中途停止并按当前窗口结算**。
- **两段式无回包保护**（都不会误伤"链路慢"的正常情况）：
  - **等待告警**：连续 `LatencyWarnMs`（默认 **3s**）没有任何回包 → 只在日志里提醒"仍在等待…"，**不停止**；
  - **停止超时**：连续 `LatencyTimeoutMs`（默认 **10s**）一个包都没收到 → 才结束并提示排查方向；
  - **单次时长上限**：`max(30s, 超时×3)`，防止"回包很慢但一直有"时窗口迟迟填不满（到点按已采集样本结算）。

> 首包慢的典型来源：ESP32 刚从 Wi-Fi modem-sleep 唤醒 / 首次 ARP 解析 / STM32 主循环正忙（`proc_us` 偏大）/ 串口 TX 排队。这些场景下 3 秒确实会误判，所以停止阈值默认放宽到 10 秒。

### 3.3 为什么探测帧走 `SendImmediate`

> 发帧走 `TransportManager.SendImmediate`（直发）而非 `Send`：后者会进节流队列被 `SendIntervalMs` 拖慢（播放中歌词包排队会带来 10~20ms 偏置），
> 也会把 `0x1F` 当"未知指令"高频写日志刷屏（触发日志框自动清空）。

---

## 4. 延迟测试 C# 接入示例（传输无关）

核心类 `Services/ProtocolLatencyTester.cs` 不持有任何 socket，只依赖"发帧委托 + 喂原始字节"两个注入点，换成 BLE 等新链路同样即插即用；完整按钮交互封装在 `UI/LatencyTestController.cs`。

```csharp
var tester = new ProtocolLatencyTester(frame => App.TransportMgr.SendImmediate(frame))
{
    PingIntervalMs = 100,      // 发包间隔
    ReplyTimeoutMs = 3000,     // 无回包超时
    TargetSerialMaster = 0x01  // 0x1F Ping 的目标设备 ID（来自 config.json）
};

tester.LogMessage   += msg => App.LogSvc?.LogInfo(msg, Brushes.DeepSkyBlue);
tester.StatsUpdated += s   => Console.WriteLine($"测量中 {s.SampleCount}/{tester.WindowSize}");
tester.Completed    += s   => Console.WriteLine($"Base={s.BaseMs:F2}ms Avg={s.AvgMs:F2}ms Jitter={s.JitterMs:F2}ms");

// 底层收到的原始字节喂进来：UDP 是整包、串口是任意切片，内部自行按 0xAB 搜头 + XOR 校验分帧
App.TransportMgr.OnRawDataReceived += tester.FeedRawData;

tester.Start(windowSize: 30);
```

---

## 5. 无硬件调试：Python mock 模拟器

> 脚本位置：`MediaMonitor_App/A_tools/mock_esp32_stm32.py`（readme 只给最常用的一条启动命令，完整开关见下）。

它用标准库模拟 ESP32 + STM32 的整条回包链路（随机 `proc_us` 500~2000us、链路时延 2~10ms），仅需 `socket / struct / time / random / argparse`，无需 pip 安装：

```bash
cd MediaMonitor_App\A_tools

# 【同机调试推荐】监听 127.0.0.1:8080，上位机「远程 IP」填 127.0.0.1、端口 8080
python mock_esp32_stm32.py --ip 127.0.0.1 --port 8080

# 默认监听 0.0.0.0:8080（给"脚本在另一台机器/板子"的场景用；0.0.0.0 只是监听地址，别填进上位机的远程 IP）
python mock_esp32_stm32.py

# 与你的 RemotePort 对齐
python mock_esp32_stm32.py --port 5555

# 固定耗时便于校验公式：proc=1ms、链路往返=4ms → 期望单向 = 2.0ms
python mock_esp32_stm32.py --port 5555 --proc-min 1000 --proc-max 1000 --link-min 4 --link-max 4

# 其它开关：--loss 0.3 模拟 30% 丢包（验证超时保护）、--quiet 不逐帧打印
```

输出示例：

```text
[忽略] 非法/非 Ping 帧 17B: AA 10 00 0D 03 E5 8D 95 E6 9C 88 ...   ← 正常！上位机还会发 0x10/0x11/0x15 等常规帧，mock 只认 0x1F
[0001] <- Ping(T1=12543ms)  回 Pong: Dev=0x01 proc=1312us link=5.31ms -> 192.168.1.20:52341   (累计 1)
```

> 看到 `[忽略] 非法/非 Ping 帧` **不要慌**：那是上位机的常规同步帧（`0x10` 元数据、`0x11` 进度、`0x15` 歌词…），mock 按设计忽略了它们（打印按秒节流，不会淹掉 Ping 行）。
> 真正要看的是有没有 `<- Ping` 行：**有**说明 `0x1F` 已送达；**没有**说明上位机压根没发出来或没送到（见下方排障表）。

> **模拟器的时延是准的**：脚本用 `precise_sleep()`（自旋补偿）而不是裸 `time.sleep()`。Windows 上 `time.sleep` 粒度约 **15.6ms**，
> 直接 sleep 会把"声明 0.5~2ms 的 `proc_us`"实际睡成 8~15.6ms，而 `proc_us` 是按声明值扣除的 → 测得的延迟会**虚高好几倍**；
> 同时 `serve_ping()` 在**独立线程**里模拟 proc+链路时延，收包循环永不阻塞（否则业务流量突发会挤爆接收缓冲 → 丢包 + 积压）。

> **注意 IP 填写方向**：`0.0.0.0` 是脚本这边的**监听地址**，只能出现在脚本参数里；
> 上位机的「远程 IP」必须填 **`127.0.0.1`**（脚本与上位机同机）或**本机局域网 IP**（如 `192.168.214.189`，脚本/板子需要把回包送回本机时用），
> **绝对不能填 `0.0.0.0`** —— 那会让 `sendto` 报 `10049 在其上下文中，该请求的地址无效`（程序会在连接时直接拦下并说明原因）。
> 上位机的「远程端口」填脚本的 `--port`。

> 串口模式暂不提供模拟（`pyserial` 不是标准库）：请用真硬件，或用 **com0com** 等虚拟串口对 + 简单转发脚本。

---

## 6. STM32 端实现说明

```c
/* ---- 1. 使能 DWT 周期计数器（Cortex-M3/M4） ---- */
#define CPU_FREQ_HZ  72000000UL                         /* 按你的主频填 */

static void DWT_Init(void)
{
    CoreDebug->DEMCR |= CoreDebug_DEMCR_TRCENA_Msk;     /* 使能跟踪单元 */
    DWT->CYCCNT = 0;
    DWT->CTRL  |= DWT_CTRL_CYCCNTENA_Msk;               /* 开周期计数器 */
}

/* ---- 2. 串口 DMA + IDLE 中断：抓"帧收完"的时间戳 ---- */
static volatile uint32_t g_rx_cyccnt;                   /* 中断里只存周期数，开销极小 */

void USART1_IRQHandler(void)
{
    if (USART1->SR & USART_SR_IDLE)                     /* 一帧收完（总线空闲） */
    {
        (void)USART1->DR;                               /* 读 DR 清 IDLE 标志 */
        g_rx_cyccnt = DWT->CYCCNT;                      /* ← 延迟测试的关键时间戳 t_rx */
        /* ... 你原有的 DMA 收包处理 / 置标志位 ... */
    }
}

/* ---- 3. 主循环组包：算 proc_us 并回 0xAF ---- */
void HandleLatencyPing(uint8_t target_id, uint32_t t1_ms)
{
    if (target_id != 0x01) return;                      /* 主从过滤：非主设备静默丢弃 */

    uint32_t t_tx_cyc = DWT->CYCCNT;                    /* 组包时刻 */
    uint32_t proc_us  = (uint32_t)((uint64_t)(t_tx_cyc - g_rx_cyccnt) * 1000000ULL / CPU_FREQ_HZ);

    uint8_t  frame[14];
    uint8_t *p = frame;
    *p++ = 0xAB; *p++ = 0xAF; *p++ = 0x00; *p++ = 0x09; /* 头 + 指令 + Len=9 */
    *p++ = 0x01;                                        /* Dev_ID */
    memcpy(p, &t1_ms, 4);   p += 4;                     /* C#_T1_ms 原样透传（小端） */
    memcpy(p, &proc_us, 4); p += 4;                     /* STM32_Proc_us（小端） */

    uint8_t check = 0;
    for (int i = 0; i < 13; i++) check ^= frame[i];     /* 全帧异或（不含校验位本身） */
    frame[13] = check;
    UART_Send(frame, sizeof(frame));                    /* 发回 ESP32 → UDP → PC */
}
```

**注意事项**

- `t_tx_cyc - g_rx_cyccnt` 用**无符号减法**：`DWT->CYCCNT` 回绕（72MHz 约 59.6s）时结果依然正确。
- `proc_us` 只统计"串口收完 → 组包完成"，**不要**把 UART 发送耗时算进去，否则会被上位机当成链路延迟扣掉。
- 主频会变的场景（低功耗/超频）请改用固定 1MHz 的定时器计数替代 DWT 周期数。
- `proc_us` 填 0 时上位机会打**告警**：结果仍可用，但会包含主循环排队耗时（数值偏大）。
- ESP32 侧只做透传时要**逐字节原样转发**，不要重打包、不要过滤 `0xAA/0xAB`，也不要拆分/合并 UDP 报文。
- 串口 115200bps 下一帧 10 字节约 0.87ms，本身就会进入测量值；想看纯 UDP 链路请切到 UDP 模式对比。

---

## 7. 延迟测试排障表

| 现象 | 原因 | 处理 |
| :--- | :--- | :--- |
| 日志 `10049 在其上下文中，该请求的地址无效` | 「远程 IP」填了 `0.0.0.0`（监听地址不能当发送目标） | 填 `127.0.0.1`（同机）或对端局域网 IP |
| 日志 `10054 ... 端口不可达` / 对端只零星收到几帧后**彻底没反应** | 对端（mock/ESP32）当时没在运行，UDP 收到 ICMP 端口不可达；**旧版本会因此把 UDP 链路"哑死"** | 本版本已修复：10054 不再关闭链路，会持续重试并为后续发包正常工作；只需启动对端即可，必要时重连一次 |
| 按钮 3 秒后回到「测延迟」，日志 `未收到 0xAF 回包` | 对端在跑但不认 `0x1F`：Target_ID 不是 `0x01`、ESP32 没逐字节透传、防火墙拦截 | 对照 `0x1F/0xAF` 帧格式核对；先用 mock 脚本自检 |
| 日志 `已等待 3000ms 仍无 0xAF 回包…继续等待到 10000ms` | 对端首包慢（ESP32 唤醒/ARP/主循环忙）或确实没在跑 | 属**提醒不停止**；若确认对端有问题可直接再点一次按钮手动停止，或调大 `LatencyTimeoutMs` |
| 日志 `已达单次测试时长上限 xxx ms，按已采集样本结算` | 回包很慢但一直有，窗口迟迟填不满 | 正常兜底；想更久可调大 `LatencyTimeoutMs`（上限随之×3） |
| 日志 `链路已断开（本机 UDP 客户端已被关闭）` | 本机 UDP socket 已失效 | 重新点击「开始连接」 |
| 日志 `UDP 未连接或链路已断开，数据被丢弃` | 未连接就发包，或链路中途断开 | 重新点击「开始连接」 |
| mock 一直刷 `[忽略] 非法/非 Ping 帧` | 那都是上位机的 `0x10/0x11/0x15` 常规帧 | 正常现象（打印已按秒节流），看有没有 `<- Ping` 行即可 |
| 测得延迟比预期**大好几倍**、mock 一行行 `<- Ping` 很少 | 旧版 mock 的两个缺陷：`time.sleep` 粒度 15.6ms 让 `proc_us` 实际睡成 8~15.6ms；单线程阻塞收包被业务流量挤爆缓冲 | 已修复（`precise_sleep` + 独立线程回包 + 1MB 接收缓冲）；另建议**测延迟时不要同时播放音乐**，或临时把 `SendIntervalMs` 调大到 30~50ms |

---

## 8. 实现笔记

* **UI 刷新不依赖数据绑定**：主窗口通过 `Master.LyricChanged`、`TransportMgr.OnTransportError` 等事件（`RaiseEvent`）主动刷新控件，非绑定模式下同样能正确响应。
* **上行回控**：`0xAB` 帧由 `Services/BackControlService.cs` 解析（自持接收缓冲；`Len` 误码成巨大值时丢头重搜 `0xAB`，避免解析永久卡死），再交 `Tools/MediaKeyInvoker.cs`（内部队列）触发系统媒体键。
* **收包分帧**：`ProtocolLatencyTester.FeedRawData()` 内部按 `0xAB` 搜头 + XOR 校验自行分帧，UDP 整包与串口任意切片都能直接喂入。
* **文本编码**：`PackageBuilder.UpdateEncoding()` 是全局静态开关，UTF-8 / GB2312 影响所有文本包（`0x10`、`0x12`~`0x16`）。
* **`0x15` 是普通行的默认下行包**（带结束时间）；`0x12` 仅为兼容保留、当前代码路径不再启用。

---

## 9. 新协议 V1.2（`5A A5`）与「协议模式」双轨

规范与落地计划在另一个仓库：`RLCCProject/Q_Series/Protocol/protocolDesign_1.2.md`（规范）、`protocolImplementation.md`（实施计划）。

### 9.1 分层与依赖方向（Legacy 零侵入）

```
UI/ProtocolStackView.cs  ← 主窗口只认这个接口（当前模式 → 一份实现）
        ├── LegacyStackView → TransportManager / PackageMaster / LatencyTestController（原封不动）
        └── NewStackView    → Protocol/New/Service/NewProtocolStack（装配下面这些）
                                 ├── Transport: TcpTransport / ComTransport（包一层 SerialService）
                                 ├── Codec:     NpEncoder / NpStreamParser / CRC
                                 ├── Session:   SessionManager + NewSendScheduler
                                 └── Service:   MediaPublisher / TimelinePump / ControlReceiver
                                                / ResourceSender / LatencyManager / (Smtc|Offset)TimelineSource
```

* 新协议**只用** `SmtcService`（歌名/进度/封面）与 `LyricService`（歌词解析）当数据源，不反向依赖 Legacy 逻辑；
* 唯一侵入点是 `App.xaml.cs`（组合根）与 `MainWindow`（面板/按钮），Legacy 协议文件一行未改。

### 9.2 配置双轨：`config.json` / `config.new.json`

* `Services/ConfigService.cs` 泛型化为 `ConfigService<T>`，`ConfigService`（非泛型）作为 `ConfigService<PackageConfig>` 的子类保留 —— **Legacy 侧用法与默认值完全不变**；
* 新模式用 `ConfigService<NewProtocolConfig>("config.new.json")`，公共项（歌词目录、`WindowBounds`）**各自留一份**；
* 读写规则只有一条：**从"当前模式的配置文件"读，写回同一个文件**（实测：New 模式下跑一整天，`config.json` 一个字节都没动）；
* **数值项的合法范围只有一份**：`Core/ConfigLimits.cs`（`IntRange`）。界面输入（`LostFocus` 安检）、落盘、运行期（协议层 / 传输层真正使用前）三处都调它钳位 —— 改范围只改这一处。漏掉"运行期"那一处就会出现"界面填得进去、config 也存下来了，但发出去的包还是旧值"；
* **同步偏移 `SyncCurrentOffsetMs` 允许负数**：正 = 提前发出，负 = 延后，范围 ±3000。输入框对 `TxtOffset` / `TxtSyncOffset` / `TxtNewSyncOffset` 放行负号（只能落在第 0 位，避免 `12-3` 这种残废输入）；
* **协议模式本身不落盘**（`App.Mode`，启动默认 New）——它是一选择，不是配置。

### 9.3 切模式 = 断开 → 换配置 → 重连

`ProtoMode_Changed` 的顺序是：断开当前栈 → 改 `App.Mode` → 对新栈 `ApplyConfig()` → 刷新面板显隐/专有按钮 → 若原本连着则用新模式重连。连接期间模式单选被禁用，避免"跑着换协议"。

### 9.4 三个必须知道的反直觉点（都踩过）

1. **会话状态是事件驱动的，不是轮询出来的**
   `SessionManager.OnFrame()` 在收到 HELLO / HELLO_ACK / SESSION_START / SESSION_END / ERROR 时才改状态并通知；`Tick()`（10ms）只负责**时间条件**（HELLO 重发、ACK 超时重传、握手判死）。
   最初 `Tick()` 末尾无条件 `RaiseStateChanged()`，上层把"心跳跑了一拍"误当成"刚进入 Active"，每秒重发上百帧 MEDIA/时间轴 —— 对端实测收到 ~50 帧/秒，把 500ms 节拍和接收方状态机一起冲垮。现在 `Tick()` 只在状态**真的变了**时才通知，且 `NewProtocolStack` 只对**状态跃迁**动作（双保险）。

2. **时间轴调度：判"跳变"的窗口是"上一拍"，不是"上一帧发出的时候"**
   时间轴线程每 10ms 醒一次，但真正决定发不发的是三个条件：播放态变了、位置"跳"了、或者到点了（`due`）。
   其中"跳"用 1500ms 作阈值 —— **这个数字只有在"相邻两拍之间"衡量才成立**：正常播放每 10ms 只走 10ms，
   4 倍速也才 40ms，能一次跳 1.5 秒的只可能是拖进度条 / 切歌 / 播放器重置。所以位置基线必须每拍推进一次
   （`_lastSamplePosMs`），它和 Legacy `PackageMaster._lastSeenPositionMs` 是同一个东西。

   > **踩过的坑**：早先拿这 1500ms 去比"距上一帧**发出**时的位置差"，而基线只在发帧时更新，
   > 于是窗口悄悄变成了 `intervalMs`。后果是**间隔一超过 1.5s 就每拍都判"跳了"**：
   > 配 3000ms → 实际每 1510ms 发一帧（配置失效、帧数翻倍），而且每帧都被记成 `Seek`、`Due` 恒为 0。
   > 现在判据窗口恒为 ~10ms，**配多大间隔就按多大间隔发**。

   **护栏只延后、不丢弃。** `MinGapMs = min(intervalMs, clamp(intervalMs/4, 20, 250))` 限制"最快多久一帧"，
   防止数据源抖动把 500ms 节拍打成 20ms 一帧。但被它拦下的即时帧不再丢掉，而是记在 `_forceNext` / `_seekPending`
   里，下一拍间隔一过就补发 —— 否则"切歌 / 暂停"这种即时帧可能被吞掉整个周期，硬件会继续拿上一首的总时长推进度条。
   这不会把抖动放大：播放态是跟"最后发出去的值"比，翻回去就不再成立；跳变用"相邻两拍"比，位置回到原处也不会留下欠账。

   外面套的 `min(intervalMs, …)` 是为了别让护栏比节拍还严（间隔配 20ms 时，50ms 的护栏会把每一拍都拦掉，只剩空转）。

   **偏移只加在"播放中且位置 > 0"的帧上。** 0ms 是硬件端的起点锚点，不能变成 `0 + 偏移`；暂停时透传真实进度，
   否则硬件位置会被钉在偏移量上、恢复播放时看到一次回跳。范围 ±3000（正 = 提前 / 负 = 延后），与 Legacy 一致。

   排障看这几个计数：`StatSentDue`（定时帧）/ `StatSentPlayingChange` / `StatSentSeek` / `StatImmediateTx`（事件补发）/
   `StatDeferredImmediate`（被护栏延后的次数）。**正常长连应以 `Due` 为主**；如果 `Seek` 占绝大多数，先查数据源是不是在抖。

3. **切歌时先发 MEDIA、再发 TIMELINE**
   调度器按优先级取帧（`Timeline = 2` 排在 `Media = 3` 前面），同一瞬间入队会把时间轴挤到元数据前面，
   对端就会拿着旧标题 / 旧歌词去渲染新曲目的进度。所以 `OnMediaUpdated` 先让 MEDIA 入队，再对时间轴
   `HoldFor(SendIntervalMs)` 等一个发送槽才补帧 —— 就是 Legacy 注释里"避免 0x11 抢在 0x10 前面"的同一件事。

### 9.5 V1.2 资源缓存协商（条件 REQUEST + `NOT_MODIFIED`）

* **协商**：HELLO/HELLO_ACK 的 `CAPS.RESOURCE_CACHE`（bit5）由两端各自声明；任一端没有该位 → 退回 V1.1 完整传输。
* **身份**：`SHA64 = SHA-256(完整资源字节) 的前 8 字节（大端）`；CRC32 **只做传输校验**，不参与“是否同一份资源”的判断。
* **REQUEST**：ESP32 在资源请求里带 `FLAGS u16` + `KNOWN_SHA64[8]`（歌词 10 B；封面 18 B），
  `FLAGS.bit0 = HAS_KNOWN_SHA64`。封面缓存键必须同时匹配 `FORMAT / WIDTH / HEIGHT / QUALITY`。
* **PC 响应**：`ResourceSender` 生成当前资源后计算 SHA64：
  * 有 `KNOWN_SHA64` 且与当前 SHA64 相同 → 回 **`ACK(NOT_MODIFIED)`（0x06）**，**不进入 BEGIN/DATA/END**；
  * 空资源也计算 SHA256(“”) 的 SHA64，同样走 `NOT_MODIFIED`；
  * 不同 → 正常 `ACK(OK) + BEGIN/DATA/END`，并在 BEGIN 末尾追加同一个 SHA64
    （歌词 16 B；封面 21 B；未协商 cache 时保持 V1.1 的 8/13 B）。
* **C 侧缓存**：`np_dll` 按资源类型分槽保存 **SHA64 + 原始资源字节**（参考 DLL 默认复制；固件可用
  `np_dll_res_cache_bind()` 绑定 PSRAM）。只有对端声明 `RESOURCE_CACHE` 且缓存参数匹配时才带 `KNOWN_SHA64`；
  CRC32 仍由 `np_resource_rx` 校验。
* **缓存失效边界**：`HAS_KNOWN_SHA64=1` 只代表“ESP32 此刻仍实际持有该资源”；应用一旦清空/覆盖歌词或封面，
  必须 `np_dll_res_cache_clear_for(type)`。原始数据由应用持有时，必须活到下一条资源 DONE 或清除。
* **为什么不是 BEGIN ACK**：§5.6 约定表里资源 `BEGIN` 的 `ACK_REQUIRED = 0`，V1.1-21 又规定“位为 0 不得回 ACK”；
  旧 §9.3 的“接收方对 BEGIN 回 ACK 表示缓存命中”与这两条冲突，C 参考实现也从未实现。
  现在把缓存命中收敛成“对 REQUEST 的 ACK 状态”，不新增帧、不改 ACK 位规则。
* **PC 自测**：R19 覆盖“相同 SHA64 不传资源 / 不同 SHA64 正常传（BEGIN 带 SHA64）/ 空资源 / 歌词 / V1.1 短 REQUEST”。
* **C 自检**：R11 覆盖 10/18 B REQUEST、16/21 B BEGIN SHA64；`np_dll_selftest` 覆盖“SHA64 + 原始数据”分槽缓存。
* **V1.1 基线**：`MediaMonitor_App/A_tools/v1_1_baseline/` 保留了旧 mock + 旧 DLL，用于验证新 PC 对旧 ESP32 的兼容性。
* **重复 MEDIA 与资源排队**：PC **不在 `OnMediaUpdated` 里 Abort**（播放器会对同一首歌连发多个属性事件，逐个 Abort 会打断正在传的歌词/封面）；
  旧资源由新的 `REQUEST` 在 `ResourceSender.HandleRequest` 里 Abort（§9.7 N-13）。
  mock **不再按 `(title, artist, album)` 做永久去重**（不同曲目可能三个字段完全相同）；但资源在途时不会 Reset/重排，
  而是记一个“排空后刷新”，先让当前传输完成（缓存建立），排空后再按最新 MEDIA 重问：
  内容没变 → `NOT_MODIFIED`；同元数据但内容变了的新曲目 → 正常传新资源。
* **Abort 的发送顺序**：`ResourceSender.AbortCurrent` 先 `CancelPendingResources()` 清掉 Resource 队列里尚未发出的旧 DATA/END，
  再用 **System 优先级**发 ABORT；否则 ABORT 会排在旧 DATA/END 后面，新 REQUEST 已开始、旧 rid 的 END 还在到达（接收方只能按 §9.7 丢弃并告警）。
* **缓存失效边界**：`HAS_KNOWN_SHA64=1` 只代表“ESP32 此刻仍实际持有该资源”；应用一旦清空/覆盖歌词或封面，
  必须使对应缓存失效（C API：`np_dll_res_cache_clear_for(type)`），否则 PC 可能回 `NOT_MODIFIED` 而屏幕上已无资源。
* **GUI 日志**：`MockServer._events` 是 `deque(maxlen=500)`，事件带单调 `seq`；GUI 按 `seq` 增量追加，
  deque 截断或服务端重启都不会吞日志（以前按 list 下标，500 条后/重启后会停止显示）。

### 9.5 帧分发链（`NewProtocolStack.OnFrame`，顺序不能换）

```
ResourceSender（Lyrics/AlbumCover 的 REQUEST 与资源 ACK）
  → SessionManager（SYSTEM：HELLO/SESSION_*/ACK/ERROR）
  → LatencyManager（LATENCY_REQUEST/RESPONSE/END）
  → ControlReceiver（CONTROL → 媒体键 0xA1/0xA2/0xA3 + 回 ACK）
  → 剩下真正无主的帧才记 "未处理帧"
```

`ResourceSender.OnFrame` 与 `LatencyManager.OnFrame` 是 `void`（P4/P5 定稿的签名），所以"已消费"只能按类型识别；否则每一帧资源和延迟帧都会被误报成"未处理帧"。

### 9.6 端到端验证方式（无硬件）

```powershell
# 0) 一次性：编出 np_ref.dll（对端模拟器的协议层就是它）
cd <RLCCProject>\Q_Series\Protocol\ref_c\tests ; build_dll.bat

# 1) 对端：先启动模拟器（TCP 服务端，ESP32 角色）
python MediaMonitor_App/A_tools/mock_esp32_gui.py          # 图形版（开窗即监听）
#   或 python MediaMonitor_App/A_tools/mock_esp32_new.py --port 9100 --run-seconds 60

# 2) 上位机：New 模式 + TCP + 127.0.0.1:9100 → 点「开始连接」
#    期望（20s 长连）：对端收到 ~2 帧/秒 TIMELINE、1 帧 MEDIA、歌词资源 CRC32 校验通过、
#                     延迟 30 样本、断开后对端能立刻重新接受连接
```

**顺序不能反**：模拟器是服务端，上位机是客户端 —— 先起模拟器，再点上位机的连接。

### 9.7 连接状态的四段语义（别再只看"链路"）

| 概念 | 字段 | 界面表现 |
| :--- | :--- | :--- |
| 意图 | `NewProtocolStack.WantConnect`（用户点了连接且还没停） | `连接中… <目标>（第 n/3 次重试，x.xs 后再试）`；按钮「取消重试」 |
| 链路 | `LinkUp`（TCP 已连 / 串口已开） | 有链路时按钮为「取消连接」 |
| 会话 | `SessionActive`（收到 `SESSION_START`） | **只有它为真才显示 `已连接 · SESSION ACTIVE`、按钮才是「断开连接」** |
| 放弃 | `ReconnectGaveUp`（首次 + 3 次重试全失败） | `未连接（连接失败：… 无人应答）`（红色）；按钮回到「开始连接」 |

只把串口打开/TCP 连上就显示"已连接"会骗人 —— 实测过：对端没启动、只是本机有个同名 COM 口或一个只 accept 不回应的 TCP 监听，用户就会以为连上了。所以：

* `IProtocolStackView` 暴露 `IsConnected`（链路）/ `SessionActive`（对端已应答）/ `ConnectPending`（连接或重试进行中），Legacy 是同步连接 → `ConnectPending` 恒为 false；
* 按钮**四态**：`开始连接` / **`取消重试`**（后台正在重试）/ `取消连接`（有链路但对端没应答）/ `断开连接`（会话建立）；
* **重试是有界的**：次数与退避只定义在 `NpReconnectPolicy`（首次 + 3 次重试，退避 1s→2s→4s，封顶 10s）；
  用尽即停止并把原因写进状态栏，**不再无限重连**；点「取消重试」= `Disconnect()`，退避中的 `Task.Delay` 会被令牌立刻打断。

**连接管理上踩过的两个坑**（现在都有代码级约束 + R14 回归）：

1. **多个重连循环并存**：`ConnectAsync`（首次失败）与 `OnTransportDisconnected`（掉线）都各自起一个循环，
   而旧循环在 `Task.Delay` 里睡到点才检查 `WantConnect` → 期间被重新置 true 就"复活"。结果是**两条连接同时在跑**。
2. **重连不看"是否已连上"就 New 一条链路**，把正在用的那条顶掉：对端还在服务旧连接（新连接没人读），
   而旧链路上残留的 `TimelinePump`/事件订阅照旧工作 → 表现成 **"时间轴能走，元数据/歌词/封面/回控全废"**（实测日志里能看到）
   且状态机被"新会话的 Idle"打成 `会话状态 → IDLE` 的错乱序列。

对策：`SemaphoreSlim` 串行化"拆旧链路 + 建新链路"、`LinkUp` 时**绝不再开第二条**、
只允许**一个**重连循环（`_reconnectTask` + `CancellationTokenSource` 秒停）、
拆链路前先完整 `Teardown()`（含旧服务与其事件订阅）、传输事件用"是不是当前这条链路"做代际校验、
握手失败（`HandshakeFailed`）时**主动关掉僵尸链路**再交给重试预算；对端（mock）也会把"服务中又来了第二条连接"直接喊出来。

### 9.8 对端模拟器（`A_tools/mock_esp32_gui.py`）

* **同一个内核**：`mock_esp32_new.py` 里的 `MockServer` 类被 CLI 与 GUI 共用（链路 + 真 C 代码），GUI 只负责把收到的帧**解码后画出来**；
* **线程安全**：C 侧是全局单例，所以**所有 DLL 调用都在 `MockServer` 的后台线程里**；GUI 只做两件事 —— `snapshot()` 读状态快照、`post()` 投命令（手动发 CONTROL / 请求歌词 / 请求封面 / 测延迟）；
* **两种链路**：默认 TCP 服务端（`--ip/--port`）；`--transport com --com COM23 --baud 115200` 走串口（GUI 顶栏可直接下拉切换）。
  串口是**点对点**：`open` 成功不代表上位机在，所以 COM 下 mock 会**先等上位机第一个字节**再开始握手
  —— 否则上位机晚几秒打开串口时，mock 的 HELLO 重发（500ms×3）早已用尽，直接判"握手失败"退出（实测踩过）；
* **显示**：会话与统计、`MEDIA`（标题/艺术家/专辑）、`LYRICS`（紧跟 MEDIA 下方）、`TIMELINE`（进度条 + chunk 时间戳）、`ALBUMCOVER` 预览（**默认请求 JPEG**，有 PIL 即解码；RGB565 走 PPM 直接渲染）、**资源请求状态行**（在途/排队/完成/上次 ACK）、**延迟统计行**、事件日志（可回溯"点了没反应"）；按钮行里可随时切换请求格式（JPEG / PNG / RGB565，只影响下一次 REQUEST）；
* **刷新策略**：所有控件都走"值变了才 `configure`"（`_upd` 辅助函数），歌词/封面只在**资源更新时**整体重画 —— 早期版本每 200ms 重画歌词区，导致用户选不中、滚不动（实测踩过）；
* **断线后继续监听**（`serve_forever=True`），方便反复联调；每次新连接都会 `np_dll_init/session_init/res_init/timeline_init`，避免上一次的残留；
* **"端口到底生效没有"一眼可见**：顶栏 `实际监听: 127.0.0.1:8899` 显示**真实 `getsockname()` 结果**（与输入框分开显示，避免"输入框写了 8899 而 socket 在 9100"）；启动失败（`绑定失败` / `串口打开失败` / `异常退出`）阶段文字**标红**；改了端口/IP/串口/波特率后点**「重启服务端」**一键 stop+start（`on_start` 也会先停掉上一个实例，避免端口/串口被旧实例占着）；
* **服务中又来了第二条连接会立刻喊出来**：连接在独立线程里服务（accept 循环继续转），检测到"已有连接在服务"就记一条告警并关掉新连接 —— "对端同时开了两条 TCP 连接、第二条把在用的那条顶掉"正是上位机侧 zombie 故障的现场证据；
* `--headless --seconds N` 可无窗口跑一遍并打印解码摘要（自动化验证用）；`--trace` 把事件同时打到控制台，便于留日志。

**合规行为**（规范里对 ESP32 的硬要求，mock 不照做就会"看起来连上了但数据不对"）：

| 规范 | 行为 | 曾经踩过的坑 |
| :--- | :--- | :--- |
| §2.5 | **每次会话换新的 `SESSION_ID`**：C 侧用 `(now_ms 高 16 位 \| id_counter)` 生成，而 mock 每次连接都会 `np_dll_init`（`id_counter` 归零）→ 于是把宿主 tick 打包成 `(第几次连接 << 16) \| 连接内毫秒`，sid 变成 `0x0001xxxx / 0x0002xxxx…` 一眼可读 | 之前每次重连都是 `0x00000001`，两轮日志没法区分 |
| §5.6 约定表（V1.1-21） | **"要不要回 ACK"只看 `FLAGS.ACK_REQUIRED`**：`SESSION_START` / `CONTROL` / 资源 `REQUEST` / 资源 `END` 置位，`ACK`/`ERROR`/实时帧/`BEGIN`/`DATA`/`LATENCY_*` 不置位；mock 用 `_ack_if_needed()` **按位**回，并对"置了位却没人回"的帧打告警 | 之前"谁该回 ACK"散在各章节流程图 + 靠 `CODE` 特判，`END` 甚至没置位 → 两端各写一套规则，漏一条就是一次故障 |
| §9.5 | 资源 `END` 置 `ACK_REQUIRED = 1`，C 侧 CRC32 校验通过 → **必须回 `ACK(OK)`**（失败 → `ACK(ERROR)` + `ERROR(RESOURCE_FAIL)`）；即"位决定要不要回、校验结果决定 STATUS" | 漏了这条 ACK，上位机的 `_current` 传输一直挂着，下一个 REQUEST 到来时它先 `ABORT` 旧资源 → 又被 mock 当成"资源没了"重发 → **REQUEST/ABORT 风暴**（实测 REQUEST=189、ABORT=188） |
| §9.6 | 被 `ABORT` / 校验失败 → 用**新的 REQUEST_ID** 重新 REQUEST，但**只针对"当前在途那一份"**（旧 rid 的 ABORT 只记一笔） | 不判断 rid 就会跟着对端的 `ABORT` 无脑重发，形成互相触发的风暴 |
| §9.7 | 接收方自己把两种资源**串行化**：队列非空且在途为空才发下一个（歌词 → 封面） | 之前封面只在"歌词收齐"后才请求，歌词一失败封面就永远不请求 |
| §9.8 | 收到 `ACK(NOT_READY)` → `200ms` 后用**新 REQUEST_ID** 重发（上限 10 次）；`BUSY` 稍后重试；其余状态记录并放弃 | 之前完全不处理 NOT_READY（封面还在 SMTC 异步读取时上位机就回它），表现为"点了请求封面没反应" |
| §14 | 延迟测量**双向**：既能应答（`0x10` → `0x11`），也能自己发起整轮（`0x10`×N → 收 `0x11` 算 RTT/单向 → `0x12` 收尾），统计口径与上位机 `NpLatencyStats` 一致（Base=最小、Avg、Jitter=相对 Base 的平均绝对偏差） | 之前只会应答，无法验证 §15 的"ESP32 优先"仲裁路径 |
| §11 / §9.5 | **空资源**（无封面：`FORMAT=0x00`、`TOTAL_SIZE=0`）= 正常响应，收到后清空封面区；它**不是** `NOT_READY`。空资源在 `BEGIN` 后即算完成，但 END 的 ACK 仍要回（位在 END 上） | 上位机曾把"这首没封面"当 `NOT_READY` → mock 重试 10 次后放弃封面；且 mock 只按"完成事件"回 ACK，空资源时漏掉 END 的 ACK → 上位机在途传输挂着、切歌时多发 `ABORT`（两个坑都实测踩过） |
| 日志健壮性 | mock 的 `log()` 对控制台编码做了降级保护（`setup_utf8_console()` + `UnicodeEncodeError` 兜底） | Windows 控制台/重定向文件是 GBK，打不出 `✓ ✗ ⚠` → 抛异常**直接把服务端线程打死**，之后 MEDIA/时间轴/回控全断，看着像"协议不对" |
| §15 | 本端自测期间收到对端 `LATENCY_REQUEST` 照常应答（ESP32 优先，不需要让出） | — |

另外：GUI 里未建立会话时点按钮会**立刻在事件日志里给出提示**（命令先排队、3 秒内没连上就作废），不再"石沉大海"。

**实测基线**（`--caps lyrics,cover,jpeg,png,rgb565 --max-edge 240`，封面默认请求 JPEG）：帧率 2 帧/秒（`cur` 每 ~500ms 递增）、总帧数 ~78/30s、`crc错=0 重同步=0`、240×240 封面 JPEG 约 3.5 KB（RGB565 同尺寸是 115 200 B）、延迟 `Base≈0.1ms Avg≈7.5ms`（loopback + mock 150µs 模拟处理）；mock 自己发起的那一轮 `Base≈7.5ms Avg≈8.3ms Jitter≈0.8ms`（30 样本，loopback）。
TCP 端到端：`REQUEST=4 传输=4 ABORT=0`（两首曲目 × 歌词+封面）；串口（COM22↔COM23，115200）：同一套验收同样通过，单向延迟 `Avg≈2.4ms`。

### 9.9 回归自测

| 工程 | 命令 | 覆盖 |
| :--- | :--- | :--- |
| C# 编解码 + 配置容错 | `dotnet run -c Debug`（`Tests/NewProtocolSelfTest`） | R1–R9 向量/粘包/重同步/RGB565 + **R10 同步偏移** + **R11 配置逐项容错** + **R12 ACK 位驱动** + **R13 无封面空资源** + **R14 连接有界重试 / 可取消 / 不开第二条连接** + **R15 版本号单一来源（`AppInfo`，含"元数据坏了也不拖垮启动"）** + **R16 歌词资源空行照发（含空行的 LRC：帧数 / idx / start-end / 翻译 / 每帧 XOR 自检）** + **R17 歌词元数据匹配（标题优先回退 / 专辑目录 / 桶计数与几何重复奖励 / 格式插件）** + **R18 封面状态机（换曲同步失效 / 同字节封面仍通知 / 过期读取丢弃）** + **R19 条件资源请求（KNOWN_SHA64 → NOT_MODIFIED，含空资源与 BEGIN SHA64）** + **R20 媒体事件排序闸门（空事件/旧会话不误杀有效读取、清场水位、切会话失效）** + **R21 时间轴发包调度（伪时钟：间隔 / Seek 判据窗口 / 护栏只延后不丢弃 / 异常隔离 / MEDIA 先于 TIMELINE）** + **R22 LRC 解析边界（分钟 > 59 / 多行时间标签展开含反序归一化 / 译文只挂紧邻同时间戳且只认第一个 / offset 逐字非负 / 稳定排序）** + **R23 曲目身份判定（标签 + 有效时长：首次/重复/时长差/0→有效/有效→0/Reset）** + **R24 封面填充方式（Fill/Fit/Stretch 尺寸恒等 + Fit 留边：PNG 透明 / JPEG·RGB565 黑 + Stretch 无留边 + Fill 裁边）**（共 257 项） |
| C 参考实现 | `ref_c/tests/build_msvc.bat` | C 自检 **150 项**（含资源接收 R8、时间轴投递 R9/R10、延迟发起端 R10b、**ACK 位驱动 R7b**、**V1.2 条件 REQUEST/NOT_MODIFIED R11**）；`build_dll.bat` 的 `np_dll_selftest` 另含**按资源类型分槽的 SHA64 + 原始数据缓存**检查 |
| 端到端（TCP） | `NewProtocolSelfTest.exe --tcp 127.0.0.1:9100` + `mock_esp32_new.py` | P3/P4/P5 验收（实时数据 + 资源 + 回控 + 延迟）一次跑完 |
| 端到端（COM） | `NewProtocolSelfTest.exe --com COM22 115200` + `mock_esp32_new.py --transport com --com COM23` | 同上（走真串口对，如 com0com 的 COM22↔COM23） |
| 真 SMTC 探针 | `NewProtocolSelfTest.exe --tcp-smtc 127.0.0.1:9100 20` | 用真实播放器数据量"发包节奏"，验证抖动护栏 |

> 歌词资源（`LyricResourceBuilder.Build`）= 整份歌词池按 Legacy 帧格式串起来的字节流，**不筛行**：
> `[00:03.00]` 这种"有时间戳、正文与翻译都空"的行也会发一条 `0x15` 空文本。固件 `LyricWidget`
> 只按 `t_ms` 找"最后一个不晚于当前进度的行"、自己不会主动清屏 —— 少了这条空行，间奏期间会一直
> 挂着上一句（Legacy 链路 `PackageMaster` 一直是照发的，两条链路必须一致）。帧内 `idx` 允许有洞：
> 固件 `legacy_lyric.c` 用递增计数写池、忽略帧内 `idx`。




