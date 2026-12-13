using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ClassicDrawingAttachment
    {
        [JsonRequired] public string Path { get; set; } = "";
        [JsonRequired] public string Base64 { get; set; } = "";
    }

    internal sealed class ClassicDrawingAttachments
    {
        internal const int MaxCount = 16;
        internal const int MaxPathLength = 256;
        private const int MaxImageBytes = 128 * 1024;
        internal const int MaxBase64Length = ((MaxImageBytes + 2) / 3) * 4;
        private readonly Dictionary<string, Image> images = new(StringComparer.OrdinalIgnoreCase);

        internal sealed class Image(string path, string mimeType, byte[] bytes, string sha256, int width, int height)
        {
            public string Path { get; } = path;
            public string MimeType { get; } = mimeType;
            public string Sha256 { get; } = sha256;
            public int Width { get; } = width;
            public int Height { get; } = height;
            internal string DataUri => "data:" + MimeType + ";base64," + Convert.ToBase64String(bytes);
            public bool Used { get; set; }
        }

        internal ClassicDrawingAttachments(ClassicDrawingAttachment[]? supplied)
        {
            if (supplied == null) return;
            if (supplied.Length > MaxCount) throw new ArgumentException("预览最多接收 16 张图片附件。");
            var validated = new Dictionary<(string Hash, string Mime), (int Width, int Height)>();
            int totalBytes = 0;
            foreach (var entry in supplied)
            {
                if (entry == null || !TryPath(entry.Path, out string path) || MimeType(path) is not string mime
                    || entry.Base64 == null || entry.Base64.Length == 0 || entry.Base64.Length > MaxBase64Length)
                    throw new ArgumentException("图片附件需要安全的 PNG/JPEG 相对路径和有界 Base64 内容。");
                if (images.ContainsKey(path)) throw new ArgumentException("图片附件路径重复。");
                byte[] bytes;
                try { bytes = Convert.FromBase64String(entry.Base64); }
                catch (FormatException ex) { throw new ArgumentException("图片附件 Base64 无效。", ex); }
                totalBytes += bytes.Length;
                if (bytes.Length > MaxImageBytes || totalBytes > 256 * 1024) throw new ArgumentException("图片附件单张限 128 KiB，合计限 256 KiB。");
                string hash = TextListDocument.Hash(bytes);
                if (!validated.TryGetValue((hash, mime), out var size))
                {
                    bool png = mime == "image/png";
                    size = png ? PngSize(bytes) : JpegSize(bytes);
                    if (!ValidSize(size.Width, size.Height))
                        throw new ArgumentException("图片附件结构、格式或尺寸无效，最长边限 4096 像素，总像素限 4194304。");
                    WindowsDrawingImage.VerifyPixels(bytes, png, (uint)size.Width, (uint)size.Height);
                    validated.Add((hash, mime), size);
                }
                images.Add(path, new Image(path, mime, bytes, hash, size.Width, size.Height));
            }
        }

        internal Image[] Summary() => images.Values.ToArray();

        internal (Image? Asset, string? Issue) Resolve(XElement item)
        {
            var fields = item.Elements().Where(e => e.Name == "AttributeList" || e.Name == "LinkList").Elements()
                .Where(e => (e.Name == "Graphic" || e.Name == "Image") && e.Attribute("external") != null).Take(2).ToArray();
            if (fields.Length == 0)
                return (null, item.Name.LocalName is "Hmi.Screen.GraphicView" or "Hmi.Screen.GraphicIOField" ? "unsupportedImageReference" : null);
            if (fields.Length != 1 || !string.Equals((string?)fields[0].Attribute("external"), "path", StringComparison.OrdinalIgnoreCase)
                || fields[0].Nodes().Any(n => n is not XText) || !TryPath(fields[0].Value, out string path) || MimeType(path) == null)
                return (null, "unsupportedImageReference");
            return images.TryGetValue(path, out var asset) ? (asset, null) : (null, "missingAttachment");
        }

        private static bool TryPath(string? input, out string path)
        {
            path = "";
            if (input == null || input.Length == 0 || input.Length > MaxPathLength) return false;
            path = input.Replace('\\', '/');
            try { TransferFiles.ValidateRelativePath(path); return true; }
            catch (ArgumentException) { return false; }
        }

        private static string? MimeType(string path) => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
            : path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : null;

        // 先用有界容器读取拒绝超尺寸和动画，再调用系统解码器。
        private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private static int Word(byte[] bytes, int offset) => (bytes[offset] << 8) | bytes[offset + 1];
        private static int Dword(byte[] bytes, int offset) => (Word(bytes, offset) << 16) | Word(bytes, offset + 2);
        private static bool Chunk(byte[] bytes, int offset, string name) => bytes[offset] == name[0] && bytes[offset + 1] == name[1]
            && bytes[offset + 2] == name[2] && bytes[offset + 3] == name[3];
        private static bool ValidSize(int width, int height) => width >= 1 && height >= 1 && width <= 4096 && height <= 4096
            && (long)width * height <= 4194304;

        private static (int Width, int Height) PngSize(byte[] bytes)
        {
            if (bytes.Length < 45 || !bytes.Take(8).SequenceEqual(PngSignature)
                || Dword(bytes, 8) != 13 || !Chunk(bytes, 12, "IHDR")) return default;
            int width = Dword(bytes, 16), height = Dword(bytes, 20), depth = bytes[24];
            if (!ValidSize(width, height) || bytes[26] != 0 || bytes[27] != 0 || bytes[28] > 1) return default;
            int channels = bytes[25] switch
            {
                0 when depth is 1 or 2 or 4 or 8 or 16 => 1,
                2 when depth is 8 or 16 => 3,
                3 when depth is 1 or 2 or 4 or 8 => 1,
                4 when depth is 8 or 16 => 2,
                6 when depth is 8 or 16 => 4,
                _ => 0
            };
            if (channels == 0) return default;
            using var pixels = new MemoryStream();
            bool data = false, dataEnded = false;
            for (int offset = 8; offset <= bytes.Length - 12;)
            {
                int length = Dword(bytes, offset);
                if (length < 0 || length > bytes.Length - offset - 12) return default;
                int kind = offset + 4;
                uint crc = ~TransferFiles.UpdateCrc32(uint.MaxValue, bytes, kind, length + 4);
                if (crc != unchecked((uint)Dword(bytes, kind + 4 + length))) return default;
                if (Chunk(bytes, kind, "acTL") || Chunk(bytes, kind, "fcTL") || Chunk(bytes, kind, "fdAT")
                    || offset != 8 && Chunk(bytes, kind, "IHDR")) return default;
                offset += length + 12;
                if (Chunk(bytes, kind, "IEND"))
                {
                    if (!data || length != 0 || offset != bytes.Length) return default;
                    VerifyPngRows(pixels, width, height, depth * channels, bytes[28] == 1);
                    return (width, height);
                }
                if (Chunk(bytes, kind, "IDAT"))
                {
                    if (dataEnded) return default;
                    data = true;
                    pixels.Write(bytes, kind + 4, length);
                }
                else if (data) dataEnded = true;
            }
            return default;
        }

        private static void VerifyPngRows(MemoryStream pixels, int width, int height, int bitsPerPixel, bool interlaced)
        {
            const uint adlerModulus = 65521;
            int length = (int)pixels.Length;
            byte[] compressed = pixels.GetBuffer();
            if (length < 7 || (compressed[0] & 15) != 8 || (compressed[0] >> 4) > 7
                || Word(compressed, 0) % 31 != 0 || (compressed[1] & 32) != 0)
                throw new ArgumentException("PNG 附件的 zlib 头无效。");

            using var payload = new MemoryStream(compressed, 2, length - 6, writable: false);
            using var inflater = new DeflateStream(payload, CompressionMode.Decompress);
            var row = new byte[1 + (width * bitsPerPixel + 7) / 8];
            uint a = 1, b = 0;
            void ReadPass(int firstX, int firstY, int stepX, int stepY)
            {
                if (firstX >= width || firstY >= height) return;
                int passWidth = (width - firstX + stepX - 1) / stepX;
                int rowBytes = 1 + (passWidth * bitsPerPixel + 7) / 8;
                for (int y = firstY; y < height; y += stepY)
                {
                    for (int offset = 0; offset < rowBytes;)
                    {
                        int read = inflater.Read(row, offset, rowBytes - offset);
                        if (read == 0) throw new ArgumentException("PNG 附件的压缩像素行不完整。");
                        offset += read;
                    }
                    if (row[0] > 4) throw new ArgumentException("PNG 附件包含无效的像素行滤波类型。");
                    for (int i = 0; i < rowBytes; i++)
                    {
                        a += row[i];
                        if (a >= adlerModulus) a -= adlerModulus;
                        b += a;
                        if (b >= adlerModulus) b -= adlerModulus;
                    }
                }
            }

            try
            {
                if (!interlaced) ReadPass(0, 0, 1, 1);
                else
                {
                    // Adam7 的七次扫描分别有自己的行宽和滤波字节。
                    ReadPass(0, 0, 8, 8);
                    ReadPass(4, 0, 8, 8);
                    ReadPass(0, 4, 4, 8);
                    ReadPass(2, 0, 4, 4);
                    ReadPass(0, 2, 2, 4);
                    ReadPass(1, 0, 2, 2);
                    ReadPass(0, 1, 1, 2);
                }
                if (inflater.ReadByte() != -1 || ((b << 16) | a) != unchecked((uint)Dword(compressed, length - 4)))
                    throw new ArgumentException("PNG 附件的像素长度或 Adler-32 校验无效。");
            }
            catch (InvalidDataException ex) { throw new ArgumentException("PNG 附件的压缩像素数据损坏。", ex); }
        }

        private static (int Width, int Height) JpegSize(byte[] bytes)
        {
            if (bytes.Length < 12 || bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[bytes.Length - 2] != 0xff || bytes[bytes.Length - 1] != 0xd9) return default;
            (int Width, int Height) size = default;
            for (int offset = 2; offset < bytes.Length - 2;)
            {
                if (bytes[offset++] != 0xff) return default;
                while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
                if (offset > bytes.Length - 5) return default;
                int marker = bytes[offset++];
                int length = Word(bytes, offset);
                if (marker is 0 or 1 or >= 0xd0 and <= 0xd9 || length < 2 || length > bytes.Length - offset - 2) return default;
                if (marker is 0xc0 or 0xc1 or 0xc2)
                {
                    if (size != default || length < 11 || bytes[offset + 2] != 8 || bytes[offset + 7] is < 1 or > 4
                        || length != 8 + 3 * bytes[offset + 7]) return default;
                    size = (Word(bytes, offset + 5), Word(bytes, offset + 3));
                }
                if (marker == 0xda) return length >= 8 && offset + length < bytes.Length - 2 ? size : default;
                offset += length;
            }
            return default;
        }
    }

    internal static class WindowsDrawingImage
    {
        private static readonly Guid PngDecoder = new Guid("389ea17b-5078-4cde-b6ef-25c15175c751");
        private static readonly Guid JpegDecoder = new Guid("9456a480-e88b-43ea-9e73-0b2d9b71b1ca");
        private const int ComChangedMode = unchecked((int)0x80010106);

        internal static void VerifyPixels(byte[] bytes, bool png, uint width, uint height)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("图片附件像素校验需要 Windows 图像组件。");

            int initialized = CoInitializeEx(IntPtr.Zero, 0);
            if (initialized != ComChangedMode) Marshal.ThrowExceptionForHR(initialized);
            IStream? stream = null;
            BitmapDecoder? decoder = null;
            BitmapFrame? frame = null;
            try
            {
                Guid decoderClass = png ? PngDecoder : JpegDecoder;
                Guid decoderInterface = typeof(BitmapDecoder).GUID;
                Marshal.ThrowExceptionForHR(CoCreateInstance(ref decoderClass, IntPtr.Zero, 1, ref decoderInterface, out decoder));
                Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(IntPtr.Zero, true, out stream));
                stream.Write(bytes, bytes.Length, IntPtr.Zero);
                stream.Seek(0, 0, IntPtr.Zero);
                decoder.Initialize(stream, 0);
                decoder.GetFrameCount(out uint frames);
                if (frames != 1) throw new ArgumentException("图片附件必须包含一帧静态图像。");
                decoder.GetFrame(0, out frame);
                frame.GetSize(out uint actualWidth, out uint actualHeight);
                if (actualWidth != width || actualHeight != height) throw new ArgumentException("图片附件的解码尺寸与容器声明不一致。");
                // 预检已限制总像素。每像素保留 8 字节以容纳 PNG 的 16 位 RGBA。
                uint stride = width * 8;
                uint bufferBytes = stride * height;
                IntPtr buffer = Marshal.AllocHGlobal((int)bufferBytes);
                try { frame.CopyPixels(IntPtr.Zero, stride, bufferBytes, buffer); }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            catch (COMException ex) { throw new ArgumentException("图片附件像素无法解码。", ex); }
            finally
            {
                if (frame != null) Marshal.ReleaseComObject(frame);
                if (decoder != null) Marshal.ReleaseComObject(decoder);
                if (stream != null) Marshal.ReleaseComObject(stream);
                if (initialized >= 0) CoUninitialize();
            }
        }

        [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
        [DllImport("ole32.dll", ExactSpelling = true)] private static extern void CoUninitialize();
        [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CreateStreamOnHGlobal(IntPtr memory,
            [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease, out IStream stream);
        [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CoCreateInstance(ref Guid classId, IntPtr outer,
            uint context, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out BitmapDecoder decoder);

        // 方法顺序对应 Windows SDK 的 IWICBitmapDecoder 与 IWICBitmapSource。
        [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface BitmapDecoder
        {
            void QueryCapability(IStream stream, out uint capability);
            void Initialize(IStream stream, uint cacheOptions);
            void GetContainerFormat(out Guid format);
            void GetDecoderInfo(out IntPtr info);
            void CopyPalette(IntPtr palette);
            void GetMetadataQueryReader(out IntPtr reader);
            void GetPreview(out IntPtr preview);
            void GetColorContexts(uint count, IntPtr contexts, out uint actualCount);
            void GetThumbnail(out IntPtr thumbnail);
            void GetFrameCount(out uint count);
            void GetFrame(uint index, out BitmapFrame frame);
        }

        [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface BitmapFrame
        {
            void GetSize(out uint width, out uint height);
            void GetPixelFormat(out Guid format);
            void GetResolution(out double x, out double y);
            void CopyPalette(IntPtr palette);
            void CopyPixels(IntPtr rectangle, uint stride, uint bufferBytes, IntPtr buffer);
        }
    }
}
