using System;

namespace MediaMonitor.Services
{
    /// <summary>
    /// 一次"换曲"通知的类型（见 <see cref="TrackChangeDetector"/>）。
    /// </summary>
    public enum MediaChangeKind
    {
        /// <summary>不是换曲：同曲目内部的元数据刷新 / 进度变化。</summary>
        None,

        /// <summary>Title / Artist / Album 任一变化：确定换曲。</summary>
        Metadata,

        /// <summary>标签相同、曲目时长变化（不同版本 / 不同转码）：确定换曲。</summary>
        Duration,

        /// <summary>
        /// 标签与时长都相同，但"播放器重新加载了一次曲目"的证据成立：
        /// 同一首歌的不同文件（例如 FLAC / MP3 两个副本，标签和时长一致、封面不同）。
        /// </summary>
        Reload
    }

    /// <summary>
    /// 一次媒体属性观测：三项标签 + 曲目时长（毫秒；0 = 未知）。
    /// <para>纯数据，不含 WinRT 类型，便于单元测试。</para>
    /// </summary>
    public readonly record struct MediaObservation(string Title, string Artist, string Album, long DurationMs);

    /// <summary>发布给上层的换曲通知（<see cref="Duration"/> 为通知时刻已知的曲目时长）。</summary>
    public readonly record struct MediaChange(
        string Title, string Artist, string Album, TimeSpan Duration, MediaChangeKind Kind);

    /// <summary>
    /// 曲目身份判定（纯逻辑，可单测）。
    ///
    /// <para><b>为什么不只比较 Title/Artist/Album：</b>三项标签只是"曲目标签"，不是"曲目实例" ——
    /// 同一首歌的 FLAC / MP3 两个副本标签（甚至时长）可以完全相同，但封面不同，
    /// 硬件必须重新协商资源。SMTC 不暴露文件路径 / 比特率 / 内容哈希，所以只能用组合信号：</para>
    /// <list type="number">
    /// <item>标签变化 → <see cref="MediaChangeKind.Metadata"/>（确定换曲）；</item>
    /// <item>标签相同、时长差 ≥ <see cref="DurationDeltaMs"/> → <see cref="MediaChangeKind.Duration"/>（确定换曲）；</item>
    /// <item>两者都相同 → 检查“同身份属性事件 + 位置回绕 / 播放状态过渡”的组合
    ///       → <see cref="MediaChangeKind.Reload"/>。证据只消费一次，所以播放器切歌
    ///       “抖三抖”（连发多个 MediaPropertiesChanged）只会通知一次。</item>
    /// </list>
    ///
    /// <para><b>为什么要"位置回绕"证据：</b>同曲目内播放器也会反复触发 MediaPropertiesChanged
    /// （Chrome 刷新元数据 / 封面异步完成）。单纯用事件会让整屏重发打成高频；
    /// 而位置回绕（从曲中/曲尾回到曲首）只在真正加载新内容时出现。
    /// 用户手动 Seek 回开头不会产生属性事件，因此不会被误判。</para>
    ///
    /// <para><b>为什么 0 → 有效时长不算换曲：</b>部分播放器（Chrome）先给出 EndTime=0，
    /// 稍后才补上真实时长；这是"时长补全"，不是新曲目。</para>
    ///
    /// <para>所有方法都不是线程安全的：调用方（<c>SmtcService</c>）必须用同一把锁串行调用。</para>
    /// </summary>
    internal sealed class TrackChangeDetector
    {
        /// <summary>时长差超过这个值才认为换了曲目（ms）。</summary>
        public const long DurationDeltaMs = 1000;

        /// <summary>"属性事件"与"位置回绕 / 状态过渡"被视为同一次加载的最大间隔（ms）。</summary>
        public const long EvidenceWindowMs = 1500;

        /// <summary>Metadata 之后紧跟的时长修正不再单独通知（同一次切歌的时间轴更新）。</summary>
        public const long MergeWindowMs = 500;

        /// <summary>新位置小于该值才可能算"回到曲首"（ms）。</summary>
        public const double PositionResetMaxMs = 2000;

        /// <summary>位置回退超过该值才算"回绕"（ms）。</summary>
        public const double PositionResetMinDropMs = 1000;

