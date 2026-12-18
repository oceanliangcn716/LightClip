using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace LightClip.V2;

internal sealed record ClipboardPayload(string Kind, string[] Paths, string? StagingDirectory);

internal static class ClipboardBridge
{
    private const uint CfBitmap = 2;
    private const uint CfDib = 8;
    private const uint CfDibV5 = 17;
    private const uint CfHDrop = 15;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private const int BiRgb = 0;
    private const int BiBitFields = 3;
    private const int BiAlphaBitFields = 6;
    private const int MaxFilePaths = 50_000;
    private const int MaxTextBytes = 64 * 1024 * 1024;
    private const int MaxPngBytes = 256 * 1024 * 1024;
    private const int MaxDibBytes = 512 * 1024 * 1024;
    private const ulong MaxPixels = 64_000_000;
    private const long MaxFilePathUtf8Bytes = 64 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);
    private static readonly string[] SensitiveFormatTokens =
    [
        "concealed", "transient", "password", "1password", "keepass", "lastpass", "bitwarden",
        "pasteboardignore", "excludeclipboardcontentfrommonitorprocessing",
    ];
    private static readonly byte[] PngSignature =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
    };
    private static readonly byte[] OwnMarker =
        Encoding.ASCII.GetBytes("LightClip.v2\0").Concat(Guid.NewGuid().ToByteArray()).ToArray();

    public static readonly uint PngFormat = RegisterClipboardFormat("PNG");
    private static readonly uint AlternatePngFormat = RegisterClipboardFormat("image/png");
    private static readonly uint PublicPngFormat = RegisterClipboardFormat("public.png");
    private static readonly uint MarkerFormat = RegisterClipboardFormat("LightClip.ClipboardMarker.v2");
    private static readonly uint DropEffectFormat = RegisterClipboardFormat("Preferred DropEffect");
    private static uint _ownSequence;

    public static bool AddListener(IntPtr windowHandle)
    {
        return AddClipboardFormatListener(windowHandle);
    }

    public static void RemoveListener(IntPtr windowHandle)
    {
        RemoveClipboardFormatListener(windowHandle);
    }

    public static uint Sequence => GetClipboardSequenceNumber();

    public static bool IsOwnChange(IntPtr owner, uint sequence)
    {
        if (sequence != 0 && sequence == Volatile.Read(ref _ownSequence))
        {
            return true;
        }

        if (!TryOpen(owner, attempts: 2, delayMilliseconds: 2))
        {
            return false;
        }

        try
        {
            byte[]? marker = ReadGlobalBytes(GetClipboardData(MarkerFormat), OwnMarker.Length);
            return marker is not null && marker.AsSpan().SequenceEqual(OwnMarker);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static ClipboardPayload? Capture(IntPtr owner, uint expectedSequence, string stagingDirectory)
    {
        if (Sequence != expectedSequence || !TryOpen(owner, attempts: 8, delayMilliseconds: 5))
        {
            return null;
        }

        try
        {
            if (Sequence != expectedSequence)
            {
                return null;
            }

            HashSet<uint> formats = EnumerateFormats();
            if (formats.Any(IsSensitiveFormat))
            {
                return null;
            }

            if (formats.Contains(CfHDrop))
            {
                string[] paths = ReadFileDrop();
                return paths.Length == 0 ? null : new ClipboardPayload("files", paths, null);
            }

            uint pngFormat = FirstAvailable(formats, PngFormat, AlternatePngFormat, PublicPngFormat);
            if (pngFormat != 0)
            {
                byte[]? png = ReadGlobalBytes(GetClipboardData(pngFormat), MaxPngBytes);
                if (png is not null && ValidatePng(png, out _, out _))
                {
                    string path = Path.Combine(stagingDirectory, "clipboard.png");
                    WriteStaged(path, png);
                    return new ClipboardPayload("images", [path], stagingDirectory);
                }
            }

            uint dibFormat = formats.Contains(CfDibV5) ? CfDibV5 : formats.Contains(CfDib) ? CfDib : 0;
            if (dibFormat != 0)
            {
                byte[]? dib = ReadGlobalBytes(GetClipboardData(dibFormat), MaxDibBytes);
                if (dib is not null)
                {
                    byte[]? png = TryEncodeDibAsPng(dib);
                    if (png is not null)
                    {
                        string path = Path.Combine(stagingDirectory, "clipboard.png");
                        WriteStaged(path, png);
                        return new ClipboardPayload("images", [path], stagingDirectory);
                    }
                }
            }

            if (formats.Contains(CfBitmap))
            {
                byte[]? png = TryEncodeBitmapAsPng(GetClipboardData(CfBitmap));
                if (png is not null)
                {
                    string path = Path.Combine(stagingDirectory, "clipboard.png");
                    WriteStaged(path, png);
                    return new ClipboardPayload("images", [path], stagingDirectory);
                }
            }

            if (formats.Contains(CfUnicodeText))
            {
                byte[]? unicode = ReadGlobalBytes(GetClipboardData(CfUnicodeText),
                    checked(2 * (MaxTextBytes + 1)));
                if (unicode is not null && TryDecodeClipboardText(unicode, out string? text))
                {
                    string path = Path.Combine(stagingDirectory, "clipboard.txt");
                    WriteStaged(path, StrictUtf8.GetBytes(text!));
                    return new ClipboardPayload("text", [path], stagingDirectory);
                }
            }

            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryApply(IntPtr owner, CoreApply apply, uint expectedSequence, out uint resultingSequence)
    {
        resultingSequence = 0;
        if (Sequence != expectedSequence)
        {
            return false;
        }

        PreparedClipboard prepared;
        try
        {
            prepared = PrepareApply(apply);
        }
        catch
        {
            return false;
        }

        if (Sequence != expectedSequence || !TryOpen(owner, attempts: 8, delayMilliseconds: 5))
        {
            prepared.Dispose();
            return false;
        }

        bool emptied = false;
        try
        {
            if (Sequence != expectedSequence || !EmptyClipboard())
            {
                return false;
            }

            emptied = true;

            PutGlobal(MarkerFormat, OwnMarker);
            switch (prepared.Kind)
            {
                case "text":
                    PutGlobal(CfUnicodeText, StrictUtf16.GetBytes(prepared.Text! + "\0"));
                    break;

                case "images":
                    PutGlobal(PngFormat, prepared.Png!);
                    PutGlobal(CfDibV5, prepared.DibV5!);
                    PutGlobal(CfDib, prepared.Dib!);
                    break;

                case "files":
                    PutGlobal(CfHDrop, CreateDropFiles(prepared.Paths));
                    PutGlobal(DropEffectFormat, BitConverter.GetBytes(1));
                    break;

                default:
                    return false;
            }

            return true;
        }
        finally
        {
            // Clipboard sequence changes made while the clipboard is open are
            // observed before CloseClipboard. A different process can publish a
            // newer sequence immediately after close, so do not sample it after
            // releasing the clipboard.
            if (emptied)
            {
                resultingSequence = Sequence;
                if (resultingSequence != 0)
                {
                    Volatile.Write(ref _ownSequence, resultingSequence);
                }
            }

            CloseClipboard();
            prepared.Dispose();
        }
    }

    private static PreparedClipboard PrepareApply(CoreApply apply)
    {
        if (apply.Paths.Length == 0)
        {
            throw new InvalidDataException("Received clipboard paths are empty.");
        }

        return apply.Kind switch
        {
            "text" => PrepareText(apply.Paths),
            "images" when apply.Paths.Length == 1 => PrepareImage(apply.Paths[0]),
            // Windows exposes one ordinary bitmap slot. Multiple remote images are
            // represented as a file drop so no item is silently discarded.
            "images" => PrepareFiles(apply.Paths),
            "files" => PrepareFiles(apply.Paths),
            _ => throw new InvalidDataException("Received clipboard kind is invalid."),
        };
    }

    private static PreparedClipboard PrepareText(IReadOnlyList<string> paths)
    {
        if (paths.Count != 1)
        {
            throw new InvalidDataException("Text payload must contain one file.");
        }

        FileInfo info = new(paths[0]);
        if (!info.Exists || info.Length > MaxTextBytes)
        {
            throw new InvalidDataException("Text payload is missing or too large.");
        }

        byte[] bytes = File.ReadAllBytes(info.FullName);
        string text = StrictUtf8.GetString(bytes);
        if (text.Contains('\0'))
        {
            throw new InvalidDataException("Windows text clipboard cannot represent NUL.");
        }

        return new PreparedClipboard("text", text, null, null, null, Array.Empty<string>());
    }

    private static PreparedClipboard PrepareImage(string path)
    {
        FileInfo info = new(path);
        if (!info.Exists || info.Length is <= 0 or > MaxPngBytes)
        {
            throw new InvalidDataException("PNG payload is missing or too large.");
        }

        byte[] png = File.ReadAllBytes(info.FullName);
        if (!ValidatePng(png, out int width, out int height) || (ulong)width * (ulong)height > MaxPixels)
        {
            throw new InvalidDataException("PNG payload is invalid.");
        }

        using MemoryStream stream = new(png, writable: false);
        using Image decoded = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
        if (decoded.Width != width || decoded.Height != height)
        {
            throw new InvalidDataException("PNG dimensions are invalid.");
        }

        using Bitmap bitmap = new(width, height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.DrawImage(decoded, 0, 0, width, height);
        }

        return new PreparedClipboard("images", null, png, BuildDib(bitmap, alpha: true),
            BuildDib(bitmap, alpha: false), Array.Empty<string>());
    }

    private static PreparedClipboard PrepareFiles(IReadOnlyList<string> paths)
    {
        long totalBytes = 0;
        string[] validated = paths.Select(path =>
        {
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0') ||
                (!File.Exists(path) && !Directory.Exists(path)))
            {
                throw new InvalidDataException("Received file path is invalid.");
            }

            totalBytes = checked(totalBytes + StrictUtf8.GetByteCount(path));
            if (totalBytes > MaxFilePathUtf8Bytes)
            {
                throw new InvalidDataException("Received file paths are too large.");
            }

            return path;
        }).ToArray();
        return new PreparedClipboard("files", null, null, null, null, validated);
    }

    private static bool TryDecodeClipboardText(byte[] bytes, out string? text)
    {
        text = null;
        int end = 0;
        while (end + 1 < bytes.Length)
        {
            if (bytes[end] == 0 && bytes[end + 1] == 0)
            {
                break;
            }

            end += 2;
        }

        if (end + 1 >= bytes.Length)
        {
            return false;
        }

        try
        {
            text = StrictUtf16.GetString(bytes, 0, end);
            return StrictUtf8.GetByteCount(text) <= MaxTextBytes;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static string[] ReadFileDrop()
    {
        IntPtr drop = GetClipboardData(CfHDrop);
        uint count = DragQueryFile(drop, uint.MaxValue, null, 0);
        if (drop == IntPtr.Zero || count is < 1 or > MaxFilePaths)
        {
            return Array.Empty<string>();
        }

        string[] paths = new string[count];
        long totalBytes = 0;
        for (uint index = 0; index < count; index++)
        {
            uint length = DragQueryFile(drop, index, null, 0);
            if (length is 0 or > 32767)
            {
                return Array.Empty<string>();
            }

            StringBuilder buffer = new((int)length + 1);
            if (DragQueryFile(drop, index, buffer, length + 1) != length)
            {
                return Array.Empty<string>();
            }

            string path = buffer.ToString();
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
            {
                return Array.Empty<string>();
            }

            totalBytes = checked(totalBytes + StrictUtf8.GetByteCount(path));
            if (totalBytes > MaxFilePathUtf8Bytes)
            {
                return Array.Empty<string>();
            }

            paths[index] = path;
        }

        return paths;
    }

    private static HashSet<uint> EnumerateFormats()
    {
        HashSet<uint> formats = [];
        for (uint format = 0; (format = EnumClipboardFormats(format)) != 0;)
        {
            formats.Add(format);
        }

        return formats;
    }

    private static bool IsSensitiveFormat(uint format)
    {
        if (format < 0xc000) return false;
        StringBuilder name = new(256);
        int length = GetClipboardFormatName(format, name, name.Capacity);
        if (length <= 0) return false;
        string lower = name.ToString().ToLowerInvariant();
        return SensitiveFormatTokens.Any(lower.Contains);
    }

    private static uint FirstAvailable(ISet<uint> formats, params uint[] candidates)
    {
        foreach (uint candidate in candidates)
        {
            if (candidate != 0 && formats.Contains(candidate))
            {
                return candidate;
            }
        }

        return 0;
    }

    private static byte[]? ReadGlobalBytes(IntPtr handle, int maximumBytes)
    {
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        nuint size = GlobalSize(handle);
        if (size == 0 || size > (nuint)maximumBytes)
        {
            return null;
        }

        IntPtr pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            byte[] bytes = new byte[(int)size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static bool TryOpen(IntPtr owner, int attempts, int delayMilliseconds)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (OpenClipboard(owner))
            {
                return true;
            }

            if (attempt + 1 < attempts)
            {
                Thread.Sleep(delayMilliseconds * (attempt + 1));
            }
        }

        return false;
    }

    private static void WriteStaged(string path, ReadOnlySpan<byte> bytes)
    {
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan | FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void PutGlobal(uint format, ReadOnlySpan<byte> bytes)
    {
        IntPtr memory = GlobalAlloc(GmemMoveable | GmemZeroInit, (nuint)Math.Max(1, bytes.Length));
        if (memory == IntPtr.Zero)
        {
            throw new OutOfMemoryException("Clipboard allocation failed.");
        }

        try
        {
            IntPtr pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero)
            {
                throw new IOException("Clipboard allocation could not be locked.");
            }

            try
            {
                if (!bytes.IsEmpty)
                {
                    Marshal.Copy(bytes.ToArray(), 0, pointer, bytes.Length);
                }
            }
            finally
            {
                GlobalUnlock(memory);
            }

            if (SetClipboardData(format, memory) == IntPtr.Zero)
            {
                throw new IOException("Clipboard format could not be written.");
            }

            memory = IntPtr.Zero;
        }
        finally
        {
            if (memory != IntPtr.Zero)
            {
                GlobalFree(memory);
            }
        }
    }

    private static byte[] CreateDropFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count is < 1 or > MaxFilePaths)
        {
            throw new InvalidDataException("File drop count is invalid.");
        }

        string joined = string.Join('\0', paths) + "\0\0";
        byte[] names = StrictUtf16.GetBytes(joined);
        byte[] drop = new byte[20 + names.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(drop.AsSpan(0, 4), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(drop.AsSpan(16, 4), 1);
        names.CopyTo(drop, 20);
        return drop;
    }

    private static bool ValidatePng(ReadOnlySpan<byte> png, out int width, out int height)
    {
        width = height = 0;
        if (png.Length < 33 || png.Length > MaxPngBytes || !png[..8].SequenceEqual(PngSignature) ||
            BinaryPrimitives.ReadUInt32BigEndian(png.Slice(8, 4)) != 13 ||
            !png.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        uint w = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(16, 4));
        uint h = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(20, 4));
        if (w is 0 or > int.MaxValue || h is 0 or > int.MaxValue || (ulong)w * h > MaxPixels)
        {
            return false;
        }

        width = (int)w;
        height = (int)h;
        return true;
    }

    private static byte[]? TryEncodeDibAsPng(ReadOnlySpan<byte> dib)
    {
        try
        {
            using Bitmap bitmap = DecodeDib(dib);
            using LimitedMemoryStream output = new(MaxPngBytes);
            bitmap.Save(output, ImageFormat.Png);
            byte[] png = output.ToArray();
            return ValidatePng(png, out _, out _) ? png : null;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryEncodeBitmapAsPng(IntPtr handle)
    {
        if (handle == IntPtr.Zero || GetObject(handle, Marshal.SizeOf<NativeBitmap>(), out NativeBitmap native) == 0 ||
            native.Width <= 0 || native.Height <= 0 || (ulong)native.Width * (ulong)native.Height > MaxPixels)
        {
            return null;
        }

        try
        {
            using Image source = Image.FromHbitmap(handle);
            using Bitmap bitmap = new(native.Width, native.Height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.DrawImage(source, 0, 0, native.Width, native.Height);
            }

            using LimitedMemoryStream output = new(MaxPngBytes);
            bitmap.Save(output, ImageFormat.Png);
            byte[] png = output.ToArray();
            return ValidatePng(png, out _, out _) ? png : null;
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap DecodeDib(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40)
        {
            throw new InvalidDataException("DIB header is too short.");
        }

        int headerSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(dib[..4]));
        if (headerSize is < 40 or > 124 || dib.Length < headerSize)
        {
            throw new InvalidDataException("DIB header is invalid.");
        }

        int width = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(4, 4));
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(8, 4));
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(12, 2));
        ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(14, 2));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(16, 4));
        uint colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(32, 4));
        if (width <= 0 || signedHeight == 0 || signedHeight == int.MinValue || planes != 1 ||
            (bits is not (1 or 4 or 8 or 16 or 24 or 32)) ||
            compression is not (BiRgb or BiBitFields or BiAlphaBitFields))
        {
            throw new InvalidDataException("DIB geometry is invalid.");
        }

        int height = Math.Abs(signedHeight);
        if ((ulong)width * (ulong)height > MaxPixels)
        {
            throw new InvalidDataException("DIB is too large.");
        }

        int stride = checked(((width * bits + 31) / 32) * 4);
        int masksLength = 0;
        uint redMask = 0, greenMask = 0, blueMask = 0, alphaMask = 0;
        if (compression is BiBitFields or BiAlphaBitFields)
        {
            if (headerSize >= 52)
            {
                redMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(40, 4));
                greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(44, 4));
                blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(48, 4));
                alphaMask = headerSize >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(52, 4)) : 0;
            }
            else
            {
                masksLength = compression == BiAlphaBitFields ? 16 : 12;
                if (dib.Length < checked(headerSize + masksLength))
                {
                    throw new InvalidDataException("DIB masks are missing.");
                }

                redMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(headerSize, 4));
                greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(headerSize + 4, 4));
                blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(headerSize + 8, 4));
                alphaMask = masksLength == 16 ? BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(headerSize + 12, 4)) : 0;
            }
        }

        int paletteEntries = bits <= 8 ? checked((int)(colorsUsed == 0 ? 1u << bits : colorsUsed)) : 0;
        if (paletteEntries > 256)
        {
            throw new InvalidDataException("DIB palette is too large.");
        }
        int paletteOffset = checked(headerSize + masksLength);
        int pixelOffset = checked(paletteOffset + paletteEntries * 4);
        long pixelsEnd = checked((long)pixelOffset + (long)stride * height);
        if (pixelsEnd > dib.Length)
        {
            throw new InvalidDataException("DIB pixels are truncated.");
        }

        byte[] palette = paletteEntries == 0 ? Array.Empty<byte>() : dib.Slice(paletteOffset, paletteEntries * 4).ToArray();
        Bitmap bitmap = new(width, height, PixelFormat.Format32bppArgb);
        bool allAlphaZero = true;
        try
        {
            BitmapData destination = bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] row = new byte[checked(width * 4)];
                for (int y = 0; y < height; y++)
                {
                    int sourceY = signedHeight < 0 ? y : height - 1 - y;
                    ReadOnlySpan<byte> source = dib.Slice(pixelOffset + sourceY * stride, stride);
                    for (int x = 0; x < width; x++)
                    {
                        uint raw;
                        byte red, green, blue, alpha;
                        switch (bits)
                        {
                            case 32:
                                raw = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(x * 4, 4));
                                if (compression == BiRgb)
                                {
                                    blue = (byte)(raw & 0xff);
                                    green = (byte)((raw >> 8) & 0xff);
                                    red = (byte)((raw >> 16) & 0xff);
                                    alpha = (byte)(raw >> 24);
                                }
                                else
                                {
                                    blue = ScaleMask(raw, blueMask);
                                    green = ScaleMask(raw, greenMask);
                                    red = ScaleMask(raw, redMask);
                                    alpha = alphaMask == 0 ? (byte)255 : ScaleMask(raw, alphaMask);
                                }

                                break;

                            case 24:
                                int sourceOffset = x * 3;
                                blue = source[sourceOffset];
                                green = source[sourceOffset + 1];
                                red = source[sourceOffset + 2];
                                alpha = 255;
                                break;

                            case 16:
                                raw = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(x * 2, 2));
                                if (compression == BiRgb)
                                {
                                    redMask = 0x7c00;
                                    greenMask = 0x03e0;
                                    blueMask = 0x001f;
                                }

                                red = ScaleMask(raw, redMask);
                                green = ScaleMask(raw, greenMask);
                                blue = ScaleMask(raw, blueMask);
                                alpha = alphaMask == 0 ? (byte)255 : ScaleMask(raw, alphaMask);
                                break;

                            default:
                                int bitOffset = x * bits;
                                int byteOffset = bitOffset / 8;
                                int shift = 8 - bits - (bitOffset % 8);
                                int paletteIndex = (source[byteOffset] >> shift) & ((1 << bits) - 1);
                                int paletteOffsetForPixel = checked(paletteIndex * 4);
                                if (paletteOffsetForPixel + 3 >= palette.Length)
                                {
                                    throw new InvalidDataException("DIB palette index is invalid.");
                                }

                                blue = palette[paletteOffsetForPixel];
                                green = palette[paletteOffsetForPixel + 1];
                                red = palette[paletteOffsetForPixel + 2];
                                alpha = 255;
                                break;
                        }

                        int target = x * 4;
                        row[target] = blue;
                        row[target + 1] = green;
                        row[target + 2] = red;
                        row[target + 3] = alpha;
                        allAlphaZero &= alpha == 0;
                    }

                    Marshal.Copy(row, 0, destination.Scan0 + y * destination.Stride, row.Length);
                }
            }
            finally
            {
                bitmap.UnlockBits(destination);
            }

            if (allAlphaZero)
            {
                BitmapData alphaData = bitmap.LockBits(new Rectangle(0, 0, width, height),
                    ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                try
                {
                    byte[] row = new byte[checked(width * 4)];
                    for (int y = 0; y < height; y++)
                    {
                        IntPtr rowPointer = alphaData.Scan0 + y * alphaData.Stride;
                        Marshal.Copy(rowPointer, row, 0, row.Length);
                        for (int x = 3; x < row.Length; x += 4)
                        {
                            row[x] = 255;
                        }

                        Marshal.Copy(row, 0, rowPointer, row.Length);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(alphaData);
                }
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static byte ScaleMask(uint value, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        int shift = BitOperations.TrailingZeroCount(mask);
        uint range = mask >> shift;
        uint component = (value & mask) >> shift;
        return (byte)((component * 255u + range / 2u) / range);
    }

    private static byte[] BuildDib(Bitmap bitmap, bool alpha)
    {
        int headerSize = alpha ? 124 : 40;
        int pixels = checked(bitmap.Width * bitmap.Height * 4);
        byte[] output = new byte[checked(headerSize + pixels)];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), checked((uint)headerSize));
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), bitmap.Width);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8, 4), -bitmap.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(14, 2), 32);
        if (alpha)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), BiBitFields);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40, 4), 0x00ff0000);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(44, 4), 0x0000ff00);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(48, 4), 0x000000ff);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(52, 4), 0xff000000);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(56, 4), 0x73524742);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20, 4), checked((uint)pixels));
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, output, headerSize + y * bitmap.Width * 4,
                    bitmap.Width * 4);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        if (!alpha)
        {
            for (int index = headerSize; index < output.Length; index += 4)
            {
                int a = output[index + 3];
                for (int channel = 0; channel < 3; channel++)
                {
                    output[index + channel] = (byte)((output[index + channel] * a + 255 * (255 - a)) / 255);
                }

                output[index + 3] = 0;
            }
        }

        return output;
    }

    private sealed class PreparedClipboard : IDisposable
    {
        public PreparedClipboard(string kind, string? text, byte[]? png, byte[]? dibV5, byte[]? dib,
            string[] paths)
        {
            Kind = kind;
            Text = text;
            Png = png;
            DibV5 = dibV5;
            Dib = dib;
            Paths = paths;
        }

        public string Kind { get; }
        public string? Text { get; }
        public byte[]? Png { get; }
        public byte[]? DibV5 { get; }
        public byte[]? Dib { get; }
        public string[] Paths { get; }

        public void Dispose()
        {
            if (Png is not null) Array.Clear(Png);
            if (DibV5 is not null) Array.Clear(DibV5);
            if (Dib is not null) Array.Clear(Dib);
        }
    }

    private sealed class LimitedMemoryStream(int limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Ensure(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Ensure(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Ensure(1);
            base.WriteByte(value);
        }

        private void Ensure(int count)
        {
            if (Position > limit - count)
            {
                throw new InvalidDataException("PNG output is too large.");
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("user32.dll")]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder name, int maxCount);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr objectHandle, int size, out NativeBitmap bitmap);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr memory);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? file, uint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort Bits;
        public IntPtr BitsAddress;
    }
}
