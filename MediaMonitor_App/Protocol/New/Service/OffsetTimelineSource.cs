using System;
using MediaMonitor.Core;

namespace MediaMonitor.Protocol.New.Service
{
    /// <summary>
    /// 时间轴同步偏移包装：把上报位置整体**前移** <c>offsetMs</c>（正值 = 提前发出），
    /// 用来补偿"PC 发出 → ESP32 收到"的单向延迟，对应配置项 <c>SyncCurrentOffsetMs</c>。
    ///
    /// <para>两条规则与 Legacy <c>PackageMaster.SendSyncPacket</c> 完全一致：</para>
    /// <list type="number">
    /// <item><b>位置 0 不加偏移</b>：0ms 是硬件端的"起点锚点"，正偏移会造出 0→10ms 的假进度，
    ///       负偏移会吃掉真实进度细节；</item>
    /// <item><b>只有播放中才加偏移</b>：暂停 / 停止时透传真实进度，
    ///       否则硬件端位置会被钉在偏移量上（暂停→恢复会看到一次回跳）。</item>
    /// </list>
    ///
    /// <para>算法本身不碰：只改 <see cref="TimelineSnapshot.Position"/>；跳变判定
    /// （<see cref="TimelinePump.SeekThresholdMs"/>）在 <see cref="TimelinePump"/> 里按偏移后的位置比较。</para>
    ///
    /// <para>纯逻辑、不依赖 WPF，因此自测工程直接链接本文件（见 Tests/NewProtocolSelfTest）。</para>
    /// </summary>
    public sealed class OffsetTimelineSource : ITimelineSource
    {
        private readonly ITimelineSource _inner;
        private readonly int _offsetMs;

        public OffsetTimelineSource(ITimelineSource inner, int offsetMs)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));

            // 运行期钳位（界面 / 落盘 / 这里三处共用 ConfigLimits.SyncOffsetMs = ±3000）：
            // 手改 config 文件绕过界面时也不会把进度推到离谱的位置。
            _offsetMs = ConfigLimits.SyncOffsetMs.Clamp(offsetMs);
        }

        /// <summary>当前偏移量（ms）</summary>
        public int OffsetMs => _offsetMs;

        public TimelineSnapshot? GetSnapshot()
        {
            TimelineSnapshot? s = _inner.GetSnapshot();
            if ((s == null) || (_offsetMs == 0))
            {
                return s;
            }

            // 规则 ②：暂停 / 停止 / Changing 等非播放态不加偏移（防硬件端位置漂移）
            if (!s.Value.IsPlaying)
            {
                return s;
            }

            double rawMs = s.Value.Position.TotalMilliseconds;

            // 规则 ①：0ms 是起点锚点，不透传任何偏移
            if (rawMs <= 0)
            {
                return s;
            }

            double posMs = rawMs + _offsetMs;
            if (posMs < 0)
            {
                posMs = 0;                                   // 负偏移不产生负进度
            }

            return s.Value with { Position = TimeSpan.FromMilliseconds(posMs) };
        }
    }
}
