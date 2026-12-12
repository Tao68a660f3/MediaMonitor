using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaMonitor.Tools
{
    /// <summary>
    /// 压缩后的封面图。刻意不带任何协议语义（没有指令号、没有格式字节、没有分片信息）：
    /// 目的是让"抓取 → 压缩"与"怎么发给硬件"彻底解耦，后续新协议定稿后直接用这里的字节即可。
    /// </summary>
    public sealed record ArtworkImage(byte[] Data, int Width, int Height);

    /// <summary>
    /// 封面在**对端请求尺寸**内的填充方式（三种都保证输出尺寸严格等于请求的 W×H）。
    /// </summary>
    public enum ArtworkFitMode
    {
        /// <summary>等比填满 + 居中裁剪：不留边，可能裁掉边缘（默认，历史行为）。</summary>
        Fill,

        /// <summary>等比适应 + 居中留边：整图可见；PNG 留边透明，JPEG / RGB565 留边不透明黑。</summary>
        Fit,

        /// <summary>直接拉伸到目标尺寸：铺满、无留边，但宽高比失真。</summary>
        Stretch
    }

    /// <summary>
    /// SMTC 封面原始字节 → 指定分辨率的重编码。
    ///
    /// <para><b>尺寸策略</b>：输出尺寸与目标<b>严格一致</b>（要 600×600 就给 600×600）。
    /// 怎么填满这个框由 <see cref="ArtworkFitMode"/> 决定：
    /// <see cref="ArtworkFitMode.Fill"/>（默认，等比填满 + 居中裁剪）、
    /// <see cref="ArtworkFitMode.Fit"/>（等比适应 + 居中留边）、
    /// <see cref="ArtworkFitMode.Stretch"/>（直接拉伸，会变形）。
    /// 原图比目标小则本次为放大（是否提示由调用方决定）。</para>
    ///
    /// <para><b>依赖</b>：只用 WPF 自带的 <c>System.Windows.Media.Imaging</c>（PresentationCore），
    /// 不引入任何 NuGet 包；可在后台线程调用（产出的 <see cref="BitmapSource"/> 内部已 Freeze）。</para>
    /// </summary>
    public static class ArtworkProcessor
    {
        /// <summary>JPEG 默认质量（1~100）</summary>
        public const int DefaultQuality = 85;

        /// <summary>只解析图片头拿原始尺寸（不做像素解码）。图片损坏/格式不支持时返回 false。</summary>
        public static bool TryGetPixelSize(byte[]? raw, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (raw == null || raw.Length == 0)
                return false;

            try
            {
                using var ms = new MemoryStream(raw, writable: false);
                // DelayCreation：只读头部元数据，不解码像素（大图也不吃内存）
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                width = frame.PixelWidth;
                height = frame.PixelHeight;
                return width > 0 && height > 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[封面] 读取尺寸失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>缩放并重编码为 JPEG（有损，体积小，适合带宽受限的链路）。失败返回 null。</summary>
        public static ArtworkImage? ProcessToJpeg(byte[]? raw, int width, int height,
                                                  int quality = DefaultQuality,
                                                  ArtworkFitMode fit = ArtworkFitMode.Fill)
            => Encode(Prepare(raw, width, height, fit, opaqueBackground: true),
                      () => new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) });

        /// <summary>
        /// 缩放并重编码为 PNG（无损，体积大；给将来的 1-bit / 调色板屏留路）。失败返回 null。
        /// <para><see cref="ArtworkFitMode.Fit"/> 的留边是**透明**的：PNG 是三种格式里唯一带 alpha 通道的。</para>
        /// </summary>
        public static ArtworkImage? ProcessToPng(byte[]? raw, int width, int height,
                                                 ArtworkFitMode fit = ArtworkFitMode.Fill)
            => Encode(Prepare(raw, width, height, fit, opaqueBackground: false), () => new PngBitmapEncoder());

        /// <summary>
        /// 缩放并转成**未压缩 RGB565**（规范 §11.1 的 `RAW_RGB565`：2 B/像素、低字节在前）。
        /// 输出长度为 `width * height * 2`，可直接 blit 到常见 SPI 屏 / LVGL 缓冲。
        /// <para>RGB565 没有 alpha 通道，<see cref="ArtworkFitMode.Fit"/> 的留边是不透明黑（`0x0000`）。</para>
        /// </summary>
        public static ArtworkImage? ProcessToRgb565(byte[]? raw, int width, int height,
                                                    ArtworkFitMode fit = ArtworkFitMode.Fill)
        {
            BitmapSource? src = Prepare(raw, width, height, fit, opaqueBackground: true);
            if (src == null)
            {
                return null;
            }

            try
            {
                var conv = new FormatConvertedBitmap(src, PixelFormats.Bgr565, null, 0);
                conv.Freeze();

                int stride = conv.PixelWidth * 2;
                byte[] pixels = new byte[stride * conv.PixelHeight];
                conv.CopyPixels(pixels, stride, 0);

                return new ArtworkImage(pixels, conv.PixelWidth, conv.PixelHeight);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[封面] 转 RGB565 失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>把位图编码成图片字节</summary>
        private static ArtworkImage? Encode(BitmapSource? source, Func<BitmapEncoder> encoderFactory)
        {
            if (source == null)
            {
                return null;
            }

            try
            {
                BitmapEncoder encoder = encoderFactory();
                encoder.Frames.Add(BitmapFrame.Create(source));

                using var outMs = new MemoryStream();
                encoder.Save(outMs);

                return new ArtworkImage(outMs.ToArray(), source.PixelWidth, source.PixelHeight);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[封面] 重编码失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 解码 + 按 <paramref name="fit"/> 处理成"严格 width×height"的冻结位图。
        ///
        /// <para><paramref name="opaqueBackground"/> 只影响 <see cref="ArtworkFitMode.Fit"/> 的留边：
        /// <c>true</c> = 不透明黑（JPEG / RGB565，它们没有 alpha 通道）；
        /// <c>false</c> = 全透明（PNG）。</para>
        /// </summary>
        private static BitmapSource? Prepare(byte[]? raw, int width, int height,
                                             ArtworkFitMode fit, bool opaqueBackground)
        {
            if (raw == null || raw.Length == 0) return null;
            if (width <= 0 || height <= 0) return null;
            if (!TryGetPixelSize(raw, out int srcW, out int srcH)) return null;

            try
            {
                return fit switch
                {
                    ArtworkFitMode.Fit => FitInto(raw, width, height, srcW, srcH, opaqueBackground),
                    ArtworkFitMode.Stretch => Decode(raw, width, height),
                    _ => FillAndCrop(raw, width, height, srcW, srcH),
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[封面] 解码/缩放失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>按指定像素尺寸解码（两个维度同时给出 = 让 WIC 缩放到该尺寸）。</summary>
        private static BitmapSource Decode(byte[] raw, int width, int height)
        {
            var decoded = new BitmapImage();
            using (var src = new MemoryStream(raw, writable: false))
            {
                decoded.BeginInit();
                decoded.CacheOption = BitmapCacheOption.OnLoad;   // 立刻解码，src 可随即释放
                decoded.DecodePixelWidth = width;
                decoded.DecodePixelHeight = height;
                decoded.StreamSource = src;
                decoded.EndInit();
            }
            decoded.Freeze();
            return decoded;
        }

        /// <summary>等比**填满**目标框（scale = max），再居中裁剪：不留边、可能裁掉边缘。</summary>
        private static BitmapSource FillAndCrop(byte[] raw, int width, int height, int srcW, int srcH)
        {
            // 1) 等比填满：两边都 >= 目标，多出来的部分下面居中裁掉。
            //    解码阶段直接把 DecodePixel* 设成"缩放后的尺寸"（两个维度同时给，宽高比与源一致），
            //    这样只做一次 WIC 缩放，不做二次采样。
            double scale = Math.Max(width / (double)srcW, height / (double)srcH);
            int scaledW = Math.Max(width, (int)Math.Round(srcW * scale));
            int scaledH = Math.Max(height, (int)Math.Round(srcH * scale));

            BitmapSource decoded = Decode(raw, scaledW, scaledH);

            // 2) 居中裁剪到严格目标尺寸（缩放取整可能差 1px，做边界钳位，避免越界）
            if (decoded.PixelWidth == width && decoded.PixelHeight == height)
            {
                return decoded;
            }

            int x = Math.Max(0, (decoded.PixelWidth - width) / 2);
            int y = Math.Max(0, (decoded.PixelHeight - height) / 2);
            int cw = Math.Min(width, decoded.PixelWidth - x);
            int ch = Math.Min(height, decoded.PixelHeight - y);

            var cropped = new CroppedBitmap(decoded, new Int32Rect(x, y, cw, ch));
            cropped.Freeze();
            return cropped;
        }

        /// <summary>
        /// 等比**适应**目标框（scale = min），居中贴到 width×height 画布上。
        /// 画布底色：<paramref name="opaqueBackground"/> ? 不透明黑 : 全透明。
        /// </summary>
        private static BitmapSource FitInto(byte[] raw, int width, int height,
                                            int srcW, int srcH, bool opaqueBackground)
        {
            double scale = Math.Min(width / (double)srcW, height / (double)srcH);
            int scaledW = Math.Clamp((int)Math.Round(srcW * scale), 1, width);
            int scaledH = Math.Clamp((int)Math.Round(srcH * scale), 1, height);

            if ((scaledW == width) && (scaledH == height))
            {
                return Decode(raw, width, height);     // 宽高比正好吻合：没有留边，无需合成
            }

            // 统一转 Bgra32 再逐行搬运：一次格式转换，画布按目标格式决定 alpha。
            var inner = new FormatConvertedBitmap(Decode(raw, scaledW, scaledH), PixelFormats.Bgra32, null, 0);
            inner.Freeze();

            int targetStride = width * 4;
            byte[] canvas = new byte[targetStride * height];
            if (opaqueBackground)
            {
                // 不透明黑：RGB 本来就是 0，只把 alpha 填满（JPEG / RGB565 会丢掉 alpha）
                for (int i = 3; i < canvas.Length; i += 4)
                {
                    canvas[i] = 0xFF;
                }
            }

            int srcStride = inner.PixelWidth * 4;
            byte[] pixels = new byte[srcStride * inner.PixelHeight];
            inner.CopyPixels(pixels, srcStride, 0);

            int offsetX = (width - inner.PixelWidth) / 2;
            int offsetY = (height - inner.PixelHeight) / 2;
            for (int row = 0; row < inner.PixelHeight; row++)
            {
                Buffer.BlockCopy(pixels, row * srcStride,
                                 canvas, ((offsetY + row) * targetStride) + (offsetX * 4), srcStride);
            }

            var composed = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, canvas, targetStride);
            composed.Freeze();
            return composed;
        }
    }
}
