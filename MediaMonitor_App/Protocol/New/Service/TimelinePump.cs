using System;
using System.Diagnostics;
using System.Threading;
using MediaMonitor.Core;
using MediaMonitor.Protocol.New.Codec;

namespace MediaMonitor.Protocol.New.Service
{
    /// <summary>一帧时间轴所需的全部信息（OBS 无关，便于替换数据源与单测）</summary>
    public readonly record struct TimelineSnapshot(bool IsPlaying, TimeSpan Position, TimeSpan Duration);

    /// <summary>时间轴数据源（PC 应用里由 <c>SmtcTimelineSource</c> 适配 SmtcService）</summary>
    public interface ITimelineSource
    {
        TimelineSnapshot? GetSnapshot();
    }

    /// <summary>
    /// TIMELINE/STATE 推送（规范 §7，新协议自有编码：`STATE u8 + 3×u32 大端`）。
    ///
    /// 发送策略与 Legacy <c>PackageMaster</c> 的同步包调度对齐：
    ///   * 常规：每 <c>intervalMs</c>（默认 500ms，= SyncIntervalMs）发一帧；
    ///   * 立即补发：**播放↔暂停切换**、**进度跳变 &gt; 1500ms（Seek / 切歌）**、**会话刚建立**；
    ///   * 护栏（<see cref="MinGapMs"/>）**只延后、不丢弃**：被拦下的即时帧记在
    ///     <c>_forceNext</c> / <c>_seekPending</c> 里，下一拍间隔一过就补发
    ///     （旧实现直接丢弃，切歌/暂停的即时帧可能被吞掉整整一个周期）。
    ///
    /// <para>**Seek 判定基准是"上一拍采样的位置"，不是"上一帧发出的位置"**（与 Legacy 的
    /// <c>_lastSeenPositionMs</c> 等价）：1500ms 只在 ~10ms 的采样窗口内衡量跳变，所以
    /// <c>intervalMs</c> 配到 3000ms 也不会把正常播放判成 Seek。旧实现拿 1500ms 去比"距上一帧
    /// 发出的差"，窗口 = interval → 间隔一超过 1.5s 就"每帧都是 Seek"，节拍被钉死在 ~1.51s。</para>
    ///
    /// ⚠ 会话刚建立时的正确顺序是 **先 <see cref="PublishNow"/> 再 <see cref="Start"/>**，
    /// 否则 Start 的首次触发会与 PublishNow 撞在一起，连发两帧内容相同的包。
    /// 基线在 <see cref="Stop"/> 里清理（**不能**放在 Start：会把紧邻那次 PublishNow 的基准抹掉，又变回两帧）。
    /// </summary>
    public sealed class TimelinePump : IDisposable
    {
        /// <summary>进度跳变判定阈值（与 Legacy PackageMaster 保持一致：相邻采样之间的跳变）</summary>
        public const double SeekThresholdMs = MediaTiming.SeekThresholdMs;

        private readonly SessionManager _session;
        private readonly ITimelineSource _source;
        private readonly int _intervalMs;
        private readonly Func<uint> _hostTick;
        private readonly Func<long> _nowMs;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly object _sendGate = new object();   // 判定 + 发送 + 记账一体（Timer 线程 vs SMTC 事件线程）

        private Timer? _timer;
        private bool _disposed;

        private long _lastSentMs = long.MinValue / 2;
        private double _lastSamplePosMs = -1;   // 每拍采样后推进：Seek 判定基准（= Legacy 的 _lastSeenPositionMs）
        private double _lastSentPosMs = -1;     // 最近一帧发出的位置（诊断 / 回填）
        private bool _lastSentPlaying;
        private bool _hasBaseline;              // 是否已有"上一帧"基准（避免与 PublishNow 重复发）
        private bool _seekPending;              // 检测到跳变但还没送出去（护栏拦下时不丢弃）
        private bool _forceNext;                // PublishNow 被护栏 / 让路拦下：下一拍补发
        private long _notBeforeMs = long.MinValue / 2;   // 让路窗口（MEDIA 先占一个调度槽）

        /// <summary>
        /// 发送间隔护栏：即时帧（切歌 / Seek / 播放态变化）也不允许击穿的最小间隔。
        ///
        /// <para>存在的理由：数据源（SMTC / 播放器）可能抖动 —— 例如 <c>IsPlaying</c> 每两三次采样
        /// 翻一次、或 Position 反复跳变，若即时帧无条件放行，就会把"每 500ms 一帧"打成"每 20ms 一帧"，
        /// 把链路和 ESP32 的接收缓冲一起冲垮（实测到的真实故障）。</para>
        ///
        /// <para>护栏**只延后不丢弃**，且永远小于等于 <c>intervalMs</c>
        /// （否则常规节拍会被自己的护栏拦住、10ms 轮询白转）。</para>
        /// </summary>
        public int MinGapMs { get; }

        public long StatTimelineTx;
        public long StatImmediateTx;