        private const long Never = long.MinValue / 2;

        private readonly Func<long> _nowMs;

        private MediaObservation _notified;
        private bool _hasNotified;

        private bool _hasPosition;
        private TimeSpan _lastPosition;

        // --- 一次性加载证据 ---
        private long _lastMediaEventAt = Never;        // 最近一次属性事件（任何内容）
        private long _pendingSameIdentityAt = Never;   // 最近一次"同身份"属性事件（Reload 配对用）
        private long _positionResetAt = Never;         // 最近一次位置回绕
        private long _loadTransitionAt = Never;        // 最近一次 Changing/Stopped/Closed → Playing/Opened

        // --- 最近一次真正发布的通知（用于合并窗口） ---
        private long _lastNotifyAt = Never;
        private MediaChangeKind _lastNotifyKind = MediaChangeKind.None;

        public TrackChangeDetector(Func<long>? nowMs = null)
        {
            _nowMs = nowMs ?? (() => Environment.TickCount64);
        }

        /// <summary>
        /// 处理一次媒体属性读取结果。
        /// </summary>
        /// <param name="observed">本次读到的标签 + 时长。</param>
        /// <param name="position">同一时刻读到的播放位置；null = 时间轴读不到（不参与回绕判定）。</param>
        public MediaChangeKind OnMedia(MediaObservation observed, TimeSpan? position)
        {
            long now = _nowMs();

            bool sawReset = position.HasValue && ObservePosition(position.Value, now);

            string title = observed.Title ?? "";
            string artist = observed.Artist ?? "";
            string album = observed.Album ?? "";

            bool metaChanged = !_hasNotified
                || !string.Equals(_notified.Title, title, StringComparison.Ordinal)
                || !string.Equals(_notified.Artist, artist, StringComparison.Ordinal)
                || !string.Equals(_notified.Album, album, StringComparison.Ordinal);

            long oldDuration = _notified.DurationMs;
            long newDuration = observed.DurationMs;
            bool durationChanged = _hasNotified
                && (oldDuration > 0)
                && (newDuration > 0)
                && (Math.Abs(newDuration - oldDuration) >= DurationDeltaMs);

            // 任何属性事件都可用于随后的"时长修正"判定；
            // 但只有"同身份"的属性事件才能作为 Reload 的配对证据：
            // Metadata/Duration 已经表达过本次换曲，不能再让随后的回绕补发一次。
            _lastMediaEventAt = now;
            _pendingSameIdentityAt = (_hasNotified && !metaChanged && !durationChanged)
                ? now
                : Never;

            bool reload = _hasNotified
                && !metaChanged
                && !durationChanged
                && (sawReset || IsRecent(_positionResetAt, now) || IsRecent(_loadTransitionAt, now));

            MediaChangeKind kind = metaChanged ? MediaChangeKind.Metadata
                                : durationChanged ? MediaChangeKind.Duration
                                : reload ? MediaChangeKind.Reload
                                : MediaChangeKind.None;

            MediaChangeKind published = ApplyMergeWindow(kind, now);

            // 已通知身份跟随最新观测；时长未知（0）时保留上一个已知值，避免 0→有效被当成变化。
            _notified = new MediaObservation(title, artist, album, newDuration > 0 ? newDuration : oldDuration);
            _hasNotified = true;

            if (kind != MediaChangeKind.None)
            {
                // 任何一次判定（包括被合并窗口吸收的重复拍）都消费证据：
                // 同一次加载里的后续回绕不能再补发一次 Reload。
                // 随后的"时长修正"走 _lastMediaEventAt，不受影响。
                ConsumeLoadEvidence();

                if (published != MediaChangeKind.None)
                {
                    _lastNotifyAt = now;
                    _lastNotifyKind = kind;
                }
            }

            return published;
        }

