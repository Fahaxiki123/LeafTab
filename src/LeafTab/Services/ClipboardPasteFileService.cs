using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeafTab.Interop;
using LeafTab.Shared;

namespace LeafTab.Services
{
    internal static class ClipboardPasteFileService
    {
        internal const int MaxTextBytes = 16 * 1024 * 1024;
        internal const int MaxPngBytes = 64 * 1024 * 1024;
        internal const int MaxCollisionAttempts = 500;
        private const long MaxBitmapPixels = 64L * 1024 * 1024;

        private static readonly UTF8Encoding s_utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly byte[] s_pngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        public static (bool Ok, string? CreatedFileName, string Message) TryPasteClipboardAsFile(
            string targetDirectory,
            bool useTimestampNaming = true)
        {
            if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
                return (false, null, "当前目录不支持直接粘贴为文件。");

            try
            {
                return TryExecuteWithClipboardRetry(() =>
                {
                    // Priority (a): native PNG stream on clipboard (preserves original transparency & compression)
                    byte[]? rawPng = TryReadClipboardPngBytes();
                    if (rawPng != null)
                        return TrySaveRawPngPayload(targetDirectory, rawPng, useTimestampNaming);

                    // Priority (b): WPF BitmapSource image with all-zero-alpha Win32 DIB repair
                    if (System.Windows.Clipboard.ContainsImage())
                    {
                        BitmapSource? image = System.Windows.Clipboard.GetImage();
                        if (image != null)
                            return TrySaveBitmapPayload(targetDirectory, image, useTimestampNaming);
                    }

                    // Priority (c): plain text payload (UTF-8 without BOM, capped at 16 MB)
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        string text = System.Windows.Clipboard.GetText();
                        if (!string.IsNullOrEmpty(text))
                            return TrySaveTextPayload(targetDirectory, text, useTimestampNaming);
                    }

                    return (false, null, "剪贴板中没有可粘贴为文件的图片或文本。");
                });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("clipboard-paste-file-failed", ex);
                return (false, null, $"粘贴为文件失败：{ex.Message}");
            }
        }

        internal static (bool Ok, string? CreatedFileName, string Message) TrySaveRawPngPayload(
            string targetDirectory,
            byte[] pngBytes,
            bool useTimestampNaming = true,
            DateTime? timestamp = null,
            bool notifyShell = true)
        {
            if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
                return (false, null, "当前目录不支持直接粘贴为文件。");

            if (!HasPngMagic(pngBytes))
                return (false, null, "剪贴板中的 PNG 数据格式无效。");

            if (pngBytes.Length > MaxPngBytes)
                return (false, null, "剪贴板图片体积过大，无法粘贴为文件。");

            string baseName = useTimestampNaming
                ? $"截图_{(timestamp ?? DateTime.Now):yyyyMMdd_HHmmss}"
                : "剪贴板图片";

            return WriteBytesAtomically(targetDirectory, baseName, ".png", pngBytes, notifyShell);
        }

        internal static (bool Ok, string? CreatedFileName, string Message) TrySaveBitmapPayload(
            string targetDirectory,
            BitmapSource source,
            bool useTimestampNaming = true,
            DateTime? timestamp = null,
            bool notifyShell = true)
        {
            if (source == null)
                return (false, null, "剪贴板中没有可粘贴为文件的图片或文本。");

            if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
                return (false, null, "当前目录不支持直接粘贴为文件。");

            byte[]? pngBytes = EncodeBitmapSourceToPngBytes(source);
            if (pngBytes == null)
                return (false, null, "剪贴板图片尺寸无效或超过上限，无法保存。");

            return TrySaveRawPngPayload(targetDirectory, pngBytes, useTimestampNaming, timestamp, notifyShell);
        }

        internal static (bool Ok, string? CreatedFileName, string Message) TrySaveTextPayload(
            string targetDirectory,
            string text,
            bool useTimestampNaming = true,
            DateTime? timestamp = null,
            bool notifyShell = true)
        {
            if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
                return (false, null, "当前目录不支持直接粘贴为文件。");

            if (string.IsNullOrEmpty(text))
                return (false, null, "剪贴板中没有可粘贴为文件的图片或文本。");

            int utf8ByteCount = s_utf8NoBom.GetByteCount(text);
            if (utf8ByteCount > MaxTextBytes)
                return (false, null, "剪贴板文本超过 16 MB 限制，无法粘贴为文件。");

            byte[] bytes = s_utf8NoBom.GetBytes(text);
            string baseName = useTimestampNaming
                ? $"文本_{(timestamp ?? DateTime.Now):yyyyMMdd_HHmmss}"
                : "剪贴板文本";

            return WriteBytesAtomically(targetDirectory, baseName, ".txt", bytes, notifyShell);
        }

