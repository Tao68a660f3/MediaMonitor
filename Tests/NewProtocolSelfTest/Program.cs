using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaMonitor.Core;
using MediaMonitor.Protocol.New.Codec;
using MediaMonitor.Protocol.New.Service;
using MediaMonitor.Protocol.New.Transport;
using MediaMonitor.Services;
using MediaMonitor.Tools;
using NewProtocolSelfTest;

/// <summary>
/// New Protocol V1.2 编解码层自测（实施计划 §4.2）。
/// 与 C 侧 ref_c/tests/np_selftest.c 使用同一批附录 A 向量：
/// 两侧都 PASS 且编码结果逐字节相同，才说明"大端 / CRC 参数 / CRC 覆盖范围"三件事没写错。
/// </summary>
internal static class Program
{
    private static int _pass;
    private static int _fail;

    /// <summary>`--no-cover`：让封面资源以**空资源（FORMAT=0x00）**回应（§11 的"没有封面"路径，回归用）</summary>
    private static bool _emptyCover;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}");
        if (ok) { _pass++; } else { _fail++; }
    }

    private static (List<NpFrame> Frames, NpStreamParser Parser) Run(byte[] data, int chunk = 0)
    {
        var parser = new NpStreamParser();
        var frames = new List<NpFrame>();
        parser.FrameReceived += f => frames.Add(f);

        if (chunk <= 0)
        {
            parser.Feed(data);
        }
        else
        {
            for (int off = 0; off < data.Length; off += chunk)
            {
                parser.Feed(data.AsSpan(off, Math.Min(chunk, data.Length - off)));
            }
        }
        return (frames, parser);
    }

    private static bool Matches(NpFrame f, NpVector v)
    {
        return f.Version == v.Version &&
               f.Flags == v.Flags &&
               f.Type == v.Type &&
               f.Code == v.Code &&
               f.HeaderLen == NpConstants.HeaderLenFixed &&
               f.PayloadLen == v.PayloadLen &&
               f.Sequence == v.Sequence &&
               f.SessionId == v.SessionId &&
               f.RequestId == v.RequestId &&
               f.Payload.Span.SequenceEqual(v.Payload);
    }

    private static byte[] BogusHeader(byte headerLen, uint payloadLen)
    {
        byte[] b = new byte[NpConstants.HeaderLenFixed];
        b[0] = NpConstants.Magic0;
        b[1] = NpConstants.Magic1;
        NpWriter.WriteU16(b.AsSpan(2), NpConstants.Version11);
        b[NpConstants.OffHeaderLen] = headerLen;
        NpWriter.WriteU32(b.AsSpan(NpConstants.OffPayloadLen), payloadLen);
        return b;
    }

    private static NpFrame MakeFrame(byte type, byte code, byte[] payload, uint sequence, uint sessionId, uint requestId, byte flags = 0)
    {
        return new NpFrame
        {
            Version = NpConstants.Version11,
            Flags = flags,
            Type = type,
            Code = code,
            HeaderLen = NpConstants.HeaderLenFixed,
            PayloadLen = (uint)payload.Length,
            Sequence = sequence,
            SessionId = sessionId,
            RequestId = requestId,
            Payload = payload
        };
    }

    /* ---------------- R1：CRC check value（规范 §4.1 / §12.1） ---------------- */
    private static void TestCrc()
    {
        byte[] s9 = Encoding.ASCII.GetBytes("123456789");

        Console.WriteLine("R1 CRC check values");
        Check("CRC16-CCITT-FALSE(\"123456789\") == 0x29B1", Crc16CcittFalse.Compute(s9) == 0x29B1);
        Check("CRC32(\"123456789\") == 0xCBF43926", Crc32Ieee.Compute(s9) == 0xCBF43926);
        Check("CRC32(\"\") == 0x00000000", Crc32Ieee.Compute(ReadOnlySpan<byte>.Empty) == 0x00000000);
        Check("CRC32(\"a\") == 0xE8B7BE43", Crc32Ieee.Compute(Encoding.ASCII.GetBytes("a")) == 0xE8B7BE43);

        uint st = Crc32Ieee.Init;
        st = Crc32Ieee.Update(st, s9.AsSpan(0, 4));
        st = Crc32Ieee.Update(st, s9.AsSpan(4, 5));
        Check("CRC32 分块续算 == 一次性计算", Crc32Ieee.Final(st) == 0xCBF43926);

        ushort c16 = Crc16CcittFalse.Update(Crc16CcittFalse.Init, s9.AsSpan(0, 4));
        c16 = Crc16CcittFalse.Update(c16, s9.AsSpan(4, 5));
        Check("CRC16 分块续算 == 一次性计算", c16 == 0x29B1);
    }

    /* ---------------- R2：解码附录 A 五条帧 ---------------- */
    private static void TestDecode()
    {
        Console.WriteLine("R2 解码附录 A 的五条帧");

        foreach (NpVector v in Vectors.All)
        {
            var (frames, parser) = Run(v.Bytes);
            Check($"{v.Name}: 解出 1 帧", frames.Count == 1);
            if (frames.Count == 1)
            {
                Check($"{v.Name}: 字段全部匹配（含 payload）", Matches(frames[0], v));
            }
            Check($"{v.Name}: framesOk=1 且 crcErrors=0", parser.Stats.FramesOk == 1 && parser.Stats.CrcErrors == 0);
        }
    }

    /* ---------------- R3：编码回环（与规范 hexdump 逐字节比对） ---------------- */
    private static void TestEncode()
    {
        Console.WriteLine("R3 编码回环（与规范 hexdump 逐字节比对）");

        byte[] dest = new byte[NpConstants.MaxFrameLen];
        foreach (NpVector v in Vectors.All)
        {
            NpFrame f = MakeFrame(v.Type, v.Code, v.Payload, v.Sequence, v.SessionId, v.RequestId, v.Flags);

            int n = NpEncoder.Encode(f, dest);
            string hex = Vectors.ToHex(dest.AsSpan(0, Math.Max(n, 0)));

            Check($"{v.Name}: 编码长度 == {v.Bytes.Length}", n == v.Bytes.Length);
            Check($"{v.Name}: 编码结果逐字节一致", n == v.Bytes.Length && dest.AsSpan(0, n).SequenceEqual(v.Bytes));

            Console.WriteLine($"        {v.Name,-14}{hex}");
        }
    }

    /* ---------------- R4：分片喂入（半包 / 任意切片） ---------------- */
    private static void TestChunked()
    {
        Console.WriteLine("R4 分片喂入（同一帧按 1/3/7 字节切片）");

        foreach (int chunk in new[] { 1, 3, 7 })
        {
            foreach (NpVector v in Vectors.All)
            {
                var (frames, _) = Run(v.Bytes, chunk);
                Check($"chunk={chunk} {v.Name}: 解出 1 帧且字段匹配",
                      frames.Count == 1 && Matches(frames[0], v));
            }
        }
    }

    /* ---------------- R5：误码与重同步（规范 §18.3） ---------------- */
    private static void TestResync()
    {
        Console.WriteLine("R5 误码与重同步");

        // (a) 前置垃圾字节（不含 MAGIC）
        {
            byte[] junk = { 0x00, 0x11, 0x22, 0xA5, 0x5A, 0x5A, 0x33 };
            var parser = new NpStreamParser();
            var frames = new List<NpFrame>();
            parser.FrameReceived += f => frames.Add(f);
            parser.Feed(junk);
            parser.Feed(Vectors.All[2].Bytes);      // TIMELINE
            Check("前置垃圾字节后仍能解出 TIMELINE", frames.Count == 1 && Matches(frames[0], Vectors.All[2]));
            Check("且发生了重同步计数", parser.Stats.Resyncs > 0);
        }

        // (b) 假 MAGIC + 非法 HEADER_LEN，随后是真帧
        {
            byte[] fake = { 0x5A, 0xA5, 0x01, 0x01, 0x00, 0x01, 0x01, 0x00 };
            var parser = new NpStreamParser();
            var frames = new List<NpFrame>();
            parser.FrameReceived += f => frames.Add(f);
            parser.Feed(fake);
            parser.Feed(Vectors.All[3].Bytes);      // MEDIA
            Check("假 MAGIC + 非法 HEADER_LEN 后仍能解出 MEDIA", frames.Count == 1 && Matches(frames[0], Vectors.All[3]));
            Check("非法头被计入 droppedBadLen", parser.Stats.DroppedBadLen > 0);
        }

        // (c) payload 内部含 5A A5 —— 证明"帧内不搜索 MAGIC"
        {
            byte[] pay = { 0x5A, 0xA5, 0x5A, 0xA5, 0xAA, 0x15, 0x00, 0x00 };
            byte[] frame = NpEncoder.EncodeToArray(MakeFrame(NpType.Lyrics, NpResCode.Data, pay, 9, 0x2A, 0))!;
            Check("payload 含 5A A5 的帧能正常编码", frame.Length == NpConstants.HeaderLenFixed + 8 + 2);

            var (frames, _) = Run(frame);
            Check("payload 含 5A A5 的帧能正常解码",
                  frames.Count == 1 && frames[0].PayloadLen == 8 && frames[0].Payload.Span.SequenceEqual(pay));
        }

        // (d) CRC 被篡改：丢帧但能恢复
        {
            byte[] bad = (byte[])Vectors.All[2].Bytes.Clone();
            bad[30] ^= 0xFF;

            var parser = new NpStreamParser();
            var frames = new List<NpFrame>();
            parser.FrameReceived += f => frames.Add(f);

            parser.Feed(bad);
            Check("CRC 不符的帧不被接受", frames.Count == 0);
            Check("CRC 错误被计数", parser.Stats.CrcErrors > 0);

            parser.Feed(Vectors.All[2].Bytes);
            Check("紧随其后的正确帧能解出", frames.Count == 1 && Matches(frames[0], Vectors.All[2]));
        }

        // (e) 非法 HEADER_LEN（0 / 超上限）
        {
            var parser = new NpStreamParser();
            var frames = new List<NpFrame>();
            parser.FrameReceived += f => frames.Add(f);

            parser.Feed(BogusHeader(0x00, 4));
            parser.Feed(BogusHeader(0xFF, 4));
            parser.Feed(Vectors.All[4].Bytes);      // ACK
            Check("非法 HEADER_LEN 被丢弃且随后帧正常", frames.Count == 1 && Matches(frames[0], Vectors.All[4]));
        }

        // (f) 非法 PAYLOAD_LEN（超 MaxPayloadLen）
        {
            var parser = new NpStreamParser();
            var frames = new List<NpFrame>();
            parser.FrameReceived += f => frames.Add(f);

            parser.Feed(BogusHeader((byte)NpConstants.HeaderLenFixed, 0x0000FFFF));
            parser.Feed(Vectors.All[0].Bytes);      // HELLO
            Check("非法 PAYLOAD_LEN 被丢弃且随后帧正常", frames.Count == 1 && Matches(frames[0], Vectors.All[0]));
        }

        // (g) 编码器拒绝非法入参（不产生半帧）
        {
            byte[] dest = new byte[NpConstants.MaxFrameLen];
            byte[] pay = { 1, 2, 3 };

            NpFrame bad1 = MakeFrame(0x01, 0x01, pay, 0, 0, 0);
            bad1 = new NpFrame
            {
                Version = bad1.Version, Flags = bad1.Flags, Type = bad1.Type, Code = bad1.Code,
                HeaderLen = 0x00, PayloadLen = bad1.PayloadLen, Sequence = 0, SessionId = 0, RequestId = 0,
                Payload = pay
            };
            Check("编码器拒绝 HEADER_LEN != 24", NpEncoder.Encode(bad1, dest) == 0);

            NpFrame bad2 = MakeFrame(0x01, 0x01, Array.Empty<byte>(), 0, 0, 0);
            bad2 = new NpFrame
            {
                Version = bad2.Version, Flags = bad2.Flags, Type = bad2.Type, Code = bad2.Code,
                HeaderLen = NpConstants.HeaderLenFixed, PayloadLen = 8, Sequence = 0, SessionId = 0, RequestId = 0,
                Payload = ReadOnlyMemory<byte>.Empty
            };
            Check("编码器拒绝 Payload 长度不足", NpEncoder.Encode(bad2, dest) == 0);

            NpFrame ok = MakeFrame(0x01, 0x01, Array.Empty<byte>(), 0, 0, 0);
            Check("编码器拒绝输出缓冲不足", NpEncoder.Encode(ok, dest.AsSpan(0, 10)) == 0);
        }
    }

    /* ---------------- R6：粘包 —— 多帧一次喂入 ---------------- */
    private static void TestSticky()
    {
        Console.WriteLine("R6 粘包（五条帧一次性喂入）");

        var all = new List<byte>();
        foreach (NpVector v in Vectors.All)
        {
            all.AddRange(v.Bytes);
        }

        var (frames, parser) = Run(all.ToArray());

        Check("一次喂入解出 5 帧", frames.Count == 5);
        bool ok = frames.Count == Vectors.All.Length;
        for (int i = 0; ok && i < frames.Count; i++)
        {
            ok = Matches(frames[i], Vectors.All[i]);
        }
        Check("5 帧顺序与内容全部正确", ok);
        Check("解析器无报错统计", parser.Stats.CrcErrors == 0 && parser.Stats.DroppedBadLen == 0);
    }

    /* ---------------- 端到端握手（PC ↔ Python mock，对端跑真 C 代码） ---------------- */

    /// <summary>TCP 端到端：dotnet run -- --tcp 127.0.0.1:9100</summary>
    private static async Task<int> TcpHandshakeDemo(string hostPort)
    {
        string[] parts = hostPort.Split(':');
        string host = parts[0];
        int port = (parts.Length > 1) ? int.Parse(parts[1]) : 9100;

        Console.WriteLine($"[demo] 连接 {host}:{port} ...");

        using var tcp = new TcpTransport(host, port);
        return await HandshakeDemo($"TCP {host}:{port}", tcp, () => tcp.ConnectAsync(3000));
    }

    /// <summary>
    /// COM 端到端：dotnet run -- --com COM22 [115200]
    /// （mock 开在**配对的那一端**，例如 com0com 的 COM22↔COM23：上位机 COM22、mock COM23）
    /// </summary>
    private static async Task<int> ComHandshakeDemo(string portName, int baud)
    {
        Console.WriteLine($"[demo] 打开串口 {portName} @ {baud} ...（mock 请用配对的那一端）");

        using var com = new SerialTransport();
        return await HandshakeDemo($"COM {portName}@{baud}", com, () =>
        {
            bool ok = com.Connect(portName, baud, out string? err);
            if (!ok)
            {
                Console.WriteLine($"[demo] 打开串口失败：{err}");
            }
            return Task.FromResult(ok);
        });
    }

    /// <summary>传输无关的 P3/P4/P5 端到端验收（TCP 与 COM 共用同一份逻辑）</summary>
    private static async Task<int> HandshakeDemo(string label, INewTransport transport, Func<Task<bool>> connect)
    {
        /* ---- P4：准备资源数据源（歌词池走真实的 LyricService 解析）---- */
        string lrcDir = Path.Combine(Path.GetTempPath(), "np_lrc_test");
        Directory.CreateDirectory(lrcDir);
        File.WriteAllText(Path.Combine(lrcDir, "测试歌手 - 测试歌曲.lrc"),
            "[offset:-200]\n[00:00.50]第一行歌词\n[00:02.00]\n[00:03.00]第二行歌词\n[00:06.00]第三行歌词\n",
            new UTF8Encoding(false));

        var lyrics = new LyricService { LyricFolder = lrcDir };
        lyrics.LoadAndParse("测试歌曲", "测试歌手", "测试专辑");
        Console.WriteLine($"[demo] 歌词解析：{lyrics.Lines.Count} 行（文件 offset 标签={lyrics.CurrentOffsetMs}ms）");

        byte[] coverJpeg = MakeTestCoverJpeg(256, forceTestPattern: false);
        Console.WriteLine($"[demo] 合成测试封面：{coverJpeg.Length} 字节");

        using var scheduler = new NewSendScheduler(transport, frameIntervalMs: 5);
        scheduler.Start();
        using var session = new SessionManager(scheduler);
        var parser = new NpStreamParser();
        var control = new ControlReceiver(session,
            cmd => Console.WriteLine($"[demo] 收到 CONTROL → 执行 Legacy 媒体键 0x{cmd:X2}"));
        var media = new MediaPublisher(session);
        using var pump = new TimelinePump(session, new FakeTimelineSource(), intervalMs: 500);
        using var latency = new LatencyManager(session) { WindowSize = 30, PingIntervalMs = 100 };

        // 资源发送：歌词用整份歌词池，封面按对端请求的尺寸/格式现做
        var resources = new ResourceSender(session, (type, w, h, fmt, q) =>
        {
            if (type == NpType.Lyrics)
            {
                byte[] data = LyricResourceBuilder.Build(lyrics, TimeSpan.FromSeconds(100), out int frames);
                Console.WriteLine($"[demo] 生成歌词资源：{data.Length} 字节 / {frames} 帧（Legacy 帧字节流）");
                return new NpResourceData(Crc32Ieee.Compute(data), data, 0, 0, 0);
            }

            if (_emptyCover && (type == NpType.AlbumCover))
            {
                // §11：模拟"这首没有封面" —— 上位机在 SMTC 无缩略图时就是这么回的：
                // **空资源（FORMAT=0x00 / TOTAL_SIZE=0）**，而不是 ACK(NOT_READY)。
                byte[] none = Array.Empty<byte>();
                Console.WriteLine("[demo] 本次按 --no-cover 回空资源（FORMAT=0x00）");
                return new NpResourceData(Crc32Ieee.Compute(none), none, (byte)NpResFormat.None, 0, 0);
            }

            NpResourceData? art = ArtworkResourceBuilder.Build(coverJpeg, w, h, fmt, q,
                                                               ArtworkFitMode.Fill, out string? err);
            if (art == null)
            {
                Console.WriteLine($"[demo] 封面构造失败：{err}");
            }
            else
            {
                Console.WriteLine($"[demo] 生成封面资源：{art.Data.Length} 字节 FORMAT=0x{art.Format:X2} {art.Width}×{art.Height}");
            }
            return art;
        }, chunkSize: 1024);

        transport.DataReceived += data => parser.Feed(data.Span);
        parser.FrameReceived += f =>
        {
            resources.OnFrame(f);                        // REQUEST / ACK（必须在会话层之前）
            if (session.OnFrame(f))
            {
                return;                                  // SYSTEM：会话层已处理
            }
            latency.OnFrame(f);                          // LATENCY_REQUEST / RESPONSE / END
            if (control.OnFrame(f))
            {
                return;                                  // CONTROL：已执行并回 ACK
            }
            Console.WriteLine($"[demo] 业务帧 T=0x{f.Type:X2} C=0x{f.Code:X2} len={f.PayloadLen}");
        };
        session.StateChanged += st =>
            Console.WriteLine($"[demo] 状态 -> {st}" + (st == ProtocolState.Active ? $"  SessionId=0x{session.SessionId:X8}" : string.Empty));
        transport.Disconnected += r => Console.WriteLine($"[demo] 链路断开: {r}");

        if (!await connect())
        {
            Console.WriteLine($"[demo] {label} 连接失败（mock 没在跑？）");
            return 4;
        }

        Console.WriteLine($"[demo] {label} 已连接，发起 HELLO");
        session.LinkUp();

        // ---- 阶段 1：握手 ----
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 8000)
        {
            session.Tick();
            await Task.Delay(10);
            if (session.State == ProtocolState.Active)
            {
                await scheduler.WaitDrainedAsync(500);
                break;
            }
        }

        bool handshakeOk = (session.State == ProtocolState.Active) && (session.SessionId != 0);
        Console.WriteLine(handshakeOk
            ? $"[demo] === 握手成功，SessionId=0x{session.SessionId:X8} ==="
            : "[demo] === 握手失败 ===");

        if (!handshakeOk)
        {
            return 5;
        }

        // ---- 阶段 2（P3）：会话建立后立即推元数据 + 启动时间轴 ----
        // 顺序很重要：先 PublishNow() 补发首帧，再 Start() 进入常规节拍，
        // 否则 Start() 的首次触发会与 PublishNow() 撞在一起（重复一帧）。
        media.Publish("测试歌曲", "测试歌手", "测试专辑");
        pump.PublishNow();
        pump.Start();
        Console.WriteLine("[demo] 已推送 MEDIA + 启动 TIMELINE；等待对端（mock）拉取歌词与封面...");

        // 同曲目重复 MEDIA：故意在第一份资源还在传时再发一次，
        // 验证 mock 不会 Reset/重排，而是等排空后重问；第二次请求应命中 KNOWN_SHA64 → ACK(NOT_MODIFIED)。
        await Task.Delay(20);
        media.Publish("测试歌曲", "测试歌手", "测试专辑");
        Console.WriteLine("[demo] 已推送同曲目重复 MEDIA（验证缓存命中）...");

        await Task.Delay(11700);

        // 切歌：元数据更新 + 时间轴立即补发；若还有资源在途则 ABORT（规范 §9.7 / N-13）
        resources.AbortCurrent("切歌：资源作废");
        media.Publish("第二首歌", "另一个歌手", "另一张专辑");
        await Task.Delay(2500);

        pump.Stop();
        await scheduler.WaitDrainedAsync(1500);

        // ---- 阶段 3（P5）：延迟测量（PC 发起，mock 作为应答方）----
        Console.WriteLine("[demo] 开始延迟测量（30 样本 / 100ms 间隔）...");
        latency.StatsUpdated += s =>
        {
            if ((s.SampleCount % 10) == 0)
            {
                Console.WriteLine($"        样本 {s.SampleCount}: {s}");
            }
        };
        latency.Start();
        var swLat = Stopwatch.StartNew();
        while (latency.IsRunning && swLat.ElapsedMilliseconds < 8000)
        {
            await Task.Delay(50);
        }
        latency.Stop();
        await scheduler.WaitDrainedAsync(500);
        Console.WriteLine($"[demo] P5 统计: {latency.LastStats} 结束原因='{latency.LastEndReason}'");
        Console.WriteLine($"[demo] P5 计数: REQUEST={latency.StatRequestsSent} RESPONSE={latency.StatResponsesRecv}" +
                          $" 应答对端={latency.StatResponded} 超时={latency.StatTimeouts} 被抢占={latency.StatPreempted}");

        Console.WriteLine($"[demo] 结果: State={session.State} SessionId=0x{session.SessionId:X8} 对端能力=0x{(session.RemoteCaps?.Caps ?? 0):X8}");
        Console.WriteLine($"[demo] P3 统计: MEDIA={media.StatMediaTx} TIMELINE={pump.StatTimelineTx}(立即={pump.StatImmediateTx})" +
                          $" CONTROL={control.StatControlRx}(最后 0x{control.LastLegacyCmd:X2})");
        Console.WriteLine($"[demo] P4 统计: REQUEST={resources.StatRequests} 传输={resources.StatTransfers} 字节={resources.StatBytes}" +
                          $" NOT_READY={resources.StatNotReady} REJECTED={resources.StatRejected}" +
                          $" ABORT={resources.StatAborted} END_ACK失败={resources.StatAckFail}");
        Console.WriteLine($"[demo] 解析统计: 帧={parser.Stats.FramesOk} crc错={parser.Stats.CrcErrors} 发送帧={scheduler.SentFrames}");

        bool ok = session.IsActive &&
                  media.StatMediaTx >= 2 &&          // 首推 + 切歌
                  pump.StatTimelineTx >= 10 &&       // 15 秒 × 500ms ≈ 30 帧
                  control.StatControlRx >= 1 &&      // 收到 mock 的按键回控
                  resources.StatTransfers >= 1 &&    // 至少传了一份资源（歌词/封面）
                  (latency.LastStats?.SampleCount ?? 0) >= 30;   // 延迟测量满窗

        Console.WriteLine(ok
            ? "[demo] === P3/P4/P5 验收通过（实时数据 + 资源传输 + 回控 + 延迟测量）==="
            : "[demo] === 验收未通过 ===");
        return ok ? 0 : 6;
    }

    /* ---------------- 合成测试图（不依赖外部素材） ---------------- */

    /// <summary>合成一张封面测试图（渐变 + 文字）；<paramref name="forceTestPattern"/> 时输出 2×2 纯色 PNG</summary>
    private static byte[] MakeTestCoverJpeg(int size, bool forceTestPattern)
    {
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();

        using (DrawingContext dc = visual.RenderOpen())
        {
            if (forceTestPattern)
            {
                // 2×2：红 / 绿 / 蓝 / 白（用于校验 RGB565 字节序）
                dc.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 1, 1));
                dc.DrawRectangle(Brushes.Lime, null, new Rect(1, 0, 1, 1));
                dc.DrawRectangle(Brushes.Blue, null, new Rect(0, 1, 1, 1));
                dc.DrawRectangle(Brushes.White, null, new Rect(1, 1, 1, 1));
            }
            else
            {
                dc.DrawRectangle(new LinearGradientBrush(Colors.DarkOrange, Colors.MediumPurple, 45), null,
                                 new Rect(0, 0, size, size));

                var ft = new FormattedText("TEST", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                           new Typeface("Segoe UI"), size * 0.22, Brushes.White, 96);
                dc.DrawText(ft, new Point((size - ft.Width) / 2, (size - ft.Height) / 2));
            }
        }

        rtb.Render(visual);

        BitmapEncoder enc = forceTestPattern
            ? new PngBitmapEncoder()                       // 纯色校验必须无损
            : new JpegBitmapEncoder { QualityLevel = 90 };
        enc.Frames.Add(BitmapFrame.Create(rtb));

        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>演示用的假时间轴源：1 秒走 1 秒，100 秒循环</summary>
    private sealed class FakeTimelineSource : ITimelineSource
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();

        public TimelineSnapshot? GetSnapshot()
        {
            TimeSpan total = TimeSpan.FromSeconds(100);
            return new TimelineSnapshot(true, TimeSpan.FromSeconds(_sw.Elapsed.TotalSeconds % 100), total);
        }
    }

    /* ---------------- R9：封面 RGB565 出口（字节序 / 尺寸） ---------------- */

    private static void TestRgb565()
    {
        Console.WriteLine("R9 封面 RGB565 出口（字节序 / 尺寸）");

        byte[] png = MakeTestCoverJpeg(2, forceTestPattern: true);
        ArtworkImage? img = ArtworkProcessor.ProcessToRgb565(png, 2, 2);

        Check("R9 输出非 null 且尺寸 2×2", (img != null) && (img.Width == 2) && (img.Height == 2));
        if (img == null)
        {
            return;
        }

        Check("R9 字节数 = w×h×2 = 8", img.Data.Length == 8);

        string hex = string.Join(" ", img.Data.Select(b => b.ToString("X2")));
        Console.WriteLine($"        2×2 RGB565 字节: {hex}");

        // 期望（低字节在前、R 在高 5 位）：红 00 F8 / 绿 E0 07 / 蓝 1F 00 / 白 FF FF
        Check("R9 红 = 00 F8", (img.Data[0] == 0x00) && (img.Data[1] == 0xF8));
        Check("R9 绿 = E0 07", (img.Data[2] == 0xE0) && (img.Data[3] == 0x07));
        Check("R9 蓝 = 1F 00", (img.Data[4] == 0x1F) && (img.Data[5] == 0x00));
        Check("R9 白 = FF FF", (img.Data[6] == 0xFF) && (img.Data[7] == 0xFF));
    }

    /* ---------------- R10：时间轴同步偏移包装（SyncCurrentOffsetMs） ---------------- */

    /// <summary>固定快照的数据源（R10 用：不依赖 SMTC，也就没有时间漂移）</summary>
    private sealed class FixedTimelineSource : ITimelineSource
    {
        private readonly TimelineSnapshot? _snap;

        public FixedTimelineSource(TimelineSnapshot? snap) => _snap = snap;

        public TimelineSnapshot? GetSnapshot() => _snap;
    }

    private static void TestOffsetSource()
    {
        Console.WriteLine("R10 时间轴同步偏移（SyncCurrentOffsetMs）");

        var src = new FixedTimelineSource(new TimelineSnapshot(true, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(100)));

        var pass = new OffsetTimelineSource(src, 0).GetSnapshot();
        Check("偏移 0 → 位置不动", (pass is { } p0) && (Math.Abs(p0.Position.TotalMilliseconds - 10000) < 0.001));

        var lead = new OffsetTimelineSource(src, 250).GetSnapshot();
        Check("偏移 +250ms → 位置前移 250ms（提前发出）",
              (lead is { } p1) && (Math.Abs(p1.Position.TotalMilliseconds - 10250) < 0.001));
        Check("偏移不改变 IS_PLAYING / 总时长",
              (lead is { } p2) && p2.IsPlaying && (Math.Abs(p2.Duration.TotalMilliseconds - 100000) < 0.001));

        var negSrc = new FixedTimelineSource(new TimelineSnapshot(true, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(100)));
        var behind = new OffsetTimelineSource(negSrc, -500).GetSnapshot();
        Check("偏移 -500ms 且位置仅 100ms → 夹到 0（不出现负进度）",
              (behind is { } p3) && (p3.Position == TimeSpan.Zero));

        var none = new OffsetTimelineSource(new FixedTimelineSource(null), 100).GetSnapshot();
        Check("数据源为 null（无会话）→ 仍为 null（发包层据此不发时间轴）", none == null);

        // --- 与 Legacy PackageMaster.SendSyncPacket 对齐的两条规则 ---
        var pausedSrc = new FixedTimelineSource(new TimelineSnapshot(false, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(100)));
        var paused = new OffsetTimelineSource(pausedSrc, 250).GetSnapshot();
        Check("R10 暂停态不加偏移（防硬件端位置漂移）",
              (paused is { } p4) && (Math.Abs(p4.Position.TotalMilliseconds - 10000) < 0.001));

        var zeroSrc = new FixedTimelineSource(new TimelineSnapshot(true, TimeSpan.Zero, TimeSpan.FromSeconds(100)));
        var zero = new OffsetTimelineSource(zeroSrc, 250).GetSnapshot();
        Check("R10 位置 0 不加偏移（0ms = 起点锚点）",
              (zero is { } p5) && (p5.Position == TimeSpan.Zero));

        // --- 偏移量自身也钳位（ConfigLimits.SyncOffsetMs = ±3000）：正负都保护 ---
        Check("R10 偏移量钳位 +3000（正数保护）", new OffsetTimelineSource(src, 99999).OffsetMs == 3000);
        Check("R10 偏移量钳位 -3000（负数保护）", new OffsetTimelineSource(src, -99999).OffsetMs == -3000);
    }

    /* ---------------- R21：时间轴发包调度（伪时钟） ---------------- */

    /// <summary>伪时钟：完全可控，用于验证"间隔 / 护栏 / seek 判定"这类纯时间逻辑</summary>
    private sealed class ManualClock
    {
        public long Now { get; private set; }

        public void Advance(long ms) => Now += ms;
    }

    /// <summary>可编排的数据源：随时换快照 / 注入异常（验证 Tick 的异常隔离）</summary>
    private sealed class ScriptedTimelineSource : ITimelineSource
    {
        public TimelineSnapshot? Snapshot;
        public Exception? Fault;

        public TimelineSnapshot? GetSnapshot() => (Fault != null) ? throw Fault : Snapshot;
    }

    /// <summary>把会话推到 Active（不经真实握手：LinkUp 发 HELLO，再直接喂 SESSION_START）</summary>
    private static void ActivateSession(SessionManager session)
    {
        session.LinkUp();
        session.OnFrame(MakeFrame(NpType.System, NpSysCode.SessionStart,
                                  new byte[] { 0, 0, 0, 1 }, 1, 0, 0));
    }

    /// <summary>把 RecordingTransport 里按顺序攒下的字节解成帧（断言 MEDIA / TIMELINE 的先后）</summary>
    private static List<NpFrame> DecodeSent(RecordingTransport transport)
    {
        var parser = new NpStreamParser();
        var frames = new List<NpFrame>();
        parser.FrameReceived += f => frames.Add(f);

        foreach (byte[] b in transport.Sent)
        {
            parser.Feed(b);
        }
        return frames;
    }

    /// <summary>
    /// R21：时间轴发包调度（对齐 Legacy PackageMaster）。
    ///
    /// <para>回归的重点是"<b>1500ms 的 seek 阈值只在 ~10ms 的采样窗口内衡量</b>"：
    /// 旧实现拿它去比"距上一帧发出的差"，窗口 = intervalMs，于是间隔一超过 1.5s
    /// 就每帧都判 seek，实际节拍被钉死在 ~1.51s（用例 a 直接复现）。</para>
    /// </summary>
    private static void TestTimelineSchedule()
    {
        Console.WriteLine("R21 时间轴发包调度（伪时钟：节拍 / seek 判定 / 护栏补发 / 异常隔离 / MEDIA 顺序）");

        static TimelineSnapshot Snap(double ms, bool playing = true)
            => new TimelineSnapshot(playing, TimeSpan.FromMilliseconds(ms), TimeSpan.FromMinutes(10));

        /* (a) 大间隔不再被 1.5s 钉住：interval=3000 + 1x 播放 */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource();
            using var scheduler = new NewSendScheduler(new RecordingTransport(), frameIntervalMs: 0);
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            using var pump = new TimelinePump(session, src, intervalMs: 3000, nowMs: () => clock.Now);

            for (int t = 10; t <= 60000; t += 10)
            {
                clock.Advance(10);
                src.Snapshot = Snap(t);
                pump.TickOnce();
            }

            Check("R21a interval=3000/1x：60s 内 20 帧（旧实现会 39 帧）", pump.StatTimelineTx == 20);
            Check("R21a 全部按 Due 发送（seek 误判 = 0）",
                  (pump.StatSentDue == 20) && (pump.StatSentSeek == 0));
        }

        /* (b) 高倍速播放不误判 seek：interval=500 + 4x */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource();
            using var scheduler = new NewSendScheduler(new RecordingTransport(), frameIntervalMs: 0);
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            using var pump = new TimelinePump(session, src, intervalMs: 500, nowMs: () => clock.Now);

            for (int i = 0; i < 1000; i++)          // 1000 拍 = 10s 墙钟 = 40s 媒体进度（4x）
            {
                clock.Advance(10);
                src.Snapshot = Snap(i * 40);
                pump.TickOnce();
            }

            Check("R21b interval=500 + 4x：不误判 seek", pump.StatSentSeek == 0);
            Check("R21b 10s 内 20 帧（节拍不受倍速影响）", pump.StatTimelineTx == 20);
        }

        /* (c) 真正的跳变（拖动进度条）仍立即补发，之后回到正常节拍 */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource();
            using var scheduler = new NewSendScheduler(new RecordingTransport(), frameIntervalMs: 0);
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            using var pump = new TimelinePump(session, src, intervalMs: 3000, nowMs: () => clock.Now);

            clock.Advance(10);
            src.Snapshot = Snap(1000);
            pump.TickOnce();                                    // #1 Due（首帧）

            for (int t = 20; t <= 1000; t += 10)                // 正常播放到 1000ms
            {
                clock.Advance(10);
                src.Snapshot = Snap(t);
                pump.TickOnce();
            }

            clock.Advance(10);                                  // t = 1010
            src.Snapshot = Snap(6010);                          // +5010ms：跳到 6s 处
            pump.TickOnce();
            Check("R21c 跳变立即补发（Seek=1）",
                  (pump.StatTimelineTx == 2) && (pump.StatSentSeek == 1));

            for (int t = 1020; t <= 4010; t += 10)              // 继续播放到 t=4010（距 #2 满 3000ms）
            {
                clock.Advance(10);
                src.Snapshot = Snap(6010 + (t - 1010));
                pump.TickOnce();
            }
            Check("R21c 之后恢复 3000ms 节拍（Due=2，共 3 帧）",
                  (pump.StatTimelineTx == 3) && (pump.StatSentDue == 2) && (pump.StatSentSeek == 1));
        }

        /* (d) PublishNow 之后紧接的一拍不重复发（采样基线已推进） */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource();
            using var scheduler = new NewSendScheduler(new RecordingTransport(), frameIntervalMs: 0);
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            using var pump = new TimelinePump(session, src, intervalMs: 500, nowMs: () => clock.Now);

            clock.Advance(10);
            src.Snapshot = Snap(1000);
            pump.PublishNow();
            Check("R21d PublishNow 立即发一帧（Immediate=1）",
                  (pump.StatTimelineTx == 1) && (pump.StatImmediateTx == 1));

            clock.Advance(10);
            src.Snapshot = Snap(1010);
            pump.TickOnce();
            Check("R21d 紧接的一拍不重复发", pump.StatTimelineTx == 1);

            clock.Advance(500);                                 // 距上一帧 510ms
            src.Snapshot = Snap(1510);
            pump.TickOnce();
            Check("R21d 到点按 Due 发第二帧（没有假 seek）",
                  (pump.StatTimelineTx == 2) && (pump.StatSentDue == 1) && (pump.StatSentSeek == 0));
        }

        /* (e) 护栏只延后不丢弃：被拦下的即时帧由下一拍补发 */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource();
            using var scheduler = new NewSendScheduler(new RecordingTransport(), frameIntervalMs: 0);
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            using var pump = new TimelinePump(session, src, intervalMs: 500, nowMs: () => clock.Now);

            clock.Advance(10);
            src.Snapshot = Snap(1000);
            pump.PublishNow();                                  // #1

            clock.Advance(50);                                  // 距 #1 仅 50ms < MinGap(125)
            src.Snapshot = Snap(1050);
            pump.PublishNow();
            Check("R21e 护栏拦下：帧数仍为 1，并记一次延后",
                  (pump.StatTimelineTx == 1) && (pump.StatDeferredImmediate == 1));

            clock.Advance(80);                                  // now=140，距 #1 = 130ms ≥ 125
            src.Snapshot = Snap(1130);
            pump.TickOnce();
            Check("R21e 下一拍补发（Immediate=2）",
                  (pump.StatTimelineTx == 2) && (pump.StatImmediateTx == 2));
        }

        /* (f) 数据源抛异常不外泄（Timer 回调里的未捕获异常会直接带走进程） */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource();
            using var scheduler = new NewSendScheduler(new RecordingTransport(), frameIntervalMs: 0);
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            using var pump = new TimelinePump(session, src, intervalMs: 500, nowMs: () => clock.Now);

            clock.Advance(10);
            src.Snapshot = Snap(1000);
            pump.PublishNow();

            long tx = pump.StatTimelineTx;
            src.Fault = new InvalidOperationException("数据源炸了");
            Exception? leaked = null;
            try
            {
                clock.Advance(600);
                pump.TickOnce();
                pump.PublishNow();
            }
            catch (Exception ex)
            {
                leaked = ex;
            }

            Check("R21f 数据源异常被吞掉（不外泄）", leaked == null);
            Check("R21f 异常期间一帧都不发", pump.StatTimelineTx == tx);
        }

        /* (g) 切歌顺序：MEDIA 必须先于 TIMELINE（优先级 2 < 3，靠 HoldFor 让路） */
        {
            var clock = new ManualClock();
            var src = new ScriptedTimelineSource { Snapshot = Snap(1000) };
            var transport = new RecordingTransport();
            using var scheduler = new NewSendScheduler(transport, frameIntervalMs: 0);
            scheduler.Start();
            using var session = new SessionManager(scheduler);
            ActivateSession(session);
            var media = new MediaPublisher(session);
            using var pump = new TimelinePump(session, src, intervalMs: 500, nowMs: () => clock.Now);

            scheduler.WaitDrainedAsync(1000).GetAwaiter().GetResult();   // 排空 HELLO

            media.Publish("新歌", "新歌手", "新专辑");
            scheduler.WaitDrainedAsync(1000).GetAwaiter().GetResult();   // MEDIA 已上线
            int sentBefore = transport.Sent.Count;

            pump.HoldFor(30);                                   // 让 MEDIA 先占一个调度槽
            pump.PublishNow();
            Check("R21g 让路期间不发时间轴（改记为待补发）",
                  (pump.StatTimelineTx == 0) && (pump.StatDeferredImmediate == 1));

            clock.Advance(31);
            pump.TickOnce();
            scheduler.WaitDrainedAsync(1000).GetAwaiter().GetResult();

            var frames = DecodeSent(transport);
            int mediaIdx = frames.FindIndex(f => f.Type == NpType.Media);
            int timelineIdx = frames.FindIndex(f => f.Type == NpType.Timeline);

            Check("R21g MEDIA 在 TIMELINE 之前发出",
                  (mediaIdx >= 0) && (timelineIdx >= 0) && (mediaIdx < timelineIdx));
            Check("R21g 让路后时间轴确实补发了一帧",
                  (pump.StatTimelineTx == 1) && (transport.Sent.Count > sentBefore));
        }
    }

    /* ---------------- R11：配置容错 + 双配置文件（P6） ---------------- */

    private static string ConfigPath(string fileName)
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);

    private static void WriteConfig(string fileName, string json)
        => File.WriteAllText(ConfigPath(fileName), json, new UTF8Encoding(false));

    private static void TestConfig()
    {
        Console.WriteLine("R11 配置容错（config.json / config.new.json 各自独立）");

        const string newFile = "np_cfg_new_test.json";
        const string legacyFile = "np_cfg_legacy_test.json";

        try
        {
            /* (a) 文件不存在 → 全套默认值 */
            File.Delete(ConfigPath(newFile));
            var fresh = new ConfigService<NewProtocolConfig>(newFile).Current;
            Check("(a) 无文件 → New 默认（Com / COM3 / 115200 / 500ms）",
                  (fresh.TransportMode == NewTransportType.Com) && (fresh.ComPortName == "COM3") &&
                  (fresh.BaudRate == 115200) && (fresh.SyncIntervalMs == 500));
            Check("(a2) 无文件 → 媒体源默认隐藏已关闭会话（HideClosedSessions=true）",
                  fresh.HideClosedSessions);

            /* (b) 单项非法 → 只回退该项；未知键忽略；枚举可用字符串写 */
            WriteConfig(newFile, """
                {
                  // 注释与尾随逗号都应被容忍
                  "TransportMode": "Tcp",
                  "TcpRemotePort": 9200,
                  "SyncIntervalMs": "abc",
                  "SyncCurrentOffsetMs": 33,
                  "LyricFolder": "M:\\Lyrics_New",
                  "NoSuchKey": 123,
                }
                """);

            var mixed = new ConfigService<NewProtocolConfig>(newFile).Current;
            Check("(b1) 枚举写成字符串 TransportMode=Tcp 生效", mixed.TransportMode == NewTransportType.Tcp);
            Check("(b2) 合法项 TcpRemotePort / LyricFolder 生效",
                  (mixed.TcpRemotePort == 9200) && (mixed.LyricFolder == "M:\\Lyrics_New"));
            Check("(b3) 非法项 SyncIntervalMs 只回退自己（500），不牵连同文件其他项",
                  (mixed.SyncIntervalMs == 500) && (mixed.SyncCurrentOffsetMs == 33));
            Check("(b4) 未知键被忽略且不影响解析（ComPortName 仍是默认 COM3）", mixed.ComPortName == "COM3");

            /* (c) 键名大小写不敏感 */
            WriteConfig(newFile, "{ \"comportname\": \"COM9\", \"syncintervalms\": 750 }");
            var ci = new ConfigService<NewProtocolConfig>(newFile).Current;
            Check("(c) 键名大小写不敏感", (ci.ComPortName == "COM9") && (ci.SyncIntervalMs == 750));

            /* (d) 结构损坏 → 整体回退默认（只有这一种情况会整份丢弃） */
            WriteConfig(newFile, "{ \"SyncIntervalMs\": 750,  ");
            var broken = new ConfigService<NewProtocolConfig>(newFile).Current;
            Check("(d) JSON 结构损坏 → 整体回退默认", broken.SyncIntervalMs == 500);

            /* (e) 写盘 → 重新加载一致（WindowBounds 这类运行期字段不会丢） */
            var svc = new ConfigService<NewProtocolConfig>(newFile);
            svc.Current.ComPortName = "COM7";
            svc.Current.SyncIntervalMs = 250;
            svc.Current.WindowBounds = "100,120,520,850";
            svc.Current.HideClosedSessions = false;
            svc.Save();

            var reload = new ConfigService<NewProtocolConfig>(newFile).Current;
            Check("(e) 保存后重载一致（ComPortName / SyncIntervalMs / WindowBounds / HideClosedSessions）",
                  (reload.ComPortName == "COM7") && (reload.SyncIntervalMs == 250) &&
                  (reload.WindowBounds == "100,120,520,850") && !reload.HideClosedSessions);

            /* (f) Legacy 服务泛型化后行为不变 */
            File.Delete(ConfigPath(legacyFile));
            var legacy = new ConfigService(legacyFile);
            Check("(f1) 无文件 → Legacy 默认（Serial / 115200 / 高级模式）",
                  (legacy.Current.TransportMode == TransportType.Serial) &&
                  (legacy.Current.BaudRate == 115200) && legacy.Current.IsAdvancedMode);

            legacy.Current.SerialPortName = "COM11";
            legacy.Update(legacy.Current);
            var legacyReload = new ConfigService(legacyFile).Current;
            Check("(f2) Legacy 保存后重载一致", legacyReload.SerialPortName == "COM11");
            Check("(f3) 两份配置各自独立（互不串味）",
                  (legacyReload.SyncIntervalMs == 500) && (legacyReload.LyricFolder != "M:\\Lyrics_New"));
        }
        finally
        {
            File.Delete(ConfigPath(newFile));
            File.Delete(ConfigPath(legacyFile));
        }
    }

    /* ---------------- SMTC 真源探针：量发包节奏与"分因"（P6 抖动问题定位） ---------------- */

    /// <summary>
    /// 用**真实 SMTC**作为时间轴数据源，连到 mock 跑 N 秒，打印发包总数与分因统计。
    /// 用途：验证"数据源抖动"是否会把 500ms 节奏打成高频（护栏是否生效）。
    /// </summary>
    private static async Task<int> SmtcTimelineProbe(string hostPort, int seconds)
    {
        string[] parts = hostPort.Split(':');
        string host = parts[0];
        int port = (parts.Length > 1) ? int.Parse(parts[1]) : 9100;

        var smtc = new SmtcService();
        await smtc.InitializeAsync();
        await Task.Delay(2000);
        Console.WriteLine($"[probe] SMTC 就绪：title={smtc.CurrentTitle ?? "(无)"}  thumbnail={(smtc.CurrentThumbnail?.Length ?? 0)}B");
        using var transport = new TcpTransport(host, port);
        using var scheduler = new NewSendScheduler(transport, frameIntervalMs: 5);
        scheduler.Start();
        using var session = new SessionManager(scheduler);
        var parser = new NpStreamParser();
        using var pump = new TimelinePump(session,
                                          new OffsetTimelineSource(new SmtcTimelineSource(smtc), 10),
                                          intervalMs: 500);

        transport.DataReceived += d => parser.Feed(d.Span);
        parser.FrameReceived += f => session.OnFrame(f);

        // 与会话栈同样的消费姿势：**只在"进入 Active"那一次**做事
        //（会话层的通知可能在状态未变时也会来，不能当成"刚进入"）
        ProtocolState prevState = ProtocolState.Idle;
        session.StateChanged += st =>
        {
            bool entered = st != prevState;
            prevState = st;

            if (!entered || (st != ProtocolState.Active))
            {
                return;
            }

            session.SendRealtime(NpType.Media, NpMediaCode.Metadata,
                                 new MediaPublisher(session).BuildPayload(smtc.CurrentTitle, smtc.CurrentArtist, smtc.CurrentAlbum));
            pump.PublishNow();
            pump.Start();
        };

        if (!await transport.ConnectAsync(3000))
        {
            Console.WriteLine("[probe] TCP 连接失败（mock 没在跑？）");
            return 4;
        }

        session.LinkUp();

        var sw = Stopwatch.StartNew();
        long lastTx = 0;
        Console.WriteLine($"[probe] 运行 {seconds}s；每 5s 打印发包节奏（MinGapMs={pump.MinGapMs}）");

        while (sw.Elapsed.TotalSeconds < seconds)
        {
            session.Tick();
            await Task.Delay(10);

            if ((sw.ElapsedMilliseconds / 5000) != (sw.ElapsedMilliseconds - 10) / 5000)
            {
                long tx = pump.StatTimelineTx;
                Console.WriteLine($"[probe] t={sw.Elapsed.TotalSeconds,5:0.0}s  TIMELINE={tx}（本段 {tx - lastTx}）" +
                                  $" due={pump.StatSentDue} playing变={pump.StatSentPlayingChange} seek={pump.StatSentSeek} 即时={pump.StatImmediateTx}");
                lastTx = tx;
            }
        }

        double rate = pump.StatTimelineTx / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        Console.WriteLine($"[probe] 合计 {sw.Elapsed.TotalSeconds:0.0}s  TIMELINE={pump.StatTimelineTx}（{rate:0.00} 帧/秒）" +
                          $" 会话={session.State}");
        Console.WriteLine($"[probe] 发送面：调度器已发={scheduler.SentFrames} 丢弃={scheduler.DroppedFrames}" +
                          $"  HELLO={session.StatHelloTx}/收 {session.StatHelloAckRx}  ACK发={session.StatAckTx}/收={session.StatAckRx}" +
                          $"  重传超时={session.StatAckTimeout}  业务帧收={session.StatBusinessFrames}");
        Console.WriteLine($"[probe] 接收面：解析成功={parser.Stats.FramesOk} crc错={parser.Stats.CrcErrors}" +
                          $" 重同步={parser.Stats.Resyncs} 坏长度={parser.Stats.DroppedBadLen} 字节={parser.Stats.BytesIn}" +
                          $"  发送队列积压={scheduler.PendingCount}");
        Console.WriteLine("[probe] 判据：2 帧/秒左右为正常（500ms 节拍）；若远高于此说明抖动护栏/数据源仍需处理");

        return (rate < 6.0) ? 0 : 5;
    }

    /* ---------------- R12：ACK 位驱动（规范 §3 / §5.6 约定表，V1.1-21） ---------------- */

    /// <summary>
    /// §5.6（V1.1-21）把"要不要回 ACK"收敛成**只看 `FLAGS.ACK_REQUIRED` 位**：
    /// `SESSION_START` / `CONTROL` / 资源 `REQUEST` / 资源 `END` 置位；
    /// `ACK` / `ERROR` / 实时帧 / 资源 `BEGIN` / 资源 `DATA` 不置位。
    /// 这里走一遍**真实发送路径**（SessionManager + ResourceSender + RecordingTransport），逐帧验位。
    /// </summary>
    private static void TestAckFlags()
    {
        Console.WriteLine("R12 ACK 位驱动（SESSION_START/CONTROL/REQUEST/END 置位；ACK/实时帧/BEGIN/DATA 不置位）");

        // (a) NpFrame.NeedsAck 只看位
        Check("R12 NeedsAck(FLAGS=ACK_REQUIRED) = true", new NpFrame { Flags = NpFlag.AckRequired }.NeedsAck);
        Check("R12 NeedsAck(FLAGS=FRAGMENT) = false", !new NpFrame { Flags = NpFlag.Fragment }.NeedsAck);

        // (b) 附录 A.3 向量：SESSION_START 置位（CRC 已重算为 FF 83）
        NpVector ss = Vectors.All.First(v => v.Name == "SESSION_START");
        Check("R12 附录 A.3 SESSION_START 向量 FLAGS=0x01（ACK_REQUIRED）",
              (ss.Flags == NpFlag.AckRequired) && (ss.Bytes[4] == NpFlag.AckRequired));

        // (c) 真实发送路径：REQUEST → ACK / BEGIN / DATA / END 的 FLAGS
        var transport = new RecordingTransport();
        using var scheduler = new NewSendScheduler(transport, frameIntervalMs: 5);
        scheduler.Start();
        using var session = new SessionManager(scheduler);

        byte[] lyrics = Encoding.UTF8.GetBytes("[00:00.00]第一行\n[00:01.00]第二行\n");
        var resources = new ResourceSender(session, (type, w, h, fmt, q) =>
            new NpResourceData(Crc32Ieee.Compute(lyrics), lyrics, 0, 0, 0), chunkSize: 64);

        resources.OnFrame(new NpFrame
        {
            Version = NpConstants.Version11,
            Flags = NpFlag.AckRequired,
            Type = NpType.Lyrics,
            Code = NpResCode.Request,
            HeaderLen = NpConstants.HeaderLenFixed,
            PayloadLen = 0,
            Sequence = 1,
            SessionId = 0x0000002A,
            RequestId = 7,
            Payload = ReadOnlyMemory<byte>.Empty
        });
        scheduler.WaitDrainedAsync(500).GetAwaiter().GetResult();

        List<NpFrame> frames = DecodeAll(transport);
        Check("R12 收到 REQUEST → 回了 ACK(RESPONSE、不带 ACK_REQUIRED)",
              HasAnd(frames, f => f.Type == NpType.System && f.Code == NpSysCode.Ack,
                     f => (f.Flags == NpFlag.Response) && !f.NeedsAck));
        Check("R12 BEGIN 不置 ACK_REQUIRED",
              HasAnd(frames, f => f.Code == NpResCode.Begin, f => !f.NeedsAck));
        Check("R12 DATA 只有 FRAGMENT（数据帧不逐片 ACK）",
              HasAnd(frames, f => f.Code == NpResCode.Data,
                     f => f.HasFlag(NpFlag.Fragment) && !f.NeedsAck));
        Check("R12 END 置 ACK_REQUIRED=1（接收方必须回 ACK）",
              HasAnd(frames, f => f.Code == NpResCode.End, f => f.NeedsAck));

        // (d) CONTROL 置位、实时帧与延迟帧不置位
        session.SendControl(NpCtrlCode.PlayPause, out _);
        session.SendRealtime(NpType.Media, NpMediaCode.Metadata, Array.Empty<byte>());
        session.SendLatencyRequest(11, 1234);
        scheduler.WaitDrainedAsync(500).GetAwaiter().GetResult();

        List<NpFrame> frames2 = DecodeAll(transport);
        Check("R12 CONTROL 置 ACK_REQUIRED",
              HasAnd(frames2, f => f.Type == NpType.Control, f => f.NeedsAck));
        Check("R12 MEDIA 实时帧不置 ACK_REQUIRED",
              HasAnd(frames2, f => f.Type == NpType.Media, f => !f.NeedsAck));
        Check("R12 LATENCY_REQUEST 不置 ACK_REQUIRED（响应即回答）",
              HasAnd(frames2, f => f.IsSystem(NpSysCode.LatencyRequest), f => !f.NeedsAck));
    }

    /// <summary>把 RecordingTransport 攒下的字节全部解析成帧</summary>
    private static List<NpFrame> DecodeAll(RecordingTransport transport)
    {
        var frames = new List<NpFrame>();
        var parser = new NpStreamParser();
        parser.FrameReceived += f => frames.Add(f);

        foreach (byte[] bytes in transport.Sent)
        {
            parser.Feed(bytes);
        }
        return frames;
    }

    /// <summary>"存在满足 pred 的帧，且它满足 check"（存在性用 Any 保护，避免 FirstOrDefault 的默认值误判）</summary>
    private static bool HasAnd(List<NpFrame> frames, Func<NpFrame, bool> pred, Func<NpFrame, bool> check)
        => frames.Any(pred) && check(frames.First(pred));

    /* ---------------- R13：无封面 → 空资源（规范 §11） ---------------- */

    /// <summary>
    /// §11：**"这首没有封面"必须用空资源（`FORMAT=0x00` / `TOTAL_SIZE=0`）表达**，不能用 `NOT_READY`
    /// （`NOT_READY` 只表示"暂时还没读出来"，§9.8-3）。
    /// 这里验证：构造器不再返回 null，且真实发送路径是 ACK(OK) + BEGIN(0B/0x00) + END（没有 DATA）。
    /// </summary>
    private static void TestEmptyCover()
    {
        Console.WriteLine("R13 无封面 → 空资源 FORMAT=0x00（不是 NOT_READY）");

        // (a) 构造器：SMTC 没有缩略图 → 空资源，而不是 null（null 会被上层当成 NOT_READY 回给对端）
        NpResourceData? none = ArtworkResourceBuilder.Build(null, 240, 240, NpResFormat.Jpeg, 0,
                                                           ArtworkFitMode.Fill, out _);
        Check("R13 Build(null) 返回空资源而非 null", none != null);
        Check("R13 空资源：FORMAT=NONE(0x00)、DATA 为空、W/H=0",
              (none != null) && (none.Format == (byte)NpResFormat.None) && (none.Data.Length == 0) &&
              (none.Width == 0) && (none.Height == 0));
        Check("R13 空资源也带合法资源级 CRC32（CRC32(空串)=0x00000000）", (none?.Crc32 ?? 1u) == 0u);

        // (b) 真实发送路径：对端请求封面 → ACK(OK) + BEGIN(0B/FORMAT=0x00) + END，且没有 DATA
        var transport = new RecordingTransport();
        using var scheduler = new NewSendScheduler(transport, frameIntervalMs: 5);
        scheduler.Start();
        using var session = new SessionManager(scheduler);
        var sender = new ResourceSender(session, (type, w, h, fmt, q) =>
            ArtworkResourceBuilder.Build(null, w, h, fmt, q, ArtworkFitMode.Fill, out _));

        byte[] reqPay = new byte[8];
        NpWriter.WriteU16(reqPay, 240);
        NpWriter.WriteU16(reqPay.AsSpan(2), 240);
        reqPay[4] = (byte)NpResFormat.Jpeg;
        reqPay[5] = 0;

        sender.OnFrame(new NpFrame
        {
            Version = NpConstants.Version11,
            Flags = NpFlag.AckRequired,
            Type = NpType.AlbumCover,
            Code = NpResCode.Request,
            HeaderLen = NpConstants.HeaderLenFixed,
            PayloadLen = (uint)reqPay.Length,
            Sequence = 2,
            SessionId = 0x0000002A,
            RequestId = 9,
            Payload = reqPay
        });
        scheduler.WaitDrainedAsync(500).GetAwaiter().GetResult();

        List<NpFrame> frames = DecodeAll(transport);
        Check("R13 无封面仍回 ACK(OK)（不是 NOT_READY）",
              HasAnd(frames, f => f.Type == NpType.System && f.Code == NpSysCode.Ack,
                     f => f.Payload.Span[4] == (byte)NpAckStatus.Ok));
        Check("R13 BEGIN 声明 TOTAL_SIZE=0、FORMAT=0x00（对端据此清空封面区）",
              HasAnd(frames, f => f.Code == NpResCode.Begin,
                     f => (NpReader.ReadU32(f.Payload.Span[4..]) == 0u) &&
                          (f.Payload.Span[8] == (byte)NpResFormat.None)));
        Check("R13 空资源没有 DATA 帧", !frames.Any(f => f.Code == NpResCode.Data));
        Check("R13 END 置 ACK_REQUIRED（等接收方确认已收齐/已清屏）",
              HasAnd(frames, f => f.Code == NpResCode.End, f => f.NeedsAck));
    }

    /* ---------------- R14：连接失败 → 有界重试 / 能停下 / 不开第二条连接 ---------------- */

    /// <summary>
    /// 连接层行为（跑的是 <see cref="NewProtocolStack"/> 里的真代码，只有传输是注入的假传输）。
    ///
    /// 回归的是三个"用户能感觉到"的点：
    /// 1) **连不上不会无限重连**：首次 + 3 次重试（<see cref="NpReconnectPolicy.MaxRetries"/>）后**停止**；
    /// 2) **能随时停下**：重试等待中点"停"→ 立刻不再尝试（过去 TCP 连不上时按钮根本没有停止入口）；
    /// 3) **已连上时再点连接不会再开第二条**（过去重连循环会把正在用的链路顶掉，表现为"只有时间轴能用"）。
    /// </summary>
    private static void TestReconnectControl()
    {
        Console.WriteLine("R14 连不上：首次 + 3 次重试后停止 / 可随时取消 / 不开第二条连接");

        // ---- (1) 策略本身（纯逻辑）----
        Check("R14 策略：重试上限 = 3 次（不含首次尝试）", NpReconnectPolicy.MaxRetries == 3);

        var policy = new NpReconnectPolicy(1000);
        var delays = new List<int>();
        while (policy.TryBeginNext(out int d))
        {
            delays.Add(d);
        }
        Check("R14 策略：恰好给出 3 次重试预算", delays.Count == 3);
        Check("R14 策略：退避 1000 → 2000 → 4000", string.Join(",", delays) == "1000,2000,4000");
        Check("R14 策略：预算用尽后不再给（该停止）", policy.Exhausted && !policy.TryBeginNext(out _));

        policy.Reset();
        Check("R14 策略：Reset 后重新给满预算（退避从头开始）",
              policy.TryBeginNext(out int dAfterReset) && (dAfterReset == 1000));
        Check("R14 策略：退避下限兜底（start=0 也算 200ms）",
              new NpReconnectPolicy(0).TryBeginNext(out int dMin) && (dMin == NpReconnectPolicy.MinBackoffMs));

        var policy2 = new NpReconnectPolicy(1000);
        policy2.TryBeginNext(out _);
        policy2.TryBeginNext(out _);
        Check("R14 策略：状态文案可读（\"第 2/3 次重试\"）", policy2.Describe(true).Contains("第 2/3 次重试"));

        // 连不上时用最短退避，测试才跑得快（200/400/800ms）
        var cfg = new NewProtocolConfig
        {
            TransportMode = NewTransportType.Tcp,
            TcpRemoteIp = "127.0.0.1",
            TcpRemotePort = FindFreePort(),                  // 拿一个"确定没人监听"的端口 → 连接必被拒
            TcpReconnectBackoffMs = NpReconnectPolicy.MinBackoffMs,
        };

        // ---- (2) 一直连不上：首次 + 3 次重试后停止 ----
        // 每次失败都会打一条"TCP 连接失败"，用它统计尝试次数（真跑 TCP，不做任何注入）
        int fails = 0;
        var stack = new NewProtocolStack(cfg, new SmtcService(), new LyricService());
        stack.Log += (_, msg) =>
        {
            if (msg.Contains("TCP 连接失败"))
            {
                System.Threading.Interlocked.Increment(ref fails);
            }
        };

        stack.ConnectAsync().GetAwaiter().GetResult();

        // 不同机器上"连不上"的单次耗时不一样（本机 SYN 重传要约 1s），所以轮询状态而不是死等固定时长
        for (int i = 0; (i < 750) && !stack.ReconnectGaveUp; i++)
        {
            System.Threading.Thread.Sleep(20);            // 上限 15s，足够 4 次尝试 + 200/400/800ms 退避
        }

        Check("R14 连不上：总共尝试 4 次（首次 + 3 次重试）", fails == 4);
        Check("R14 连不上：重试用尽即停止（不再有后台重连）",
              stack.ReconnectGaveUp && !stack.WantConnect && !stack.IsRetrying);
        Check("R14 连不上：状态栏写明原因（无人应答/连接失败）",
              stack.StateText.Contains("无人应答") || stack.StateText.Contains("连接失败"));

        int frozen = fails;
        System.Threading.Thread.Sleep(500);
        Check("R14 停止之后：不再有任何新的连接尝试", fails == frozen);
        stack.Dispose();

        // ---- (3) 重试等待中"点停"：立刻停 ----
        var stack2 = new NewProtocolStack(cfg, new SmtcService(), new LyricService());
        stack2.ConnectAsync().GetAwaiter().GetResult();   // 首次失败 → 进入第 1 轮重试（等 200ms）

        // 等"第 1 轮重试已经排上"（首轮失败耗时因机器而异，轮询比死等稳）
        for (int i = 0; (i < 100) && (stack2.ReconnectAttempt < 1); i++)
        {
            System.Threading.Thread.Sleep(20);
        }

        Check("R14 取消前：确实进入了重试（界面按钮 = 「取消重试」）",
              stack2.IsRetrying && (stack2.ReconnectAttempt == 1));
        Check("R14 取消前：状态栏带目标与第几次重试",
              stack2.StateText.Contains("127.0.0.1") && stack2.StateText.Contains("第 1/3 次重试"));

        stack2.Disconnect();                             // = 界面上点「取消重试」

        // 取消后重试轮数必须冻结：后台若还在跑，200ms 内就会再涨一轮
        int roundsAtCancel = stack2.ReconnectAttempt;
        System.Threading.Thread.Sleep(1000);
        Check("R14 取消后：不再进入新的重试轮次（后台循环确实停了）",
              (stack2.ReconnectAttempt == roundsAtCancel) && !stack2.IsRetrying);
        Check("R14 取消后：状态回到\"未连接\"",
              !stack2.ReconnectGaveUp && (stack2.StateText == "未连接"));
        stack2.Dispose();

        // ---- (4) 已连上时再点连接：不会再开第二条 ----
        // 起一个真监听，数"被接受了多少条连接"：这就是"有没有偷偷开第二条连接"的直接证据
        int accepted = 0;
        var keep = new List<System.Net.Sockets.TcpClient>();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int listenPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        _ = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    return;                                   // listener.Stop() → 退出
                }

                lock (keep)
                {
                    keep.Add(client);                         // 保持连接打开（关掉就不叫"已经连上"了）
                }
                System.Threading.Interlocked.Increment(ref accepted);
            }
        });

        var cfg2 = new NewProtocolConfig
        {
            TransportMode = NewTransportType.Tcp,
            TcpRemoteIp = "127.0.0.1",
            TcpRemotePort = listenPort,
            TcpReconnectBackoffMs = NpReconnectPolicy.MinBackoffMs,
        };

        var stack3 = new NewProtocolStack(cfg2, new SmtcService(), new LyricService());
        stack3.ConnectAsync().GetAwaiter().GetResult();
        bool firstLinkUp = stack3.LinkUp;
        stack3.ConnectAsync().GetAwaiter().GetResult();       // 再点一次（或并发点）
        System.Threading.Thread.Sleep(150);
        Check("R14 已连上再点连接：只开了 1 条连接，原有链路保持",
              firstLinkUp && stack3.LinkUp && (accepted == 1));
        stack3.Dispose();

        listener.Stop();
        lock (keep)
        {
            foreach (System.Net.Sockets.TcpClient c in keep)
            {
                try { c.Dispose(); } catch { /* 忽略 */ }
            }
        }
    }

    /* ---------------- R15：版本号单一来源（csproj <Version> → Core/AppInfo.cs） ---------------- */

    /// <summary>从 bin 目录往上找仓库里的文件（自测工程只链接源文件，没有源码树副本）</summary>
    private static string? FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    private static void TestAppInfo()
    {
        Console.WriteLine("R15 版本号单一来源（csproj <Version> → Core/AppInfo.cs）");

        // 注意：自测工程是"链接源文件"编译的，AppInfo 读到的是**自测程序集自己的**版本（默认 1.0.0），
        // 所以这里只校验"解析格式 + 拼接自洽"，不断言具体版本号（那是 MediaMonitor.csproj 的事）。
        Check("R15 程序名非空且无首尾空白",
              AppInfo.Name.Length > 0 && AppInfo.Name == AppInfo.Name.Trim());
        bool versionReadable = true;
        string versionText = string.Empty;
        try { versionText = AppInfo.Version; } catch { versionReadable = false; }
        Check("R15 读取 Version 不抛异常（元数据坏也只退化成 0.0.0）",
              versionReadable && versionText.Length > 0);
        Check("R15 Version 是三段号（已剥掉 +git 元数据）",
              Regex.IsMatch(AppInfo.Version, @"^\d+\.\d+\.\d+$") && !AppInfo.Version.Contains('+'));
        Check("R15 VersionText = \"V\" + Version", AppInfo.VersionText == "V" + AppInfo.Version);
        Check("R15 WindowTitle = 程序名 + 空格 + VersionText",
              AppInfo.WindowTitle == $"{AppInfo.Name} {AppInfo.VersionText}");
        Check("R15 BuildInfo 非空且以 Version 开头（可带 +git 元数据）",
              AppInfo.BuildInfo.StartsWith(AppInfo.Version, StringComparison.Ordinal));

        // 两条"以后别再写死"的守护：XAML 里不许出现 Vx.y.z；csproj 必须声明 <Version>
        string? xaml = FindRepoFile(Path.Combine("MediaMonitor_App", "UI", "MainWindow.xaml"));
        Check("R15 窗口 XAML 里没有硬编码版本号（标题由 AppInfo 赋值）",
              xaml != null && !Regex.IsMatch(File.ReadAllText(xaml), @"V\d+\.\d+\.\d+"));
        string? csproj = FindRepoFile(Path.Combine("MediaMonitor_App", "MediaMonitor.csproj"));
        Check("R15 csproj 声明了 <Version>x.y.z</Version>（版本号唯一来源）",
              csproj != null && Regex.IsMatch(File.ReadAllText(csproj), @"<Version>\d+\.\d+\.\d+</Version>"));
    }

    /* ---------------- R16：歌词资源整份序列化（空行照发，§10.1 不做裁剪） ---------------- */

    /// <summary>
    /// R16：`[00:03.00]` 这种"有时间戳、正文与翻译都空"的行必须照发成一条 `0x15` 空文本行。
    /// 固件 <c>LyricWidget</c> 只按 `t_ms` 找"最后一个不晚于当前进度的行"，自己不会主动清屏 ——
    /// 丢掉空行会让间奏期间一直挂着上一句，与 Legacy 链路（`PackageMaster` 不筛行）行为不一致，
    /// 也违反规范 §10.1"有什么发什么…不做任何裁剪或筛选"。
    /// </summary>
    private static void TestLyricResource()
    {
        Console.WriteLine("R16 歌词资源整份序列化（空行照发，§10.1 不做裁剪）");

        string dir = Path.Combine(Path.GetTempPath(), "np_lrc_r16");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "测试歌手 - 空行测试.lrc"),
            "[00:01.00]第一行\n" +
            "[00:03.00]\n" +                       // 孤立空行：间奏清屏（必须照发）
            "[00:05.00]第二行\n" +
            "[00:07.00]\n" +                       // 空原文 + 同时间戳翻译 → 合并成一行（不算空行）
            "[00:07.00]翻译行\n",
            new UTF8Encoding(false));

        var lyrics = new LyricService { LyricFolder = dir };
        lyrics.LoadAndParse("空行测试", "测试歌手");

        Check("R16 带时间戳的空行保留在歌词池（Lines.Count = 4）", lyrics.Lines.Count == 4);
        Check("R16 池内第 2 行是空行（IsEmpty 且 Content 为空）",
              (lyrics.Lines.Count >= 2) && lyrics.Lines[1].IsEmpty && (lyrics.Lines[1].Content.Length == 0));
        Check("R16 空原文 + 同时间戳翻译合并成一行（Content 空 / Translation 非空 → 不算空行）",
              (lyrics.Lines.Count >= 4) && (lyrics.Lines[3].Content.Length == 0) &&
              (lyrics.Lines[3].Translation == "翻译行") && !lyrics.Lines[3].IsEmpty);

        byte[] data = LyricResourceBuilder.Build(lyrics, TimeSpan.FromSeconds(10), out int frameCount);
        var frames = ParseLegacyLyricFrames(data);

        Check("R16 资源流每一帧都过 AA / 长度 / XOR 自检", frames != null);
        if (frames == null)
        {
            return;
        }

        Check("R16 帧数 = 原文行 4 + 翻译行 1 = 5（空行没被丢）",
              (frameCount == 5) && (frames.Count == 5));

        var originals = frames.Where(f => f.Cmd == 0x15).ToList();
        Check("R16 4 条 0x15 原文行，idx 与池下标一一对应（0,1,2,3）",
              (originals.Count == 4) &&
              originals.Select(f => (int)f.Idx).SequenceEqual(new[] { 0, 1, 2, 3 }));
        Check("R16 空行发成 0x15 空文本（start=3000，固件据此清屏）",
              (originals.Count == 4) && (originals[1].StartMs == 3000) && (originals[1].Text.Length == 0));
        Check("R16 上一行的 end_ms = 空行时间（3000）—— 间奏起点明确",
              (originals.Count == 4) && (originals[0].EndMs == 3000));
        Check("R16 翻译行 0x13：同 idx(3) / 同 start(7000) / 文本正确",
              frames.Any(f => (f.Cmd == 0x13) && (f.Idx == 3) && (f.StartMs == 7000) && (f.Text == "翻译行")));
    }

    /// <summary>
    /// 拆 Legacy 帧字节流（`AA | cmd | lenH | lenL | payload | xor`，见 <see cref="PackageBuilder.BuildPacket"/>）。
    /// 任一帧的魔数 / 长度 / XOR 不符 → 返回 null（说明资源流本身就是坏的）。
    /// 载荷布局：idx(2, 小端) + start(4, 小端) [+ end(4) for 0x15] + text(UTF-8)。
    /// </summary>
    private static List<(byte Cmd, short Idx, uint StartMs, uint EndMs, string Text)>? ParseLegacyLyricFrames(byte[] data)
    {
        var list = new List<(byte, short, uint, uint, string)>();
        int off = 0;

        while (off < data.Length)
        {
            if (((off + 5) > data.Length) || (data[off] != 0xAA))
            {
                return null;
            }

            int len = (data[off + 2] << 8) | data[off + 3];
            int frameLen = 4 + len + 1;
            if ((off + frameLen) > data.Length)
            {
                return null;
            }

            byte check = 0;
            for (int i = off; i < off + 4 + len; i++)
            {
                check ^= data[i];
            }
            if (check != data[off + 4 + len])
            {
                return null;
            }

            byte cmd = data[off + 1];
            ReadOnlySpan<byte> payload = new ReadOnlySpan<byte>(data, off + 4, len);
            short idx = 0;
            uint start = 0;
            uint end = 0;
            string text = string.Empty;

            if (payload.Length >= 6)
            {
                idx = BitConverter.ToInt16(payload.Slice(0, 2));
                start = BitConverter.ToUInt32(payload.Slice(2, 4));

                if ((cmd == 0x15) && (payload.Length >= 10))
                {
                    end = BitConverter.ToUInt32(payload.Slice(6, 4));
                }

                int textOff = (cmd == 0x15) ? 10 : 6;
                if (payload.Length > textOff)
                {
                    text = LyricResourceBuilder.Utf8.GetString(payload.Slice(textOff));
                }
            }

            list.Add((cmd, idx, start, end, text));
            off += frameLen;
        }

        return list;
    }


    /// <summary>拿一个"当前没人监听"的端口：起一个临时监听拿到系统分配的端口号，然后立刻关掉。</summary>
    private static int FindFreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }


    /* ---------------- R22：LRC 解析边界（分钟 > 59 / 多行时间标签 / 译文外挂 / offset 逐字非负） ---------------- */

    /// <summary>
    /// R22：固定 <see cref="LrcLyricParser"/> 的边界行为：
    /// 1) 分钟 ≥ 60 的时间标签（mm:ss[.ff|.fff]）必须正确换算，不再因为 TimeSpan.TryParse 的分钟上限丢行；
    /// 2) 一行多个行时间标签（[00:10.00][01:00.00]副歌）按“同一句在多个时间重复”展开成多条同内容行，
    ///    且增强型 LRC 的尖括号逐字标签不会被误当成第二个行时间标签；
    /// 3) 译文外挂只认“紧邻上一行 + 时间标签完全相同”（毫秒数值比较），每行只认第一个译文，
    ///    多余的同时间戳行 / 空占位行按“不支持这种写法”直接丢弃；
    /// 4) [offset:N] 把行收敛到 0ms 时，异常早于行首的逐字时间不能变成负值；
    /// 5) 同时间戳的并列行稳定排序，保持文件顺序。
    /// </summary>
    private static void TestLyricParserBounds()
    {
        Console.WriteLine("R22 LRC 解析边界（分钟 > 59 / 多行时间标签 / 译文外挂 / offset 逐字非负）");

        string dir = Path.Combine(Path.GetTempPath(), "np_lrc_r22_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var parser = new LrcLyricParser();

        try
        {
            // ---- 1. 分钟 > 59：整行 + 逐字都要留下，正常时间戳不受影响 ----
            string longPath = Path.Combine(dir, "long.lrc");
            File.WriteAllText(longPath,
                "[00:00.00]零\n" +
                "[00:03.50]三点五\n" +
                "[62:15.00]长曲\n" +
                "[62:15.500]长曲毫秒\n" +
                "[99:59.99]<99:59.99>逐字<100:00.00>下一字\n",
                new UTF8Encoding(false));

            List<LyricLine> longLines = parser.Parse(longPath).Lines;
            Check("R22 分钟 > 59：5 行全部保留（旧实现会丢 3 行）", longLines.Count == 5);
            Check("R22 正常时间戳不变：00:03.50 → 3500ms",
                  (longLines.Count == 5) && (longLines[1].Time.TotalMilliseconds == 3500));
            Check("R22 62:15.00 → 62 分 15 秒（分钟不再被 TimeSpan 的 0~59 限制卡住）",
                  (longLines.Count == 5) &&
                  (longLines[2].Time == TimeSpan.FromMinutes(62) + TimeSpan.FromSeconds(15)));
            Check("R22 62:15.500 → 62 分 15.5 秒",
                  (longLines.Count == 5) && (longLines[3].Time.TotalMilliseconds == 3735500));
            Check("R22 逐字时间同样支持 > 59 分钟（99:59.99 / 100:00.00）",
                  (longLines.Count == 5) && (longLines[4].Words.Count == 2) &&
                  (longLines[4].Words[0].Time.TotalMilliseconds == 5999990) &&
                  (longLines[4].Words[1].Time == TimeSpan.FromMinutes(100)));

            // ---- 2. 多行时间标签：同一句在多个时间重复；尖括号逐字标签不被误吞 ----
            string multiPath = Path.Combine(dir, "multi.lrc");
            File.WriteAllText(multiPath,
                "[00:10.00]单行\n" +
                "[00:20.00][01:20.00]副歌\n" +
                "[00:30.00] [01:30.00] 带空格\n" +
                "[01:00.00][00:10.00]反序\n" +
                "[00:40.00]尾\n" +
                "[00:50.00]<00:50.00>逐字<00:51.00>歌词\n",
                new UTF8Encoding(false));

            List<LyricLine> multiLines = parser.Parse(multiPath).Lines;
            Check("R22 多行时间标签：2 个标签展开成 2 条同内容行",
                  (multiLines.Count(l => l.Content == "副歌") == 2) &&
                  multiLines.Any(l => (l.Content == "副歌") && (l.Time == TimeSpan.FromSeconds(20))) &&
                  multiLines.Any(l => (l.Content == "副歌") && (l.Time == TimeSpan.FromSeconds(80))));
            Check("R22 标签之间允许空格：[00:30.00] [01:30.00] 也展开",
                  multiLines.Any(l => (l.Content == "带空格") && (l.Time == TimeSpan.FromSeconds(30))) &&
                  multiLines.Any(l => (l.Content == "带空格") && (l.Time == TimeSpan.FromSeconds(90))));
            Check("R22 增强型逐字标签不会被当成第二行时间（只有 1 条、2 个词）",
                  (multiLines.Count(l => l.Content == "逐字歌词") == 1) &&
                  (multiLines.First(l => l.Content == "逐字歌词").Words.Count == 2));
            Check("R22 反序多标签按时间归一化：[01:00.00][00:10.00] 展开为 10s / 60s",
                  (multiLines.Count(l => l.Content == "反序") == 2) &&
                  multiLines.Any(l => (l.Content == "反序") && (l.Time == TimeSpan.FromSeconds(10))) &&
                  multiLines.Any(l => (l.Content == "反序") && (l.Time == TimeSpan.FromSeconds(60))));

            // ---- 3. 译文外挂：时间完全相同 + 紧邻上一行 + 只认第一个 ----
            string transPath = Path.Combine(dir, "trans.lrc");
            File.WriteAllText(transPath,
                "[00:10.00]第一句\n" +
                "[00:20.00]第二句\n" +
                "[00:10.00]乱序译文\n" +
                "[00:30.00]第三句\n" +
                "[00:30.02]差20ms\n" +
                "[00:40.00]第四句\n" +
                "[00:40.00]第四句译文\n" +
                "[00:40.00]多余译文\n" +
                "[00:50.00]<00:50.00>逐字<00:51.00>歌词\n" +
                "[00:50.00]逐字译文\n" +
                "[01:00.00]第五句\n" +
                "[01:00.00]\n",
                new UTF8Encoding(false));

            List<LyricLine> transLines = parser.Parse(transPath).Lines;
            Check("R22 译文外挂后总行数 = 8（多余译文 / 空占位行被丢弃）", transLines.Count == 8);
            Check("R22 乱序同时间戳行不挂到第一句（第一句无译文，独立行保留）",
                  transLines.Any(l => (l.Content == "第一句") && (l.Translation.Length == 0)) &&
                  transLines.Any(l => l.Content == "乱序译文"));
            Check("R22 相差 20ms 不算外挂：第三句无译文、独立行保留",
                  transLines.Any(l => (l.Content == "第三句") && (l.Translation.Length == 0)) &&
                  transLines.Any(l => (l.Content == "差20ms") && (l.Time.TotalMilliseconds == 30020)));
            Check("R22 完全相同才外挂：第四句.Translation = 第四句译文",
                  transLines.Any(l => (l.Content == "第四句") && (l.Translation == "第四句译文")));
            Check("R22 只认第一个译文：多余同时间戳行被丢弃",
                  !transLines.Any(l => l.Content == "多余译文"));
            Check("R22 逐字行 + 同时间戳纯译文行仍可外挂",
                  transLines.Any(l => (l.Content == "逐字歌词") && (l.Words.Count == 2) &&
                                      (l.Translation == "逐字译文")));
            Check("R22 同时间戳的空占位行丢弃：01:00.00 只剩第五句",
                  (transLines.Count(l => l.Time == TimeSpan.FromSeconds(60)) == 1) &&
                  transLines.Any(l => (l.Content == "第五句") && (l.Translation.Length == 0)));

            // ---- 3b. 多标签 + 译文：按整组时间标签配对，多余译文丢弃 ----
            string multiTransPath = Path.Combine(dir, "multi-trans.lrc");
            File.WriteAllText(multiTransPath,
                "[00:10.00][01:00.00]副歌\n" +
                "[00:10.00][01:00.00]副歌译文\n" +
                "[00:10.00][01:00.00]多余译文\n",
                new UTF8Encoding(false));

            List<LyricLine> multiTransLines = parser.Parse(multiTransPath).Lines;
            Check("R22 多标签 + 译文：两处重复都挂同一个译文，多余译文丢弃",
                  (multiTransLines.Count == 2) &&
                  multiTransLines.All(l => (l.Content == "副歌") && (l.Translation == "副歌译文")) &&
                  !multiTransLines.Any(l => l.Content == "多余译文"));

            // ---- 4. offset 收敛：异常早于行首的逐字时间不出现负值 ----
            string offsetPath = Path.Combine(dir, "offset.lrc");
            File.WriteAllText(offsetPath,
                "[offset:5000]\n" +
                "[00:05.00]<00:04.90>早<00:05.20>晚\n" +
                "[00:08.00]正常\n",
                new UTF8Encoding(false));

            LyricParseResult offsetResult = parser.Parse(offsetPath);
            List<LyricLine> offsetLines = offsetResult.Lines;
            Check("R22 [offset:5000] 行收敛到 0ms",
                  (offsetLines.Count == 2) && (offsetLines[0].Time == TimeSpan.Zero));
            Check("R22 早于行首的逐字时间被钳到行起点（不是负值）",
                  (offsetLines.Count == 2) && (offsetLines[0].Words.Count == 2) &&
                  (offsetLines[0].Words[0].Time == TimeSpan.Zero) &&
                  (offsetLines[0].Words[0].Time >= offsetLines[0].Time));
            Check("R22 正常逐字相对节奏不变：晚字 = 200ms",
                  (offsetLines.Count == 2) && (offsetLines[0].Words[1].Time.TotalMilliseconds == 200));
            Check("R22 offset 后其余行照常提前：00:08.00 → 00:03.00",
                  (offsetLines.Count == 2) && (offsetLines[1].Time == TimeSpan.FromSeconds(3)));

            // ---- 5. 稳定排序：同时间戳并列行保持文件顺序 ----
            string tiePath = Path.Combine(dir, "tie.lrc");
            File.WriteAllText(tiePath,
                "[00:10.00]主行\n" +
                "[00:10.00]<00:10.00>逐字<00:11.00>歌词\n",
                new UTF8Encoding(false));

            List<LyricLine> tieLines = parser.Parse(tiePath).Lines;
            Check("R22 稳定排序：同时间戳并列行保持文件顺序（主行 → 逐字行）",
                  (tieLines.Count == 2) && (tieLines[0].Content == "主行") &&
                  (tieLines[1].Content == "逐字歌词"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    /* ---------------- R17：歌词元数据匹配（标题优先 + 专辑/歌手回退 + 格式插件） ---------------- */

    /// <summary>
    /// R17：验证"不再依赖文件名 pattern"的匹配算法：
    /// 标题是唯一硬条件；歌手/专辑只影响排序；专辑目录能压过同名不同专辑；
    /// 歌手/专辑按桶统计完整字段出现次数，同值重复按几何衰减；
    /// 元数据混入音频扩展名、全角、音轨号、紧凑中文文件名都能处理；
    /// 自定义格式（KRC 模拟）通过 <see cref="ILyricParser"/> 注册即可被加载。
    /// </summary>
    private static void TestLyricMatching()
    {
        Console.WriteLine("R17 歌词元数据匹配（标题优先回退 / 专辑目录 / 格式插件）");

        string root = Path.Combine(Path.GetTempPath(), "np_lrc_r17_" + Guid.NewGuid().ToString("N"));

        try
        {
            // ---- 1. 同名多版本：精确 / 反序 / 纯标题 / Live / 错误歌手 ----
            string exact = Path.Combine(root, "exact");
            Directory.CreateDirectory(exact);
            WriteLrcFile(Path.Combine(exact, "A Singer - Song.lrc"));
            WriteLrcFile(Path.Combine(exact, "Song - A Singer.lrc"));
            WriteLrcFile(Path.Combine(exact, "Song.lrc"));
            WriteLrcFile(Path.Combine(exact, "A Singer - Song (Live).lrc"));
            WriteLrcFile(Path.Combine(exact, "B Singer - Song.lrc"));

            var svc = new LyricService { LyricFolder = exact };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 完整元数据：选中 A Singer 录音室版（非 Live/错误歌手/纯标题）",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Score >= 80 &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched) &&
                  svc.LastMatch.Path.EndsWith("A Singer - Song.lrc", StringComparison.OrdinalIgnoreCase) &&
                  svc.Lines.Count == 2);

            // ---- 2. 只有错误歌手：标题命中仍回退加载 ----
            string wrongOnly = Path.Combine(root, "wrong-only");
            Directory.CreateDirectory(wrongOnly);
            WriteLrcFile(Path.Combine(wrongOnly, "B Singer - Song.lrc"));

            svc = new LyricService { LyricFolder = wrongOnly };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 只有错误歌手文件：标题命中即回退加载（不占位）",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Path.Contains("B Singer - Song", StringComparison.OrdinalIgnoreCase));

            // ---- 3. 纯标题与错误歌手并存：优先纯标题（未知歌手优于明显冲突） ----
            string fallback = Path.Combine(root, "fallback");
            Directory.CreateDirectory(fallback);
            WriteLrcFile(Path.Combine(fallback, "Song.lrc"));
            WriteLrcFile(Path.Combine(fallback, "B Singer - Song.lrc"));

            svc = new LyricService { LyricFolder = fallback };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 纯标题与错误歌手并存：优先纯标题",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  string.Equals(Path.GetFileName(svc.LastMatch.Path), "Song.lrc", StringComparison.OrdinalIgnoreCase));

            // ---- 4. 专辑目录：同名不同专辑 ----
            string album = Path.Combine(root, "album");
            Directory.CreateDirectory(Path.Combine(album, "Album X"));
            Directory.CreateDirectory(Path.Combine(album, "Album Y"));
            WriteLrcFile(Path.Combine(album, "Album X", "01 - Intro.lrc"));
            WriteLrcFile(Path.Combine(album, "Album Y", "01 - Intro.lrc"));

            svc = new LyricService { LyricFolder = album };
            svc.LoadAndParse("Intro", "A Singer", "Album X");
            Check("R17 同名不同专辑：专辑目录命中 Album X",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.AlbumMatched) &&
                  svc.LastMatch.Path.Contains("Album X", StringComparison.OrdinalIgnoreCase) &&
                  svc.LastMatch.Score >= 80);

            svc.LoadAndParse("Intro", "A Singer", "Album Y");
            Check("R17 换专辑元数据后命中 Album Y",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Path.Contains("Album Y", StringComparison.OrdinalIgnoreCase));

            // ---- 4b. Album == Title：artist-album-title 的独立专辑命中更多 ----
            string albumTitle = Path.Combine(root, "album-title");
            Directory.CreateDirectory(albumTitle);
            WriteLrcFile(Path.Combine(albumTitle, "游鸿明-狂悲狂喜.lrc"));
            WriteLrcFile(Path.Combine(albumTitle, "游鸿明-狂悲狂喜-狂悲狂喜.lrc"));

            svc = new LyricService { LyricFolder = albumTitle };
            svc.LoadAndParse("狂悲狂喜", "游鸿明", "狂悲狂喜");
            Check("R17 Album==Title：artist-album-title 优先于 artist-title",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  string.Equals(Path.GetFileName(svc.LastMatch.Path),
                                "游鸿明-狂悲狂喜-狂悲狂喜.lrc",
                                StringComparison.OrdinalIgnoreCase));

            // ---- 4c. 只有 artist-title 时，唯一一次同名片段仍算 Album 命中，不能淘汰 ----
            string albumTitleOnly = Path.Combine(root, "album-title-only");
            Directory.CreateDirectory(albumTitleOnly);
            WriteLrcFile(Path.Combine(albumTitleOnly, "游鸿明-狂悲狂喜.lrc"));

            svc = new LyricService { LyricFolder = albumTitleOnly };
            svc.LoadAndParse("狂悲狂喜", "游鸿明", "狂悲狂喜");
            Check("R17 Album==Title 且只有 artist-title：仍能加载且有 AlbumMatched",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.AlbumMatched));

            // ---- 4d. 重复 artist 不是噪声：重复完整歌手名应获得递减奖励 ----
            string repeatArtist = Path.Combine(root, "repeat-artist");
            Directory.CreateDirectory(repeatArtist);
            WriteLrcFile(Path.Combine(repeatArtist, "游鸿明-狂悲狂喜.lrc"));
            WriteLrcFile(Path.Combine(repeatArtist, "游鸿明-游鸿明-游鸿明-狂悲狂喜.lrc"));

            svc = new LyricService { LyricFolder = repeatArtist };
            svc.LoadAndParse("狂悲狂喜", "游鸿明", "狂悲狂喜");
            Check("R17 重复完整歌手名不是噪声：Artist-Artist-Artist-Title 优先",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  string.Equals(Path.GetFileName(svc.LastMatch.Path),
                                "游鸿明-游鸿明-游鸿明-狂悲狂喜.lrc",
                                StringComparison.OrdinalIgnoreCase));
            // ---- 5. 递归扫描 歌手/专辑/标题 ----
            string nested = Path.Combine(root, "nested");
            string nestedDir = Path.Combine(nested, "C Singer", "Album Z");
            Directory.CreateDirectory(nestedDir);
            WriteLrcFile(Path.Combine(nestedDir, "02 - Hidden Track.lrc"));

            svc = new LyricService { LyricFolder = nested };
            svc.LoadAndParse("Hidden Track", "C Singer", "Album Z");
            Check("R17 递归扫描 歌手/专辑/标题 子目录（歌手+专辑+路径加分）",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Score >= 100 &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched) &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.AlbumMatched));

            // ---- 6. 全角字母 / 全角空格 / 全角连字符 ----
            string unicode = Path.Combine(root, "unicode");
            Directory.CreateDirectory(unicode);
            WriteLrcFile(Path.Combine(unicode, "Ａ　Ｓｉｎｇｅｒ　－　Ｓｏｎｇ.lrc"));

            svc = new LyricService { LyricFolder = unicode };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 全角字母/全角空格/全角连字符归一化命中",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched));

            // ---- 7. 前导音轨号 ----
            string prefix = Path.Combine(root, "prefix");
            Directory.CreateDirectory(prefix);
            WriteLrcFile(Path.Combine(prefix, "01. Song.lrc"));

            svc = new LyricService { LyricFolder = prefix };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 前导音轨号 01. 被剥离（标题精确）",
                  !svc.IsPlaceholder && svc.LastMatch != null && svc.LastMatch.IsExactTitle);

            // ---- 8. 只有 Live 版：未解释 token 只扣分，不淘汰 ----
            string live = Path.Combine(root, "live");
            Directory.CreateDirectory(live);
            WriteLrcFile(Path.Combine(live, "A Singer - Song (Live).lrc"));

            svc = new LyricService { LyricFolder = live };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 只有 Live 版：标题命中 + 括号内 live 只扣分 → 仍加载",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Path.Contains("(Live)", StringComparison.OrdinalIgnoreCase) &&
                  svc.LastMatch.Score < 80);

            // ---- 9. 完全搜不到：占位 ----
            string none = Path.Combine(root, "none");
            Directory.CreateDirectory(none);
            WriteLrcFile(Path.Combine(none, "Other - Different.lrc"));

            svc = new LyricService { LyricFolder = none };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 标题完全搜不到 → 占位（不是乱配）",
                  svc.IsPlaceholder && svc.CurrentLyricPath == null && svc.Lines.Count == 1);

            // ---- 10. 模糊回退 ----
            string fuzzy = Path.Combine(root, "fuzzy");
            Directory.CreateDirectory(fuzzy);
            WriteLrcFile(Path.Combine(fuzzy, "A Singer - Songg.lrc"));

            svc = new LyricService { LyricFolder = fuzzy };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 拼写偏差走模糊回退（TitleFuzzy）",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.TitleFuzzy));

            // ---- 11. 自定义格式插件（KRC 模拟） ----
            string fake = Path.Combine(root, "fake");
            Directory.CreateDirectory(fake);
            File.WriteAllText(Path.Combine(fake, "A Singer - Fake Song.krc"), "krc", new UTF8Encoding(false));

            var krcRegistry = new LyricParserRegistry();
            krcRegistry.Register(new FakeKrcParser());

            svc = new LyricService { LyricFolder = fake, Parsers = krcRegistry };
            svc.LoadAndParse("Fake Song", "A Singer", "");
            Check("R17 自定义格式插件（KRC 模拟）注册后可被匹配/加载",
                  !svc.IsPlaceholder && svc.Lines.Count == 3 &&
                  svc.CurrentOffsetMs == 1234 &&
                  svc.CurrentParserName == "KRC(test)" &&
                  svc.CurrentLyricPath != null &&
                  svc.CurrentLyricPath.EndsWith(".krc", StringComparison.OrdinalIgnoreCase));

            // ---- 12. 高分坏文件解析 0 行 → 落到下一个候选 ----
            string bad = Path.Combine(root, "bad");
            Directory.CreateDirectory(bad);
            File.WriteAllText(Path.Combine(bad, "A Singer - Song.lrc"), "no timestamps here", new UTF8Encoding(false));
            WriteLrcFile(Path.Combine(bad, "Song.lrc"));

            svc = new LyricService { LyricFolder = bad };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 高分坏文件解析 0 行 → 自动落到下一个候选",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  string.Equals(Path.GetFileName(svc.LastMatch.Path), "Song.lrc", StringComparison.OrdinalIgnoreCase));

            // ---- 13. 多歌手变体 ----
            string multi = Path.Combine(root, "multi");
            Directory.CreateDirectory(multi);
            WriteLrcFile(Path.Combine(multi, "A & B - Song.lrc"));

            svc = new LyricService { LyricFolder = multi };
            svc.LoadAndParse("Song", "A", "");
            Check("R17 多歌手文件 A & B 命中元数据歌手 A",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched));

            string multi2 = Path.Combine(root, "multi2");
            Directory.CreateDirectory(multi2);
            WriteLrcFile(Path.Combine(multi2, "A - Song.lrc"));

            svc = new LyricService { LyricFolder = multi2 };
            svc.LoadAndParse("Song", "A & B", "");
            Check("R17 元数据歌手 A & B 拆分变体可命中文件名 A",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched));

            // ---- 14. 元数据混入音频扩展名 ----
            string polluted = Path.Combine(root, "polluted");
            Directory.CreateDirectory(polluted);
            WriteLrcFile(Path.Combine(polluted, "A Singer - Song.lrc"));

            svc = new LyricService { LyricFolder = polluted };
            svc.LoadAndParse("Song.mp3", "A Singer.flac", "Album.mp3");
            Check("R17 元数据混入音频扩展名（Song.mp3 / A Singer.flac）被剥离后命中",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched));

            // ---- 15. 文件名双扩展名 ----
            string doubleExt = Path.Combine(root, "double-ext");
            Directory.CreateDirectory(doubleExt);
            WriteLrcFile(Path.Combine(doubleExt, "A Singer - Song.mp3.lrc"));

            svc = new LyricService { LyricFolder = doubleExt };
            svc.LoadAndParse("Song", "A Singer", "");
            Check("R17 文件名双扩展名 Song.mp3.lrc 也能命中",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched) &&
                  svc.Lines.Count == 2);

            // ---- 16. 紧凑中文文件名（无分隔符） ----
            string compact = Path.Combine(root, "compact");
            Directory.CreateDirectory(compact);
            WriteLrcFile(Path.Combine(compact, "测试歌手测试歌曲.lrc"));

            svc = new LyricService { LyricFolder = compact };
            svc.LoadAndParse("测试歌曲", "测试歌手", "");
            Check("R17 紧凑中文文件名（无分隔符）也能命中",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Flags.HasFlag(LyricMatchFlags.ArtistMatched));

            // ---- 17. 元数据标题自带 (Live)：应优先 Live 版 ----
            string liveMeta = Path.Combine(root, "live-meta");
            Directory.CreateDirectory(liveMeta);
            WriteLrcFile(Path.Combine(liveMeta, "A Singer - Song.lrc"));
            WriteLrcFile(Path.Combine(liveMeta, "A Singer - Song (Live).lrc"));

            svc = new LyricService { LyricFolder = liveMeta };
            svc.LoadAndParse("Song (Live)", "A Singer", "");
            Check("R17 元数据标题自带 (Live)：命中 Live 版（限定词对称加减分）",
                  !svc.IsPlaceholder && svc.LastMatch != null &&
                  svc.LastMatch.Path.Contains("(Live)", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    /* ---------------- R19：V1.2 条件资源请求（KNOWN_SHA64 / NOT_MODIFIED） ---------------- */

    /// <summary>
    /// R19：验证 §9.2/§9.3 的缓存协商：
    /// REQUEST 带 `HAS_KNOWN_SHA64` 且与当前资源 SHA64 相同 → 只回 `ACK(NOT_MODIFIED)`，不传 BEGIN/DATA/END；
    /// 不同 → 正常传输，且 BEGIN 末尾追加同一个 SHA64；空资源同样走 NOT_MODIFIED；V1.1 短 REQUEST 不受影响。
    /// </summary>
    private static void TestResourceNotModified()
    {
        Console.WriteLine("R19 条件资源请求：相同 SHA64 回 NOT_MODIFIED（不传资源）");
        Check("R19 SHA64(\"\") == E3B0C44298FC1C14（SHA-256 前 8 字节）",
              ResourceSha64.Compute(Array.Empty<byte>()) == 0xE3B0C44298FC1C14UL);
        Check("R19 SHA64(\"abc\") == BA7816BF8F01CFEA",
              ResourceSha64.Compute(Encoding.ASCII.GetBytes("abc")) == 0xBA7816BF8F01CFEAUL);

        byte[] coverBytes = { 0xAA, 0xBB, 0xCC, 0xDD };
        ulong coverSha = ResourceSha64.Compute(coverBytes);
        var cover = new NpResourceData(Crc32Ieee.Compute(coverBytes), coverBytes, (byte)NpResFormat.Jpeg, 240, 240);

        byte[] emptyBytes = Array.Empty<byte>();
        ulong emptySha = ResourceSha64.Compute(emptyBytes);
        var emptyCover = new NpResourceData(Crc32Ieee.Compute(emptyBytes), emptyBytes, (byte)NpResFormat.None, 0, 0);

        byte[] CoverRequest(ulong knownSha, bool includeKnown = true)
        {
            byte[] pay = new byte[includeKnown ? 18 : 8];
            NpWriter.WriteU16(pay, 240);
            NpWriter.WriteU16(pay.AsSpan(2), 240);
            pay[4] = (byte)NpResFormat.Jpeg;
            pay[5] = 0;
            if (includeKnown)
            {
                NpWriter.WriteU16(pay.AsSpan(6), NpResRequestFlags.HasKnownSha64);
                NpWriter.WriteU64(pay.AsSpan(8), knownSha);
            }
            return pay;
        }

        byte[] LyricsRequest(ulong knownSha)
        {
            byte[] pay = new byte[10];
            NpWriter.WriteU16(pay, NpResRequestFlags.HasKnownSha64);
            NpWriter.WriteU64(pay.AsSpan(2), knownSha);
            return pay;
        }

        (List<NpFrame> Frames, ResourceSender Sender) Run(
            NpResourceData resource, byte type, byte[] requestPayload, bool remoteCache = true)
        {
            var transport = new RecordingTransport();
            using var scheduler = new NewSendScheduler(transport, frameIntervalMs: 5);
            scheduler.Start();
            using var session = new SessionManager(scheduler);
            if (remoteCache)
            {
                var caps = new NpCaps
                {
                    Caps = NpCapsBits.ResourceCache,
                    MaxImageEdge = 1024,
                    MaxResourceSize = 1024 * 1024
                };
                session.OnFrame(MakeFrame(NpType.System, NpSysCode.HelloAck, caps.ToPayload(), 1, 0, 0));
            }
            var sender = new ResourceSender(session, (t, w, h, f, q) => resource, chunkSize: 64);

            sender.OnFrame(MakeFrame(type, NpResCode.Request, requestPayload, 10, 0x0000002A, 100, NpFlag.AckRequired));
            scheduler.WaitDrainedAsync(500).GetAwaiter().GetResult();
            return (DecodeAll(transport), sender);
        }

        var same = Run(cover, NpType.AlbumCover, CoverRequest(coverSha));
        Check("R19 相同 SHA64：只回 ACK(NOT_MODIFIED)，没有 BEGIN/DATA/END",
              same.Frames.Count == 1 &&
              same.Frames[0].Type == NpType.System && same.Frames[0].Code == NpSysCode.Ack &&
              same.Frames[0].Payload.Span[4] == (byte)NpAckStatus.NotModified &&
              !same.Frames.Any(f => f.Code == NpResCode.Begin || f.Code == NpResCode.Data || f.Code == NpResCode.End));
        Check("R19 相同 SHA64：StatNotModified=1、StatTransfers=0",
              same.Sender.StatNotModified == 1 && same.Sender.StatTransfers == 0);

        var different = Run(cover, NpType.AlbumCover, CoverRequest(coverSha ^ 0xFFFFFFFFFFFFFFFFUL));
        Check("R19 不同 SHA64：ACK(OK) + BEGIN + DATA + END 正常传输",
              HasAnd(different.Frames, f => f.Type == NpType.System && f.Code == NpSysCode.Ack,
                     f => f.Payload.Span[4] == (byte)NpAckStatus.Ok) &&
              different.Frames.Any(f => f.Code == NpResCode.Begin) &&
              different.Frames.Any(f => f.Code == NpResCode.Data) &&
              different.Frames.Any(f => f.Code == NpResCode.End));
        Check("R19 不同 SHA64：StatNotModified=0、StatTransfers=1",
              different.Sender.StatNotModified == 0 && different.Sender.StatTransfers == 1);

        NpFrame begin = different.Frames.First(f => f.Code == NpResCode.Begin);
        Check("R19 BEGIN 追加 SHA64：封面 13+8=21B，值与当前资源一致",
              begin.PayloadLen == 21u &&
              NpReader.ReadU64(begin.Payload.Span[13..]) == coverSha);

        var empty = Run(emptyCover, NpType.AlbumCover, CoverRequest(emptySha));
        Check("R19 空资源 SHA64：同样回 NOT_MODIFIED，不重复走空资源传输",
              empty.Frames.Count == 1 &&
              empty.Frames[0].Payload.Span[4] == (byte)NpAckStatus.NotModified &&
              !empty.Frames.Any(f => f.Code == NpResCode.Begin || f.Code == NpResCode.End) &&
              empty.Sender.StatNotModified == 1);

        var lyrics = Run(cover, NpType.Lyrics, LyricsRequest(coverSha));
        Check("R19 歌词 REQUEST 也支持 KNOWN_SHA64 → NOT_MODIFIED",
              lyrics.Frames.Count == 1 &&
              lyrics.Frames[0].Payload.Span[4] == (byte)NpAckStatus.NotModified &&
              lyrics.Sender.StatNotModified == 1);

        var legacy = Run(cover, NpType.AlbumCover, CoverRequest(0, includeKnown: false), remoteCache: false);
        Check("R19 V1.1 的 8B 封面 REQUEST（无 KNOWN_SHA64）仍正常传输",
              legacy.Frames.Any(f => f.Code == NpResCode.Begin) &&
              legacy.Frames.Any(f => f.Code == NpResCode.End) &&
              legacy.Sender.StatTransfers == 1 && legacy.Sender.StatNotModified == 0);
    }

    /* ---------------- R18：封面状态机（切歌后封面不变仍需就绪） ---------------- */

    /// <summary>
    /// R18：验证 <see cref="ThumbnailState"/> 解决的两类问题：
    /// 1) 切歌后封面字节与上一首相同 → 仍必须重新就绪并通知（不能按旧哈希去重挡掉）；
    /// 2) 同曲目重复事件 / 读取期间切歌 → 保持就绪或丢弃过期结果，不能回 NOT_READY。
    /// </summary>
    private static void TestThumbnailState()
    {
        Console.WriteLine("R18 封面状态机（切歌后封面不变仍需就绪）");

        var state = new ThumbnailState();
        Check("R18 初始：未就绪且无数据", !state.Ready && !state.TryGet(out _));

        bool current = true;
        byte[] cover = { 0x11, 0x22, 0x33 };
        Check("R18 首曲读完：就绪 + 有数据 + 通知上层",
              state.TrySetIfCurrent(() => current, cover, "hashA", out bool notify1) &&
              notify1 && state.Ready && state.TryGet(out byte[]? got1) && ReferenceEquals(got1, cover));

        Check("R18 同曲目同字节重复：保持就绪，不重复通知",
              state.TrySetIfCurrent(() => current, cover, "hashA", out bool notify2) &&
              !notify2 && state.Ready && state.TryGet(out byte[]? got2) && ReferenceEquals(got2, cover));

        state.Reset();
        Check("R18 切歌瞬间：立刻未就绪并清空旧图", !state.Ready && !state.TryGet(out _));

        Check("R18 切歌后封面字节不变：仍通知上层（不能按旧哈希去重挡掉）",
              state.TrySetIfCurrent(() => current, cover, "hashA", out bool notify3) &&
              notify3 && state.Ready && state.TryGet(out byte[]? got3) && ReferenceEquals(got3, cover));

        state.Reset();
        current = false;
        byte[] stale = { 0x44 };
        Check("R18 过期读取结果（读取期间切歌）：丢弃且不把状态写成就绪",
              !state.TrySetIfCurrent(() => current, stale, "hashB", out _) &&
              !state.Ready && !state.TryGet(out _));

        current = true;
        Check("R18 无封面结论：就绪 + data=null（按 §11 回空资源，不是 NOT_READY）",
              state.TrySetIfCurrent(() => current, null, null, out bool notify4) &&
              notify4 && state.Ready && state.TryGet(out byte[]? none) && none == null);
    }

    /* ---------------- R20：媒体事件排序闸门 ---------------- */

    /// <summary>
    /// R20：验证 <see cref="MediaUpdateGate"/> 解决的两类问题：
    /// 1) 切歌过渡期的空属性事件 / 旧会话在途事件**不应用**，不能把同曲目正在读取的有效属性/封面作废；
    /// 2) 切会话时所有在途读取失效，新事件仍能正常应用。
    /// </summary>
    private static void TestMediaUpdateGate()
    {
        Console.WriteLine("R20 媒体事件排序闸门（空事件/旧会话不误杀有效读取）");

        var gate = new MediaUpdateGate();
        Check("R20 初始水位为 0", gate.Applied == 0);

        long a = gate.Begin();
        Check("R20 首个有效事件成功应用", gate.TryApply(a) && gate.IsLatest(a));

        // 切歌过渡期：取号后读到空 Title（不应用）
        long empty = gate.Begin();
        Check("R20 空事件取号但不推进水位", gate.Applied == a);
        Check("R20 空事件不会让封面旁支误判过期（IsLatest 仍认 a）", gate.IsLatest(a));

        var gate2 = new MediaUpdateGate();
        long pending = gate2.Begin();          // 有效读取（尚未完成）
        gate2.Begin();                         // 空事件（只取号，不应用）
        Check("R20 空事件之后，较早的有效读取仍可应用", gate2.TryApply(pending));
        Check("R20 有效读取应用后水位等于该事件号", gate2.Applied == pending);

        long newer = gate2.Begin();
        Check("R20 更新的有效事件可覆盖旧事件", gate2.TryApply(newer));
        Check("R20 已应用旧事件被拒绝、旧封面旁支识别为过期",
              !gate2.TryApply(pending) && !gate2.IsLatest(pending) && gate2.IsLatest(newer));

        var gate3 = new MediaUpdateGate();
        long grace = gate3.Begin();
        Check("R20 空会话清场：无更新内容时允许清", gate3.TryClearThrough(grace));
        Check("R20 清场会推进水位（后续旧读取失效）", gate3.IsLatest(grace) && !gate3.TryApply(grace));

        long afterClear = gate3.Begin();
        Check("R20 清场后的新事件仍可应用", gate3.TryApply(afterClear));
        Check("R20 更早的空事件不能清掉已应用的新内容", !gate3.TryClearThrough(grace));

        var gate4 = new MediaUpdateGate();
        long inFlight = gate4.Begin();
        gate4.InvalidateAll();
        Check("R20 切会话：在途读取全部失效", !gate4.TryApply(inFlight) && !gate4.IsLatest(inFlight));
        long next = gate4.Begin();
        Check("R20 切会话后新事件正常应用", gate4.TryApply(next));
    }

    /* ---------------- R23：曲目身份判定（标签 + 有效时长） ---------------- */
    private static void TestTrackChangeDetector()
    {
        Console.WriteLine("R23 曲目身份判定（标签 + 有效时长）");

        MediaObservation Obs(long ms, string title = "同一首歌", string artist = "同一歌手", string album = "同一专辑")
            => new MediaObservation(title, artist, album, ms);

        var d = new TrackChangeDetector();

        Check("R23 首次属性 → Metadata", d.OnMedia(Obs(200_000)) == MediaChangeKind.Metadata);
        Check("R23 同标签同 duration（重复属性）→ None", d.OnMedia(Obs(200_000)) == MediaChangeKind.None);
        Check("R23 标签相同、时长差 2s → Duration", d.OnMedia(Obs(202_000)) == MediaChangeKind.Duration);
        Check("R23 Duration 之后同标签同 duration → None", d.OnMedia(Obs(202_000)) == MediaChangeKind.None);
        Check("R23 标签变化（时长相同）→ Metadata",
            d.OnMedia(new MediaObservation("另一首", "同一歌手", "同一专辑", 202_000)) == MediaChangeKind.Metadata);

        // 时长按"有效值"比较：0 只表示这次没读到
        var d2 = new TrackChangeDetector();
        Check("R23 首次属性（时长未知）→ Metadata", d2.OnMedia(Obs(0)) == MediaChangeKind.Metadata);
        Check("R23 0 → 有效时长：只更新，不通知", d2.OnMedia(Obs(180_000)) == MediaChangeKind.None);
        Check("R23 有效 → 0：不通知，保留旧值", d2.OnMedia(Obs(0)) == MediaChangeKind.None);
        Check("R23 恢复同一有效时长：不通知", d2.OnMedia(Obs(180_000)) == MediaChangeKind.None);

        // 一次属性事件里标签和时长同时变：只发 Metadata（标签优先）
        var d3 = new TrackChangeDetector();
        d3.OnMedia(Obs(200_000));
        Check("R23 标签+时长同时变 → 只发 Metadata",
            d3.OnMedia(new MediaObservation("新歌", "新歌手", "新专辑", 240_000)) == MediaChangeKind.Metadata);
        Check("R23 之后同标签同 duration → None",
            d3.OnMedia(new MediaObservation("新歌", "新歌手", "新专辑", 240_000)) == MediaChangeKind.None);

        // 时长差小于阈值不算换曲
        var d4 = new TrackChangeDetector();
        d4.OnMedia(Obs(200_000));
        Check("R23 时长差 500ms → None", d4.OnMedia(Obs(200_500)) == MediaChangeKind.None);

        // Reset（切会话/清场）后同标签同时长必须重新判 Metadata
        var d5 = new TrackChangeDetector();
        d5.OnMedia(Obs(180_000));
        d5.Reset();
        Check("R23 Reset 后同标签同时长 → Metadata（换源不漏判）",
            d5.OnMedia(Obs(180_000)) == MediaChangeKind.Metadata);
    }



    /* ---------------- R24：封面填充方式（ArtworkFitMode + 留边颜色） ---------------- */

    private static void TestArtworkFit()
    {
        Console.WriteLine("R24 封面填充方式（Fill / Fit / Stretch + 留边颜色）");

        // 4×2 纯白 → 2×4：Fit 缩到 2×1（scale=min(0.5,2)=0.5 → scaledH=max(1,round(1))=1），
        // offsetY=(4-1)/2=1 → 第 1 行是图，第 0/2/3 行是留边（几何位置确定，便于断言）。
        byte[] white = MakePatternPng(4, 2, 4, Colors.White, Colors.White);

        foreach (ArtworkFitMode mode in new[] { ArtworkFitMode.Fill, ArtworkFitMode.Fit, ArtworkFitMode.Stretch })
        {
            ArtworkImage? jpeg = ArtworkProcessor.ProcessToJpeg(white, 2, 4, 85, mode);
            ArtworkImage? png = ArtworkProcessor.ProcessToPng(white, 2, 4, mode);
            ArtworkImage? rgb = ArtworkProcessor.ProcessToRgb565(white, 2, 4, mode);

            Check($"R24 {mode}：三种格式输出都严格 2×4",
                  (jpeg?.Width == 2) && (jpeg?.Height == 4) &&
                  (png?.Width == 2) && (png?.Height == 4) &&
                  (rgb?.Width == 2) && (rgb?.Height == 4));
        }

        // Fit + RGB565：没有 alpha 通道 → 留边是不透明黑 0x0000
        ArtworkImage? fitRgb = ArtworkProcessor.ProcessToRgb565(white, 2, 4, ArtworkFitMode.Fit);
        Check("R24 Fit+RGB565 第 0 行留边 = 0x0000", IsRgb565Row(fitRgb, 0, 2, 0x0000));
        Check("R24 Fit+RGB565 第 1 行图像 = 0xFFFF", IsRgb565Row(fitRgb, 1, 2, 0xFFFF));
        Check("R24 Fit+RGB565 第 3 行留边 = 0x0000", IsRgb565Row(fitRgb, 3, 2, 0x0000));

        // Fit + PNG：唯一带 alpha 的格式 → 留边全透明
        ArtworkImage? fitPng = ArtworkProcessor.ProcessToPng(white, 2, 4, ArtworkFitMode.Fit);
        byte[] pngPixels = DecodeBgra32(fitPng?.Data, 2, 4);
        Check("R24 Fit+PNG 留边透明（A=0）", (pngPixels.Length == 32) && (pngPixels[3] == 0));
        Check("R24 Fit+PNG 图像行不透明（A=255）",
              (pngPixels.Length == 32) && (pngPixels[((1 * 2) + 0) * 4 + 3] == 0xFF));

        // Fit + JPEG：无 alpha → 留边为黑
        ArtworkImage? fitJpeg = ArtworkProcessor.ProcessToJpeg(white, 2, 4, 85, ArtworkFitMode.Fit);
        byte[] jpegPixels = DecodeBgra32(fitJpeg?.Data, 2, 4);
        Check("R24 Fit+JPEG 留边为黑（BGR 都 < 40）",
              (jpegPixels.Length == 32) &&
              (jpegPixels[0] < 40) && (jpegPixels[1] < 40) && (jpegPixels[2] < 40));
        Check("R24 Fit+JPEG 图像行为白（灰度 > 200）",
              (jpegPixels.Length == 32) &&
              (jpegPixels[((1 * 2) + 0) * 4 + 0] > 200) && (jpegPixels[((1 * 2) + 0) * 4 + 1] > 200));

        // Stretch：同一组源/目标不应有留边（4 行全是白）
        ArtworkImage? stretchRgb = ArtworkProcessor.ProcessToRgb565(white, 2, 4, ArtworkFitMode.Stretch);
        bool noBars = true;
        for (int row = 0; row < 4; row++)
        {
            noBars &= IsRgb565Row(stretchRgb, row, 2, 0xFFFF);
        }
        Check("R24 Stretch 无留边（4 行都是白）", noBars);

        // Fill vs Stretch：8×2（左侧 6 列红 / 右侧 2 列蓝）→ 2×1
        //   Fill   : scale=max(2/8,1/2)=0.5 → 4×1，居中裁 x=1..2 → 两列都来自左半（红）
        //   Stretch: 8→2 横向压缩 → 左列红、右列（红红蓝蓝平均）明显带蓝
        byte[] halves = MakePatternPng(8, 2, 6, Colors.Red, Colors.Blue);
        ArtworkImage? fillRgb = ArtworkProcessor.ProcessToRgb565(halves, 2, 1, ArtworkFitMode.Fill);
        ArtworkImage? stretchHalves = ArtworkProcessor.ProcessToRgb565(halves, 2, 1, ArtworkFitMode.Stretch);

        Check("R24 Fill 裁掉两侧 → 两列都是红（B 分量接近 0）",
              (Rgb565Blue(fillRgb, 0, 0) < 8) && (Rgb565Blue(fillRgb, 1, 0) < 8) &&
              (Rgb565Red(fillRgb, 0, 0) > 20));
        Check("R24 Stretch 横向压缩 → 右列混入蓝（B 分量明显 > 0）",
              (Rgb565Blue(stretchHalves, 0, 0) < 8) && (Rgb565Blue(stretchHalves, 1, 0) > 8));
    }

    /// <summary>合成任意尺寸的两色 PNG：<paramref name="splitX"/> 左侧 <paramref name="left"/>、右侧 <paramref name="right"/>。</summary>
    private static byte[] MakePatternPng(int w, int h, int splitX, Color left, Color right)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(left), null, new Rect(0, 0, splitX, h));
            dc.DrawRectangle(new SolidColorBrush(right), null, new Rect(splitX, 0, w - splitX, h));
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));

        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>把编码后的图（PNG/JPEG 自适应）解码成 Bgra32 像素；尺寸不符或解码失败返回空数组。</summary>
    private static byte[] DecodeBgra32(byte[]? encoded, int expectedW, int expectedH)
    {
        if ((encoded == null) || (encoded.Length == 0))
        {
            return Array.Empty<byte>();
        }

        try
        {
            using var ms = new MemoryStream(encoded, writable: false);
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var conv = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            conv.Freeze();

            if ((conv.PixelWidth != expectedW) || (conv.PixelHeight != expectedH))
            {
                return Array.Empty<byte>();
            }

            byte[] buffer = new byte[expectedW * 4 * expectedH];
            conv.CopyPixels(buffer, expectedW * 4, 0);
            return buffer;
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>读 RGB565 像素（低字节在前）。</summary>
    private static ushort Rgb565At(ArtworkImage? img, int x, int y)
    {
        if (img == null)
        {
            return 0xFFFF;
        }

        int offset = ((y * img.Width) + x) * 2;
        return (ushort)(img.Data[offset] | (img.Data[offset + 1] << 8));
    }

    private static int Rgb565Red(ArtworkImage? img, int x, int y) => (Rgb565At(img, x, y) >> 11) & 0x1F;

    private static int Rgb565Blue(ArtworkImage? img, int x, int y) => Rgb565At(img, x, y) & 0x1F;

    private static bool IsRgb565Row(ArtworkImage? img, int row, int width, ushort expected)
    {
        if (img == null)
        {
            return false;
        }

        for (int x = 0; x < width; x++)
        {
            if (Rgb565At(img, x, row) != expected)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>写一个两行的合法 LRC（R17 用）。</summary>
    private static void WriteLrcFile(string path, string first = "第一行", string second = "第二行")
        => File.WriteAllText(path, $"[00:00.00]{first}\n[00:01.00]{second}\n", new UTF8Encoding(false));

    /// <summary>模拟未来的 KRC 解析器：证明 <see cref="ILyricParser"/> 注册后能被匹配/加载。</summary>
    private sealed class FakeKrcParser : ILyricParser
    {
        public string Name => "KRC(test)";

        public IReadOnlyList<string> Extensions => new[] { ".krc" };

        public LyricParseResult Parse(string path) => new LyricParseResult
        {
            ParserName = Name,
            OffsetMs = 1234,
            Lines = new List<LyricLine>
            {
                new LyricLine { Time = TimeSpan.Zero, Content = "KRC 第一行" },
                new LyricLine { Time = TimeSpan.FromSeconds(1), Content = "KRC 第二行", Translation = "翻译" },
                new LyricLine { Time = TimeSpan.FromSeconds(2), Content = "KRC 第三行" },
            },
        };
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        // 回归用开关：让封面以"空资源"回应（§11 的"没有封面"路径）
        _emptyCover = args.Contains("--no-cover");

        // 端到端握手模式：dotnet run -- --tcp 127.0.0.1:9100
        // （对端用 A_tools/mock_esp32_new.py，它跑的是 ref_c 编出来的真 C 代码）
        if ((args.Length >= 2) && (args[0] == "--tcp"))
        {
            return TcpHandshakeDemo(args[1]).GetAwaiter().GetResult();
        }

        // COM 端到端：dotnet run -- --com COM22 115200
        // （mock 用配对的那一端：python mock_esp32_new.py --transport com --com COM23 --baud 115200）
        if ((args.Length >= 2) && (args[0] == "--com"))
        {
            int baud = (args.Length >= 3) && int.TryParse(args[2], out int b) ? b : 115200;
            return ComHandshakeDemo(args[1], baud).GetAwaiter().GetResult();
        }

        // SMTC 真源探针：dotnet run -- --tcp-smtc 127.0.0.1:9100 20
        // （P6 定位"数据源抖动把 500ms 节拍打成高频"用；WinRT 调用放到线程池上避免 STA 死锁）
        if ((args.Length >= 2) && (args[0] == "--tcp-smtc"))
        {
            int secs = (args.Length >= 3) ? int.Parse(args[2]) : 20;
            return Task.Run(() => SmtcTimelineProbe(args[1], secs)).GetAwaiter().GetResult();
        }

        Console.WriteLine("=== New Protocol V1.2  C# 编解码层自测 ===");
        Console.WriteLine($"HeaderLenFixed={NpConstants.HeaderLenFixed}  MaxHeaderLen={NpConstants.MaxHeaderLen}  " +
                          $"MaxPayloadLen={NpConstants.MaxPayloadLen}  MaxFrameLen={NpConstants.MaxFrameLen}\n");

        TestCrc();
        Console.WriteLine();
        TestDecode();
        Console.WriteLine();
        TestEncode();
        Console.WriteLine();
        TestChunked();
        Console.WriteLine();
        TestResync();
        Console.WriteLine();
        TestSticky();
        Console.WriteLine();
        TestRgb565();
        Console.WriteLine();
        TestOffsetSource();
        Console.WriteLine();
        TestTimelineSchedule();
        Console.WriteLine();
        TestConfig();
        Console.WriteLine();
        TestAckFlags();
        Console.WriteLine();
        TestEmptyCover();
        Console.WriteLine();
        TestReconnectControl();
        Console.WriteLine();
        TestAppInfo();
        Console.WriteLine();
        TestLyricResource();
        Console.WriteLine();
        TestLyricParserBounds();
        Console.WriteLine();
        TestLyricMatching();
        Console.WriteLine();
        TestThumbnailState();
        Console.WriteLine();
        TestMediaUpdateGate();
        Console.WriteLine();
        TestTrackChangeDetector();
        Console.WriteLine();
        TestArtworkFit();
        Console.WriteLine();
        TestResourceNotModified();

        Console.WriteLine($"\n=== 通过 {_pass} 项，失败 {_fail} 项 ===");
        return _fail == 0 ? 0 : 1;
    }
}
