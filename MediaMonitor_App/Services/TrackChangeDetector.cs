using System;

namespace MediaMonitor.Services
{
    /// <summary>
    /// 一次"换曲"通知的类型。
    /// </summary>
    public enum MediaChangeKind
    {
        /// <summary>不是换曲：同曲目内的属性刷新 / 时长补全。</summary>
        None,

        /// <summary>Title / Artist / Album 任一变化：确定换曲。</summary>
        Metadata,

        /// <summary>标签相同、曲目有效时长不同（不同版本 / 不同转码）：确定换曲。</summary>
        Duration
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
    /// <para><b>判定只看两个信号：</b></para>
    /// <list type="number">
    /// <item>Title / Artist / Album 变化 → <see cref="MediaChangeKind.Metadata"/>；</item>
    /// <item>标签相同、两边时长都有效且差 ≥ <see cref="DurationDeltaMs"/> → <see cref="MediaChangeKind.Duration"/>。</item>
    /// </list>
    ///
    /// <para><b>为什么不用时间窗口 / 位置回绕 / 播放状态过渡：</b>那些做法本质上是在
    /// "猜播放器有没有加载完"，加载慢会漏判、加载快会拖慢，而且没有普适值。
    /// 这里只比较 SMTC 明确给出的属性值，事件什么时候到都不影响结果。</para>
    ///
    /// <para><b>时长按"有效值"比较：</b><c>0 → 有效</c> 是播放器补报时长（Chrome 常见），
    /// 只更新内部值不通知；<c>有效 → 0</c> 只是这次没读到，保留上一个有效值。</para>
    ///
    /// <para><b>明确不解决的场景：</b>标签、时长都相同的两份不同文件（例如时长完全一致的
    /// FLAC/MP3 副本）。SMTC 不暴露文件路径 / 比特率 / 内容哈希，没有可判据。</para>
    ///
    /// <para>不比较 <c>AlbumArtist / Subtitle / TrackNumber / Genres</c>：这些字段
    /// 多数播放器不提供或异步补全（空 → 有），会把"补全"误判成换曲。</para>
    ///
    /// <para>本类不是线程安全的：调用方（<c>SmtcService</c>）必须用同一把锁串行调用。</para>
    /// </summary>
    internal sealed class TrackChangeDetector
    {
        /// <summary>两个有效曲目时长相差超过这个值才认为换了版本（ms）。</summary>
        public const long DurationDeltaMs = 1000;

        private MediaObservation _notified;
        private bool _hasNotified;

        /// <summary>
        /// 处理一次媒体属性读取结果。返回 <see cref="MediaChangeKind.None"/> 表示不通知。
        /// </summary>
        public MediaChangeKind OnMedia(MediaObservation observed)
        {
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

            MediaChangeKind kind = metaChanged ? MediaChangeKind.Metadata
                                : durationChanged ? MediaChangeKind.Duration
                                : MediaChangeKind.None;

            // 已通知身份跟随最新观测；时长未知（0）时保留上一个有效值，避免 0→有效/有效→0 误判。
            _notified = new MediaObservation(title, artist, album, newDuration > 0 ? newDuration : oldDuration);
            _hasNotified = true;
            return kind;
        }

        /// <summary>切会话 / 会话消失 / 用户选中空会话：丢弃身份，下一次属性事件一定判 Metadata。</summary>
        public void Reset()
        {
            _notified = default;
            _hasNotified = false;
        }
    }
}
