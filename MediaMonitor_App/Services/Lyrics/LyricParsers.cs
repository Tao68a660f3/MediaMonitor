using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace MediaMonitor.Services
{
    /// <summary>
    /// 歌词解析器注册表：按扩展名把文件分派给对应的 <see cref="ILyricParser"/>。
    ///
    /// <para><see cref="Shared"/> 默认只注册 LRC；新增格式时注册进去即可，
    /// 匹配器的扫描扩展名会自动跟着变。读路径（<see cref="Resolve"/> / <see cref="Extensions"/>）
    /// 只看不可变快照，不加锁；注册是低频操作，用锁重建快照。</para>
    /// </summary>
    public sealed class LyricParserRegistry
    {
        private readonly object _sync = new object();
        private ILyricParser[] _parsers = Array.Empty<ILyricParser>();
        private string[] _extensions = Array.Empty<string>();

        /// <summary>全局默认注册表（LRC）</summary>
        public static LyricParserRegistry Shared { get; } = CreateShared();

        /// <summary>当前支持的全部扩展名（带点，快照）</summary>
        public IReadOnlyList<string> Extensions => Volatile.Read(ref _extensions);

        /// <summary>注册解析器；同扩展名时后注册的优先。空/重复扩展名会去重。</summary>
        public void Register(ILyricParser parser)
        {
            if (parser == null) throw new ArgumentNullException(nameof(parser));

            string[] own = (parser.Extensions ?? Array.Empty<string>())
                .Select(NormalizeExtension)
                .Where(e => e.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (own.Length == 0)
                throw new ArgumentException("歌词解析器必须声明至少一个扩展名", nameof(parser));

            lock (_sync)
            {
                var next = new ILyricParser[_parsers.Length + 1];
                Array.Copy(_parsers, next, _parsers.Length);
                next[next.Length - 1] = parser;

                var all = next.SelectMany(p => p.Extensions ?? Array.Empty<string>())
                              .Select(NormalizeExtension)
                              .Where(e => e.Length > 0)
                              .Distinct(StringComparer.OrdinalIgnoreCase)
                              .ToArray();

                // 先写 parsers 再写 extensions：读方看到新扩展名时一定能 Resolve 到解析器
                Volatile.Write(ref _parsers, next);
                Volatile.Write(ref _extensions, all);
            }
        }

        /// <summary>按扩展名找解析器；找不到返回 null（该文件会被跳过，不会影响其它候选）。</summary>
        public ILyricParser? Resolve(string? path)
        {
            string ext = NormalizeExtension(Path.GetExtension(path ?? ""));
            if (ext.Length == 0) return null;

            ILyricParser[] snapshot = Volatile.Read(ref _parsers);
            for (int i = snapshot.Length - 1; i >= 0; i--)   // 后注册优先
            {
                var parser = snapshot[i];
                if (parser.Extensions == null) continue;
                if (parser.Extensions.Any(e => string.Equals(NormalizeExtension(e), ext, StringComparison.OrdinalIgnoreCase)))
                    return parser;
            }
            return null;
        }

        /// <summary>统一成 ".xxx"（小写），非法输入返回空串。</summary>
        public static string NormalizeExtension(string? ext)
        {
            if (string.IsNullOrWhiteSpace(ext)) return "";
            ext = ext.Trim().ToLowerInvariant();
            return ext.StartsWith(".", StringComparison.Ordinal) ? ext : "." + ext;
        }

        private static LyricParserRegistry CreateShared()
        {
            var registry = new LyricParserRegistry();
            registry.Register(new LrcLyricParser());
            return registry;
        }
    }

    /// <summary>
    /// 歌词文本读取：BOM → 严格 UTF-8 → GB18030 回退 → UTF-8 替换字符兜底。
    /// 老 .lrc 大量是 GBK/ANSI，直接 <c>File.ReadAllLines</c>（UTF-8）会整片乱码。
    /// </summary>
    internal static class LyricTextFile
    {
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly Encoding? Gb18030 = TryGetEncoding("GB18030");

        public static string[] ReadAllLines(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return Array.Empty<string>();

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Split(Encoding.UTF8, bytes, 3);

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Split(Encoding.Unicode, bytes, 2);

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Split(Encoding.BigEndianUnicode, bytes, 2);

            // 无 BOM：先按严格 UTF-8 试；失败再按中文老歌词最常见的 GB18030
            try
            {
                return Split(StrictUtf8, bytes, 0);
            }
            catch (DecoderFallbackException)
            {
                // fall through
            }

            if (Gb18030 != null)
            {
                try
                {
                    return Split(Gb18030, bytes, 0);
                }
                catch (DecoderFallbackException)
                {
                    // fall through
                }
            }

            return Split(Encoding.UTF8, bytes, 0);
        }

        private static string[] Split(Encoding encoding, byte[] bytes, int offset)
        {
            string text = encoding.GetString(bytes, offset, bytes.Length - offset);
            return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }

        private static Encoding? TryGetEncoding(string name)
        {
            try { return Encoding.GetEncoding(name); }
            catch { return null; }   // 未注册 CodePagesProvider 时（如自测工程）静默放弃
        }
    }

    /// <summary>
    /// LRC 解析器：逐行时间戳、逐字标签、翻译行、<c>[offset:N]</c> 头标签。
    ///
    /// <para>本类是从原 <see cref="LyricService"/> 原样迁出的解析逻辑（行为不变，
    /// 由自测 R16 守着"空行照发 / 翻译合并 / offset 平移"）。</para>
    /// <para>解析器本身无状态，可并发调用；返回的 <see cref="LyricParseResult.Lines"/>
    /// 是本次解析独占的列表，交给 <see cref="LyricService"/> 原子发布。</para>
    /// </summary>
    public sealed class LrcLyricParser : ILyricParser
    {
        public string Name => "LRC";

        public IReadOnlyList<string> Extensions { get; } = new[] { ".lrc" };

        // LRC 头部 offset 标签：[offset:N]（毫秒，可带 +/-，允许空格与大小写差异）
        // 这里只负责取出文件原值，符号语义（负值 = 歌词偏快、需延后）见 ApplyOffset
        private static readonly Regex OffsetRegex =
            new Regex(@"^\s*\[offset\s*:\s*(?<v>[+-]?\d+)\s*\]\s*$",
                      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // 行内逐字标签：[00:00.00]字 / <00:00.00>字
        private static readonly Regex WordRegex =
            new Regex(@"[\[\<](?<t>\d{2,}:\d{2}\.\d{2,3})[\]\>](?<w>[^\[\<]*)",
                      RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>预处理后的逐字词：时间已经换算成毫秒，后续只做数值运算。</summary>
        private sealed class PreparedWord
        {
            public long TimeMs;
            public string Word = "";
        }

        /// <summary>
        /// 预处理后的一行 LRC：行时间标签已全部换算成毫秒（可能多个，表示同一句在多个时间重复），
        /// 逐字时间同样是毫秒；译文已按“紧邻上一行 + 时间标签完全相同”合并好。
        /// </summary>
        private sealed class PreparedLine
        {
            public long[] TimesMs = Array.Empty<long>();
            public string Content = "";
            public string Translation = "";
            public List<PreparedWord>? Words;
        }

        public LyricParseResult Parse(string path)
        {
            string[] raw = LyricTextFile.ReadAllLines(path);

            // --- 头部 offset 标签预扫描：[offset:+/-毫秒] ---
            int offsetMs = ParseHeaderOffset(raw);

            // 第 1 步（预处理）：整份文件的行时间标签 / 逐字标签统一换算成 long 毫秒，
            // 并在数值层面完成“多行时间标签展开”与“译文外挂”。
            List<PreparedLine> prepared = PrepareLines(raw);

            // 第 2 步：展开成模型行（一个行时间数值 → 一条 LyricLine）
            var lines = new List<LyricLine>();

            foreach (PreparedLine p in prepared)
            {
                long originMs = p.TimesMs[0];

                foreach (long timeMs in p.TimesMs)
                {
                    var line = new LyricLine
                    {
                        Time = FromMilliseconds(timeMs),
                        Content = p.Content,
                        Translation = p.Translation
                    };

                    if (p.Words != null)
                    {
                        // 逐字时间按“相对第一个行时间标签的偏移”平移，重复出现处的逐字节奏一致
                        long wordShiftMs = timeMs - originMs;
                        foreach (PreparedWord w in p.Words)
                        {
                            line.Words.Add(new WordInfo
                            {
                                Time = FromMilliseconds(w.TimeMs + wordShiftMs),
                                Word = w.Word
                            });
                        }
                    }

                    lines.Add(line);
                }
            }

            // --- 头部 [offset:N] 标签：整体平移时间轴（新时间 = 标签时间 - offset）---
            ApplyOffset(lines, offsetMs);

            // 稳定排序：时间相同时保持文件顺序（多标签展开 / 同时间戳的并列行不会被互换）
            lines = lines.OrderBy(l => l.Time).ToList();

            return new LyricParseResult
            {
                Lines = lines,
                OffsetMs = offsetMs,
                ParserName = Name
            };
        }

        /// <summary>毫秒 → TimeSpan（整数 Tick，避免 double 换算）。</summary>
        private static TimeSpan FromMilliseconds(long ms)
            => TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond);

        /// <summary>
        /// 预处理整份文件：每一行先转成 <see cref="PreparedLine"/>（行时间 / 逐字时间全部是毫秒），
        /// 并在这里完成译文外挂——必须在展开多时间标签之前做，否则同一句的重复出现会破坏“紧邻上一行”。
        /// </summary>
        private static List<PreparedLine> PrepareLines(string[] raw)
        {
            var prepared = new List<PreparedLine>();

            foreach (string line in raw)
            {
                if (!TryPrepareLine(line, out PreparedLine current))
                    continue;

                PreparedLine? previous = (prepared.Count > 0) ? prepared[prepared.Count - 1] : null;

                // 译文外挂只认「紧邻上一行 + 行时间标签完全相同 + 本行无逐字标签」。
                // LRC 没有官方的翻译行语法，事实标准是“原文行 + 紧跟其后、时间戳完全相同的一行”。
                // 比较的是毫秒数值数组（SameTimes），不是字符串。
                if ((current.Words == null) && (previous != null) && SameTimes(previous.TimesMs, current.TimesMs))
                {
                    if (current.Content.Length == 0)
                        continue;                   // 同时间戳的空占位行：没有内容可展示，丢弃

                    if (previous.Translation.Length == 0)
                    {
                        previous.Translation = current.Content;
                        continue;
                    }

                    // 同一个时间戳只支持一个译文（模型只有一个 Translation 槽）。
                    // 一原文多译文之类的“同一时间戳多行”写法不在支持范围，多出来的直接丢弃。
                    continue;
                }

                prepared.Add(current);
            }

            return prepared;
        }

        /// <summary>
        /// 把一行原始 LRC 转成预处理结果：行首时间标签 → 毫秒数组，正文 → Content/Translation，
        /// 逐字标签 → <see cref="PreparedWord"/>（时间同样是毫秒）。行首没有时间标签返回 false。
        /// </summary>
        private static bool TryPrepareLine(string line, out PreparedLine prepared)
        {
            prepared = new PreparedLine();

            string text = line.Trim().TrimStart('\uFEFF');
            int pos = 0;

            // 第一个行时间标签：[mm:ss.xx] 或 <mm:ss.xx>（尖括号是历史文件的宽容写法）
            if (!TryReadTimeTag(text, ref pos, allowAngleBracket: true, out long firstMs))
                return false;

            var times = new List<long> { firstMs };

            // 后续行时间标签：只认方括号且必须紧邻（中间只允许空白），表示“同一句在多个时间重复”。
            // 增强型逐字标签是尖括号，即使紧贴行标签也不会被当成第二个行时间。
            while (TryReadTimeTag(text, ref pos, allowAngleBracket: false, out long moreMs))
            {
                if (!times.Contains(moreMs)) times.Add(moreMs);   // 同一行重复写同一个时间：去重
            }

            // 归一化成时间顺序：反序标签（[01:00][00:10]）也按最早时间当锚点，
            // 这样逐字相对平移量不会为负（即使文件没有 [offset]，逐字时间也不会被算成负数）。
            times.Sort();

            string body = text.Substring(pos).Trim();
            prepared.TimesMs = times.ToArray();

            var wordMatches = WordRegex.Matches(body);

            if (wordMatches.Count > 0) // 逐字模式
            {
                var words = new List<PreparedWord>();

                // 修复首字丢失：第一个标签前若有文字，它从本行最早的行时间标签开始
                string headText = body.Substring(0, wordMatches[0].Index).Trim();
                if (headText.Length > 0)
                    words.Add(new PreparedWord { TimeMs = prepared.TimesMs[0], Word = headText });

                foreach (Match w in wordMatches)
                {
                    if (TryParseMilliseconds(w.Groups["t"].Value, out long wordMs))
                        words.Add(new PreparedWord { TimeMs = wordMs, Word = w.Groups["w"].Value });
                }

                prepared.Words = words;
                prepared.Content = string.Join("", words.Select(x => x.Word)).Trim();
                return true;
            }

            // 检测 " / " 分隔符（空格-斜杠-空格），区分原文和翻译（文件内一对一，不跨行）
            int splitIdx = body.IndexOf(" / ", StringComparison.Ordinal);
            if (splitIdx > 0)
            {
                prepared.Content = body.Substring(0, splitIdx).Trim();
                prepared.Translation = body.Substring(splitIdx + 3).Trim();
            }
            else
            {
                prepared.Content = body.Trim();
            }

            return true;
        }

        /// <summary>
        /// 尝试从 <paramref name="pos"/> 处读一个行时间标签（容忍标签前的空白），读到就换算成毫秒并前移。
        /// <paramref name="allowAngleBracket"/> 只在读第一个标签时为 true（兼容 &lt;mm:ss.xx&gt;）；
        /// 后续标签必须是方括号，避免把增强型逐字标签当成第二行时间。读不到时 <paramref name="pos"/> 不变。
        /// </summary>
        private static bool TryReadTimeTag(string text, ref int pos, bool allowAngleBracket, out long ms)
        {
            ms = 0;
            int start = pos;

            while ((pos < text.Length) && char.IsWhiteSpace(text[pos])) pos++;
            if (pos >= text.Length) { pos = start; return false; }

            char open = text[pos];
            char close;
            if (open == '[') close = ']';
            else if (allowAngleBracket && (open == '<')) close = '>';
            else { pos = start; return false; }

            int end = text.IndexOf(close, pos + 1);
            if (end < 0) { pos = start; return false; }

            if (!TryParseMilliseconds(text.Substring(pos + 1, end - pos - 1), out ms))
            {
                pos = start;
                return false;
            }

            pos = end + 1;
            return true;
        }

        /// <summary>
        /// 把 <c>mm:ss</c> / <c>mm:ss.ff</c> / <c>mm:ss.fff</c> 换算成毫秒（数值）。
        /// 分钟允许超过 59（长曲/现场版，如 <c>62:15.00</c>），秒必须在 0~59；与当前区域设置无关。
        /// </summary>
        private static bool TryParseMilliseconds(string tag, out long ms)
        {
            ms = 0;
            if (string.IsNullOrEmpty(tag)) return false;

            int colon = tag.IndexOf(':');
            if ((colon <= 0) || (colon == (tag.Length - 1))) return false;

            if (!int.TryParse(tag.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
                return false;

            ReadOnlySpan<char> rest = tag.AsSpan(colon + 1);
            int dot = rest.IndexOf('.');
            ReadOnlySpan<char> secondSpan = (dot < 0) ? rest : rest[..dot];

            if (!int.TryParse(secondSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
                return false;
            if (seconds > 59) return false;

            long fractionMs = 0;

            if (dot >= 0)
            {
                ReadOnlySpan<char> fraction = rest[(dot + 1)..];
                if ((fraction.Length == 0) || (fraction.Length > 3)) return false;   // LRC 时间精度只到毫秒

                long part = 0;
                foreach (char ch in fraction)
                {
                    if ((ch < '0') || (ch > '9')) return false;
                    part = (part * 10) + (ch - '0');
                }
                for (int i = fraction.Length; i < 3; i++) part *= 10;                // 补齐到毫秒

                fractionMs = part;
            }

            ms = ((long)minutes * 60 + seconds) * 1000 + fractionMs;
            return true;
        }

        /// <summary>判断一行是否以行时间标签开头（头部 offset 预扫描用来确定“已进入歌词正文”）。</summary>
        private static bool LooksLikeTimedLine(string line)
        {
            int pos = 0;
            return TryReadTimeTag(line.Trim().TrimStart('\uFEFF'), ref pos, allowAngleBracket: true, out _);
        }

        /// <summary>两组行时间标签（毫秒数值）是否完全相同：顺序 + 数值都一致。</summary>
        private static bool SameTimes(long[] a, long[] b)
        {
            if (a.Length != b.Length) return false;

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// 预扫描歌词文件头部，取第一个有效的 [offset:N] 标签（毫秒，支持 +/-、空格与大小写）。
        /// 只扫描到第一个带时间戳的歌词行为止，避免把正文里的 [offset:..] 误当标签；
        /// 无标签、标签在正文中或数值非法时返回 0（即不偏移）。
        /// 返回值是文件里写的【原始】数值（不取反），真正的时间平移在 ApplyOffset 里完成。
        /// </summary>
        private static int ParseHeaderOffset(string[] raw)
        {
            foreach (string line in raw)
            {
                string trimmed = line.Trim().TrimStart('\uFEFF');
                if (LooksLikeTimedLine(trimmed)) break;   // 已进入歌词正文，停止扫描

                var m = OffsetRegex.Match(trimmed);
                if (m.Success && int.TryParse(m.Groups["v"].Value, out int v))
                    return v;                                // 只认第一个有效标签
            }
            return 0;
        }

        /// <summary>
        /// 应用 LRC 头部 [offset:N] 标签：把每一行（含行内逐字）的时间整体平移。
        ///
        /// <para>符号语义（Negative = 歌词比音频"快"，即唱早了，需要整体【延后】）：</para>
        /// <para>N &lt; 0 → 歌词偏快 → 时间 +|N|（延后）；N &gt; 0 → 歌词偏慢 → 时间 -N（提前）。</para>
        /// <para>统一写成：新时间 = 标签时间 - offset。</para>
        ///
        /// <para>额外保护 1：若某行平移后会落到 0ms 之前，则只把【该行】的平移量收敛到
        /// "让该行正好从 0ms 起"，行内逐字共用同一平移量；否则 <c>(uint)</c> 强转会变成
        /// 约 42.9 亿 ms 污染硬件。</para>
        /// <para>额外保护 2：逐字时间不会低于本行起点（自然也不会为负）。源文件里个别词早于行首属于
        /// 异常轴，平移后只把这些词钳到行起点，正常词的相对节奏完全不变。</para>
        /// </summary>
        private static void ApplyOffset(List<LyricLine> lines, int offsetMs)
        {
            if (offsetMs == 0 || lines.Count == 0) return;

            // 全程用 long 的 Tick 做整数运算：既没有 double 舍入误差，
            // 也避免 -offsetMs 在 int 域溢出。
            long shiftTicks = -(long)offsetMs * TimeSpan.TicksPerMillisecond;

            foreach (var l in lines)
            {
                long lineTicks = l.Time.Ticks;

                // 平移量默认取整轨偏移；若该行会被推到 0ms 之前，则只收敛本行到 0ms 起
                long deltaTicks = shiftTicks;
                if (lineTicks + deltaTicks < 0) deltaTicks = -lineTicks;

                if (deltaTicks == 0) continue;

                l.Time = TimeSpan.FromTicks(lineTicks + deltaTicks);

                // 行内逐字走同一个 deltaTicks，保证 (w.Time - line.Time) 的相对节奏不变；
                // 异常早于行首的词钳到行起点：本行被收敛到 0ms 时，旧写法会算出负 Ticks 污染下游。
                long lineStartTicks = l.Time.Ticks;
                foreach (var w in l.Words)
                {
                    long wordTicks = w.Time.Ticks + deltaTicks;
                    w.Time = TimeSpan.FromTicks(wordTicks < lineStartTicks ? lineStartTicks : wordTicks);
                }
            }
        }
    }
}
