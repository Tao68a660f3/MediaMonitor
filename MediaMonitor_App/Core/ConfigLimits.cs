namespace MediaMonitor.Core
{
    /// <summary>
    /// **所有可调数值的合法范围（唯一事实源）**。
    ///
    /// <para>三处必须引用同一份定义，不许各写各的字面量：</para>
    /// <list type="number">
    /// <item><b>界面输入</b>：两个设置面板的 <c>LostFocus</c> 安检站（越界拉回）；</item>
    /// <item><b>落盘</b>：写配置前的钳位（防"输入框还没失焦就被别的控件触发了保存"）；</item>
    /// <item><b>运行期</b>：协议层 / 传输层真正使用前再钳一次（防手改 config 文件绕过界面）。</item>
    /// </list>
    ///
    /// <para>为什么集中：过去范围散落在两个面板 + 各消费方里，改一个（例如同步偏移从 ±1000
    /// 放宽到 ±3000）就要改五六处，必有一处漏掉 —— 而漏掉的往往是"运行期"那一处，
    /// 表现为"界面填得进去、config.json 也存下来了，但发出去的包还是旧值"。</para>
    ///
    /// <para>算法内部参数（JPEG 质量、延迟统计窗口大小等）不属于"设置值"，仍留在各自文件里。</para>
    /// </summary>
    public static class ConfigLimits
    {
        /// <summary>有符号整数区间（闭区间）。<see cref="Clamp"/> 在 Min &gt; Max 时按 Min 处理，不抛异常。</summary>
        public readonly record struct IntRange(int Min, int Max)
        {
            public int Clamp(int value) => value < Min ? Min : (value > Max ? Max : value);

            public bool Contains(int value) => (value >= Min) && (value <= Max);

            /// <summary>给 ToolTip / 日志用的 "min~max" 文本</summary>
            public override string ToString() => $"{Min}~{Max}";
        }

        // === 时间轴 / 同步包 ===

        /// <summary>
        /// 同步偏移(ms)：<b>正 = 提前发出，负 = 延后</b>，正负对称 ±3000。
        ///
        /// <para>两个协议共用同一范围：Legacy 的 <c>SyncCurrentOffsetMs</c>（0x11 同步包）
        /// 与新协议的 <c>SyncCurrentOffsetMs</c>（TIMELINE/STATE）。</para>
        /// <para>消费方：两个设置面板（<c>MainWindow.LegacySettings</c> / <c>MainWindow.NewSettings</c>）、
        /// <c>PackageMaster.SendSyncPacket</c>、<c>OffsetTimelineSource</c>。</para>
        /// </summary>
        public static readonly IntRange SyncOffsetMs = new(-3000, 3000);

        /// <summary>Legacy 同步包(0x11)发送间隔(ms)</summary>
        public static readonly IntRange LegacySyncIntervalMs = new(100, 30000);

        /// <summary>新协议时间轴推送间隔(ms)</summary>
        public static readonly IntRange NewSyncIntervalMs = new(50, 30000);

        /// <summary>
        /// 时间轴护栏 <c>MinGap</c> 的合法区间(ms)：实际取值
        /// <c>min(intervalMs, clamp(intervalMs/4, 本区间))</c> —— 永远不超过节拍本身。
        /// </summary>
        public static readonly IntRange TimelineMinGapMs = new(20, 250);

        // === 传输 ===

        /// <summary>串口波特率</summary>
        public static readonly IntRange BaudRate = new(1200, 4000000);

        /// <summary>TCP / UDP 端口号</summary>
        public static readonly IntRange Port = new(1, 65535);

        /// <summary>发送队列每帧 / 每包间隔(ms)，0 = 不节流</summary>
        public static readonly IntRange SendFrameIntervalMs = new(0, 200);

        // === 歌词排版（Legacy 面板）===

        /// <summary>屏幕显示行数上限</summary>
        public static readonly IntRange LineLimit = new(1, 20);

        /// <summary>歌词行偏移（正 = 提前 / 负 = 延后）</summary>
        public static readonly IntRange LyricOffsetMs = new(-10000, 10000);

        /// <summary>逻辑帧周期(ms)：界面已折叠（预留项），保留范围以便将来启用</summary>
        public static readonly IntRange FrameIntervalMs = new(20, 1000);

        // === 延迟测试 ===

        /// <summary>「测延迟」连续无回包的停止超时(ms)</summary>
        public static readonly IntRange LatencyTimeoutMs = new(1000, 120000);

        /// <summary>「测延迟」等待告警阈值(ms)：实际取值还会被"停止超时"再夹一次</summary>
        public static readonly IntRange LatencyWarnMs = new(500, 120000);
    }
}