        /// <summary>
        /// 处理一次时间轴事件。只有"最近有属性事件 + 位置回绕/状态过渡"时才可能返回
        /// <see cref="MediaChangeKind.Reload"/>；仅时长变化返回 <see cref="MediaChangeKind.Duration"/>。
        /// </summary>
        /// <param name="allowNotify">false = 媒体属性正在读取（等 <see cref="OnMedia"/> 合并判定）。</param>
        public MediaChangeKind OnTimeline(TimeSpan position, TimeSpan duration, bool allowNotify)
        {
            long now = _nowMs();
            ObservePosition(position, now);

            if (!allowNotify || !_hasNotified || !IsRecent(_lastMediaEventAt, now))
            {
                return MediaChangeKind.None;
            }

            long newDuration = (long)duration.TotalMilliseconds;
            if (newDuration <= 0)
            {
                return MediaChangeKind.None;
            }

            long oldDuration = _notified.DurationMs;
            bool durationChanged = (oldDuration > 0)
                && (Math.Abs(newDuration - oldDuration) >= DurationDeltaMs);

            MediaChangeKind kind;
            if (durationChanged)
            {
                kind = MediaChangeKind.Duration;
            }
            else if (IsRecent(_pendingSameIdentityAt, now) &&
                     (IsRecent(_positionResetAt, now) || IsRecent(_loadTransitionAt, now)))
            {
                kind = MediaChangeKind.Reload;
            }
            else
            {
                // 没有"同身份属性事件 + 回绕/过渡"的组合：只是同曲目内的进度刷新。
                return MediaChangeKind.None;
            }

            MediaChangeKind published = ApplyMergeWindow(kind, now);
            _notified = _notified with { DurationMs = newDuration };

            // 只有真正发布才更新"最近通知"（合并窗口从 Metadata 起算）；
            // 但任何判定都消费证据，避免同一次加载的后续回绕补发 Reload。
            if (kind != MediaChangeKind.None)
            {
                ConsumeLoadEvidence();

                if (published != MediaChangeKind.None)
                {
                    _lastNotifyAt = now;
                    _lastNotifyKind = kind;
                }
            }

            return published;
        }

        /// <summary>播放状态进入"播放"（来自 Changing / Stopped / Closed）时登记一次加载过渡证据。</summary>
        public void OnPlaybackTransition(bool intoPlayback)
        {
            if (intoPlayback)
            {
                _loadTransitionAt = _nowMs();
            }
        }

        /// <summary>切会话 / 会话消失 / 清场：丢弃全部身份与证据（下一次属性事件一定是 Metadata）。</summary>
        public void Reset()
        {
            _notified = default;
            _hasNotified = false;
            _hasPosition = false;
            _lastPosition = TimeSpan.Zero;
            _lastMediaEventAt = Never;
            _pendingSameIdentityAt = Never;
            _positionResetAt = Never;
            _loadTransitionAt = Never;
            _lastNotifyAt = Never;
            _lastNotifyKind = MediaChangeKind.None;
        }

        /// <summary>检测并登记"位置回绕"；返回本次是否正好发生回绕。</summary>
        private bool ObservePosition(TimeSpan position, long now)
        {
            bool reset = false;

            if (_hasPosition)
            {
                double drop = (_lastPosition - position).TotalMilliseconds;
                if ((drop > PositionResetMinDropMs) &&
                    (position.TotalMilliseconds < PositionResetMaxMs))
                {
                    _positionResetAt = now;
                    reset = true;
                }
            }

            _lastPosition = position;
            _hasPosition = true;
            return reset;
        }

        /// <summary>
        /// 合并窗口：Metadata 之后紧跟的时长修正 / 重复判定不再单独通知。
        /// 否则一次切歌（属性与时间轴的到达顺序任意）可能整屏重发两遍。
        /// </summary>
        private MediaChangeKind ApplyMergeWindow(MediaChangeKind kind, long now)
        {
            if (((kind == MediaChangeKind.Duration) || (kind == MediaChangeKind.Reload)) &&
                (_lastNotifyKind == MediaChangeKind.Metadata) &&
                IsRecent(_lastNotifyAt, now, MergeWindowMs))
            {
                return MediaChangeKind.None;
            }

            return kind;
        }

        private static bool IsRecent(long at, long now, long window = EvidenceWindowMs)
            => (at > Never) && (now >= at) && ((now - at) <= window);

        /// <summary>证据只消费一次：切歌"抖三抖"里后续的同身份事件不会重复通知。</summary>
        private void ConsumeLoadEvidence()
        {
            _pendingSameIdentityAt = Never;
            _positionResetAt = Never;
            _loadTransitionAt = Never;
        }
    }
}