        internal static byte[]? EncodeBitmapSourceToPngBytes(BitmapSource source)
        {
            if (source == null)
                return null;

            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > MaxBitmapPixels)
                return null;

            BitmapSource bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            int stride = checked(width * 4);
            byte[] pixels = new byte[checked(stride * height)];
            bgra.CopyPixels(pixels, stride, 0);

            // Classic Win32 DIB bug: many apps place 32-bit RGB bitmaps on the clipboard with
            // every alpha byte zeroed, making encoded PNGs completely transparent unless repaired.
            bool allAlphaZero = true;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    allAlphaZero = false;
                    break;
                }
            }

            BitmapSource finalBitmap = bgra;
            if (allAlphaZero)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }

                double dpiX = source.DpiX > 0 ? source.DpiX : 96.0;
                double dpiY = source.DpiY > 0 ? source.DpiY : 96.0;
                BitmapSource opaque = BitmapSource.Create(
                    width,
                    height,
                    dpiX,
                    dpiY,
                    PixelFormats.Bgra32,
                    null,
                    pixels,
                    stride);
                opaque.Freeze();
                finalBitmap = opaque;
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(finalBitmap));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }

        internal static (bool Ok, string? CreatedFileName, string Message) WriteBytesAtomically(
            string targetDirectory,
            string baseName,
            string extension,
            byte[] content,
            bool notifyShell = true)
        {
            if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
                return (false, null, "当前目录不支持直接粘贴为文件。");

            for (int attempt = 1; attempt <= MaxCollisionAttempts; attempt++)
            {
                string fileName = attempt == 1
                    ? baseName + extension
                    : $"{baseName} ({attempt}){extension}";
                string fullPath = Path.Combine(targetDirectory, fileName);

                try
                {
                    using (var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(content, 0, content.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    if (notifyShell)
                    {
                        try
                        {
                            NativeMethods.SHChangeNotifyPath(
                                NativeMethods.SHCNE_CREATE,
                                NativeMethods.SHCNF_PATHW | NativeMethods.SHCNF_FLUSHNOWAIT,
                                fullPath,
                                null);
                        }
                        catch
                        {
                        }
                    }

                    return (true, fileName, $"已从剪贴板创建：{fileName}");
                }
                catch (IOException) when (File.Exists(fullPath) || Directory.Exists(fullPath))
                {
                    continue;
                }
            }

            return (false, null, "目标目录中同名剪贴板文件过多，请清理后重试。");
        }

        private static byte[]? TryReadClipboardPngBytes()
        {
            System.Windows.IDataObject? dataObj = System.Windows.Clipboard.GetDataObject();
            if (dataObj == null || !dataObj.GetDataPresent("PNG"))
                return null;

            object? raw = dataObj.GetData("PNG");
            if (raw is MemoryStream ms)
            {
                byte[] bytes = ms.ToArray();
                if (bytes.Length <= MaxPngBytes && HasPngMagic(bytes))
                    return bytes;
                return null;
            }

            if (raw is Stream stream)
            {
                if (stream.CanSeek)
                {
                    if (stream.Length <= 0 || stream.Length > MaxPngBytes)
                        return null;
                    stream.Position = 0;
                }

                using var copy = new MemoryStream();
                byte[] buffer = new byte[16384];
                int total = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxPngBytes)
                        return null;
                    copy.Write(buffer, 0, read);
                }

                byte[] bytes = copy.ToArray();
                return HasPngMagic(bytes) ? bytes : null;
            }

            if (raw is byte[] byteArray)
            {
                return byteArray.Length <= MaxPngBytes && HasPngMagic(byteArray) ? byteArray : null;
            }

            return null;
        }

        private static bool HasPngMagic(byte[]? bytes)
        {
            if (bytes == null || bytes.Length < s_pngMagic.Length)
                return false;

            for (int i = 0; i < s_pngMagic.Length; i++)
            {
                if (bytes[i] != s_pngMagic[i])
                    return false;
            }

            return true;
        }

        private static (bool Ok, string? CreatedFileName, string Message) TryExecuteWithClipboardRetry(
            Func<(bool Ok, string? CreatedFileName, string Message)> action)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return action();
                }
                catch (COMException) when (attempt < 2)
                {
                    Thread.Sleep(25);
                }
            }

            return action();
        }
    }
}