        /// <summary>被护栏 / 让路拦下、改由下一拍补发的即时帧次数（排障用）</summary>
        public long StatDeferredImmediate;

        /// <summary>最近一帧真正发出去的位置(ms)；-1 = 还没发过（排障用）</summary>
        public double LastSentPositionMs
        {
            get { lock (_sendGate) { return _lastSentPosMs; } }
        }

        /* 分因统计（诊断用）：看清"这一秒的帧到底是定时发的还是被抖动触发的" */
        public long StatSentDue;
        public long StatSentPlayingChange;
        public long StatSentSeek;

        private enum SendReason { Due, PlayingChange, Seek, Immediate }

        /// <param name="nowMs">单调毫秒时钟（自测注入伪时钟用；默认 Stopwatch）</param>
        public TimelinePump(SessionManager session, ITimelineSource source,
                            int intervalMs = 500, Func<uint>? hostTick = null, Func<long>? nowMs = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _intervalMs = ConfigLimits.NewSyncIntervalMs.Clamp(intervalMs);
            MinGapMs = Math.Min(_intervalMs, ConfigLimits.TimelineMinGapMs.Clamp(_intervalMs / 4));
            _hostTick = hostTick ?? (() => (uint)Environment.TickCount64);
            _nowMs = nowMs ?? (() => _clock.ElapsedMilliseconds);
        }

        public void Start()
        {
            lock (_sendGate)
            {
                if (_disposed)
                {
                    return;
                }

                _timer ??= new Timer(_ => Tick(), null, 0, MediaTiming.PollIntervalMs);   // 10ms 轮询，到点才真发
            }
        }

        /// <summary>
        /// 停节拍并**清基线**：会话不成立 / 拆链路时调用。
        ///
        /// <para>清基线放在 Stop 而不是 Start：新栈的顺序是"先 <see cref="PublishNow"/> 再 <see cref="Start"/>"，
        /// 若在 Start 里清，会把紧邻那次补发的基准抹掉，下一拍立刻又发一帧（重复包）。</para>
        /// </summary>
        public void Stop()
        {
            lock (_sendGate)
            {
                _timer?.Dispose();
                _timer = null;

                _hasBaseline = false;
                _lastSamplePosMs = -1;
                _lastSentPosMs = -1;
                _lastSentPlaying = false;
                _lastSentMs = long.MinValue / 2;
                _seekPending = false;
                _forceNext = false;
                _notBeforeMs = long.MinValue / 2;
            }
        }

        /// <summary>
        /// 接下来 <paramref name="ms"/> 毫秒内不发帧（<see cref="PublishNow"/> 会被记成"待补发"）。
        ///
        /// <para>用途：切歌时 MEDIA 与 TIMELINE 同时入队，而调度器把 TIMELINE（优先级 2）排到
        /// MEDIA（优先级 3）前面 —— 先让 MEDIA 占掉一个调度槽，再让时间轴补帧，
        /// 避免新曲目的时间轴抢在元数据前面到对端（Legacy 里"0x11 抢在 0x10 前面"的老问题）。</para>
        /// </summary>
        public void HoldFor(int ms)
        {
            if (ms <= 0)
            {
                return;
            }

            lock (_sendGate)
            {
                long until = _nowMs() + ms;
                if (until > _notBeforeMs)
                {
                    _notBeforeMs = until;
                }
            }
        }

        /// <summary>立即补发一帧（切歌 / Seek / 暂停↔播放 / 会话刚建立时调用）</summary>
        public void PublishNow()
        {
            try
            {
                if (_disposed || !_session.IsActive)
                {
                    return;
                }

                TimelineSnapshot? snap = _source.GetSnapshot();
                if (snap == null)
                {
                    return;
                }

                TimelineSnapshot s = snap.Value;

                lock (_sendGate)
                {
                    if (_disposed || !_session.IsActive)
                    {
                        return;
                    }

                    long now = _nowMs();

                    // 采样基线照常推进：紧随其后的 Tick 不会把这一帧再判成一次跳变
                    _lastSamplePosMs = s.Position.TotalMilliseconds;
                    _seekPending = false;          // 这一帧已把最新位置送出去，跳变不再欠账

                    if ((now < _notBeforeMs) || !CanSendLocked(now))
                    {
                        // 护栏 / 让路：**只延后不丢弃**，下一拍间隔一过就补发
                        _forceNext = true;
                        Interlocked.Increment(ref StatDeferredImmediate);
                        return;
                    }

                    SendLocked(s, now, SendReason.Immediate);
                    _forceNext = false;
                }
            }
            catch (Exception ex)
            {
                // SMTC 事件线程上的异常不能外抛（Timer 回调里的异常会直接带走进程）
                Debug.WriteLine($"[TIMELINE] PublishNow 异常: {ex.Message}");
            }
        }

        /// <summary>手动驱动一拍（自测 / 诊断用；真实运行由内部 Timer 驱动）</summary>
        internal void TickOnce() => Tick();

