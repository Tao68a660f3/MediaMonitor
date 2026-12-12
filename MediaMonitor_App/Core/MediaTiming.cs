namespace MediaMonitor.Core
{
    /// <summary>
    /// **跨类共享的时间语义（唯一事实源）**。
    ///
    /// <para>这里只放"多个模块必须用同一个值"的时间常量；只服务单个类的局部节奏
    /// （封面重试间隔、按键注入间隔、串口扫描周期等）仍留在各自文件里，但必须有名字。</para>
    ///
    /// <para>为什么集中：过去 Legacy 的 Seek 阈值写死 1500、新协议又定义一份
    /// <c>SeekThresholdMs</c>，两处一旦改得不一致，同一首歌在两个协议下的
    /// "立即补发时间轴"行为就会不同，而且很难发现。</para>
    /// </summary>
    internal static class MediaTiming
    {
        /// <summary>
        /// 进度跳变（Seek / 换曲）判定阈值（ms）：相邻两次采样之间的差值。
        /// <para>Legacy <c>PackageMaster</c> 的 0x11 补发与新协议 <c>TimelinePump</c> 共用。
        /// 它是"媒体进度"的差，不是等待/超时时间。</para>
        /// </summary>
        public const double SeekThresholdMs = 1500.0;

        /// <summary>
        /// 10ms 轮询/帧节拍：Legacy 帧循环、新协议会话心跳、时间轴定时器、发送调度器空闲等待共用。
        /// <para>它只是"醒来检查"的节奏，不是发包间隔；真正节流由各自的配置决定。</para>
        /// </summary>
        public const int PollIntervalMs = 10;
    }
}