        private void Tick()
        {
            try
            {
                if (_disposed || !_session.IsActive)
                {
                    return;
                }

                TimelineSnapshot? snap = _source.GetSnapshot();
                if (snap == null)
                {
                    return;                        // 无媒体：不发（元数据的空包已表达"无媒体"）
                }

                TimelineSnapshot s = snap.Value;

                lock (_sendGate)
                {
                    if (_disposed || !_session.IsActive)
                    {
                        return;
                    }

                    long now = _nowMs();

                    // 1) 播放态基准 = "上一次真正发出去的值"（由 SendLocked 记录）：
                    //    因此 PublishNow() 之后紧接的第一次 Tick 不会重复发同一内容；
                    //    护栏拦下后状态也不会丢（下一拍照样能看出来变了）。
                    bool playingChanged = _hasBaseline && (s.IsPlaying != _lastSentPlaying);

                    // 2) Seek 基准 = "上一拍采样的位置"（不是上一帧发出的位置）：窗口恒为 ~10ms，
                    //    与 intervalMs 解耦 —— 间隔配大也不会把正常播放判成跳变；
                    //    与 Legacy PackageMaster 的 _lastSeenPositionMs 完全等价。
                    bool seeked = _hasBaseline &&
                                  Math.Abs(s.Position.TotalMilliseconds - _lastSamplePosMs) > SeekThresholdMs;

                    _lastSamplePosMs = s.Position.TotalMilliseconds;   // ★ 每拍无条件推进
                    if (seeked)
                    {
                        _seekPending = true;                           // 护栏拦下时不丢，下一拍补发
                    }

                    bool immediateWanted = playingChanged || _seekPending || _forceNext;
                    bool due = !_hasBaseline || (now - _lastSentMs >= _intervalMs);

                    if (!immediateWanted && !due)
                    {
                        return;
                    }

                    if (now < _notBeforeMs)
                    {
                        return;                    // 让路窗口（MEDIA 先走）：状态已记在 _seekPending/_forceNext
                    }

                    if (!CanSendLocked(now))
                    {
                        return;                    // 抖动护栏：见 MinGapMs（下一拍再试，**不丢**）
                    }

                    SendReason reason = playingChanged ? SendReason.PlayingChange
                                      : _seekPending ? SendReason.Seek
                                      : _forceNext ? SendReason.Immediate
                                      : SendReason.Due;

                    SendLocked(s, now, reason);
                    _seekPending = false;
                    _forceNext = false;
                }
            }
            catch (Exception ex)
            {
                // 数据源（SMTC / 播放器）随时可能抛；Timer 回调里的未捕获异常会直接带走进程
                Debug.WriteLine($"[TIMELINE] Tick 异常: {ex.Message}");
            }
        }

        /// <summary>距上一帧是否已过 <see cref="MinGapMs"/>（护栏：任何路径都不能击穿）</summary>
        private bool CanSendLocked(long now)
            => !_hasBaseline || (now - _lastSentMs >= MinGapMs);

        /// <summary>真正发送并把基准推进到这一帧（调用方必须持有 <see cref="_sendGate"/>）</summary>
        private void SendLocked(in TimelineSnapshot s, long now, SendReason reason)
        {
            if (_disposed || !_session.IsActive)
            {
                return;
            }

            _session.SendRealtime(NpType.Timeline, NpTimelineCode.State, BuildPayload(s, _hostTick()));

            // 基准 = 刚发出去的这一帧
            _hasBaseline = true;
            _lastSentPlaying = s.IsPlaying;
            _lastSentPosMs = s.Position.TotalMilliseconds;
            _lastSentMs = now;

            Interlocked.Increment(ref StatTimelineTx);
            switch (reason)
            {
                case SendReason.Immediate:
                    Interlocked.Increment(ref StatImmediateTx);
                    break;
                case SendReason.PlayingChange:
                    Interlocked.Increment(ref StatSentPlayingChange);
                    break;
                case SendReason.Seek:
                    Interlocked.Increment(ref StatSentSeek);
                    break;
                default:
                    Interlocked.Increment(ref StatSentDue);
                    break;
            }
        }

        /// <summary>
        /// 构造 payload（13 B，**全部大端**）：`STATE u8 | CURRENT_MS u32 | TOTAL_MS u32 | HOST_TICK_MS u32`
        /// </summary>
        public static byte[] BuildPayload(in TimelineSnapshot s, uint hostTickMs)
        {
            byte[] p = new byte[13];
            p[0] = s.IsPlaying ? (byte)1 : (byte)0;
            NpWriter.WriteU32(p.AsSpan(1), (uint)Math.Max(0, (long)s.Position.TotalMilliseconds));
            NpWriter.WriteU32(p.AsSpan(5), (uint)Math.Max(0, (long)s.Duration.TotalMilliseconds));
            NpWriter.WriteU32(p.AsSpan(9), hostTickMs);
            return p;
        }

        public void Dispose()
        {
            lock (_sendGate)
            {
                _disposed = true;      // 先去使能：在途的那一拍不会再往已拆的链路里塞帧
            }

            Stop();
            _clock.Stop();
        }
    }
}
