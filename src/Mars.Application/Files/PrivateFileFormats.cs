using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SkiaSharp;
using UglyToad.PdfPig;

namespace Mars.Application.Files;

internal static class PrivateFileFormats
{
    private const long MaxPixels = 40_000_000;
    private const int PreviewSide = 400;
    private static readonly uint[] PngCrcTable = CreatePngCrcTable();

    public static void ValidateAndPreview(string directory, string mediaType, CancellationToken cancellation)
    {
        using var input = new FileStream(PrivateFilePaths.Original(directory), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (mediaType == PrivateFiles.PdfMediaType)
        {
            ValidatePdf(input, cancellation);
            return;
        }

        var png = mediaType == PrivateFiles.PngMediaType;
        if (png)
            ValidatePng(input, cancellation);
        else
            ValidateJpegMarkers(input);
        input.Position = 0;
        cancellation.ThrowIfCancellationRequested();

        using var codec = SKCodec.Create(input);
        var format = png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
        if (codec is null || codec.EncodedFormat != format)
            throw new InvalidDataException("изображение повреждено или его формат не соответствует расширению.");
        var info = codec.Info;
        CheckPixelArea(info.Width, info.Height);
        var rasterInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888,
            png ? SKAlphaType.Premul : SKAlphaType.Opaque);
        using var raster = new SKBitmap(rasterInfo);
        var pixels = raster.GetPixels();
        if (pixels == IntPtr.Zero || codec.GetPixels(rasterInfo, pixels) != SKCodecResult.Success)
            throw new InvalidDataException("изображение повреждено или не декодируется.");
        cancellation.ThrowIfCancellationRequested();
        WritePreview(raster, codec.EncodedOrigin, format, PrivateFilePaths.Thumbnail(directory));
    }

    private static void WritePreview(SKBitmap raster, SKEncodedOrigin origin, SKEncodedImageFormat format, string path)
    {
        var transposed = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or
            SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = transposed ? raster.Height : raster.Width;
        var height = transposed ? raster.Width : raster.Height;
        var ratio = Math.Min(1, PreviewSide / (double)Math.Max(width, height));
        var outputWidth = Math.Max(1, (int)Math.Round(width * ratio));
        var outputHeight = Math.Max(1, (int)Math.Round(height * ratio));
        using var surface = SKSurface.Create(new SKImageInfo(outputWidth, outputHeight, SKColorType.Rgba8888,
            raster.AlphaType));
        if (surface is null)
            throw new IOException("Could not allocate image preview.");

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(outputWidth / (float)width, outputHeight / (float)height);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(width, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(width, height);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, height);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(width, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(width, height);
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, height);
                canvas.RotateDegrees(270);
                break;
        }
        using var image = SKImage.FromBitmap(raster);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        using var preview = surface.Snapshot();
        using var encoded = preview.Encode(format, 85);
        if (encoded is null || encoded.Size == 0)
            throw new IOException("Could not encode image preview.");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoded.SaveTo(output);
        output.Flush(flushToDisk: true);
    }

    private static void ValidateJpegMarkers(Stream input)
    {
        const string message = "изображение JPEG повреждено или его формат не соответствует расширению.";
        if (input.Length < 5 || input.ReadByte() != 0xff || input.ReadByte() != 0xd8 || input.ReadByte() != 0xff)
            throw new InvalidDataException(message);
        input.Seek(-2, SeekOrigin.End);
        if (input.ReadByte() != 0xff || input.ReadByte() != 0xd9)
            throw new InvalidDataException(message);
    }

    private static void ValidatePng(Stream input, CancellationToken cancellation)
    {
        const string message = "изображение PNG повреждено или его формат не соответствует расширению.";
        Span<byte> signature = stackalloc byte[8];
        if (!TryRead(input, signature) || !signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException(message);
        Span<byte> header = stackalloc byte[8];
        Span<byte> checksum = stackalloc byte[4];
        Span<byte> dimensions = stackalloc byte[13];
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            bool first = true;
            bool hasImageData = false;
            while (TryRead(input, header))
            {
                cancellation.ThrowIfCancellationRequested();
                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                var kind = header[4..];
                var isHeader = kind.SequenceEqual("IHDR"u8);
                if (length > input.Length - input.Position - checksum.Length || first != isHeader)
                    throw new InvalidDataException(message);
                if (kind.SequenceEqual("acTL"u8) || kind.SequenceEqual("fcTL"u8) || kind.SequenceEqual("fdAT"u8))
                    throw new InvalidDataException("анимированные файлы PNG не поддерживаются.");
                var crc = UpdateCrc(uint.MaxValue, kind);
                if (isHeader)
                {
                    if (length != dimensions.Length)
                        throw new InvalidDataException(message);
                    input.ReadExactly(dimensions);
                    CheckPixelArea(BinaryPrimitives.ReadInt32BigEndian(dimensions),
                        BinaryPrimitives.ReadInt32BigEndian(dimensions[4..]));
                    crc = UpdateCrc(crc, dimensions);
                }
                else
                {
                    long remaining = length;
                    while (remaining > 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var part = buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length));
                        input.ReadExactly(part);
                        crc = UpdateCrc(crc, part);
                        remaining -= part.Length;
                    }
                }
                input.ReadExactly(checksum);
                if (~crc != BinaryPrimitives.ReadUInt32BigEndian(checksum))
                    throw new InvalidDataException(message);
                if (kind.SequenceEqual("IDAT"u8))
                    hasImageData = true;
                if (kind.SequenceEqual("IEND"u8))
                {
                    if (!hasImageData || length != 0 || input.Position != input.Length)
                        throw new InvalidDataException(message);
                    return;
                }
                first = false;
            }
            throw new InvalidDataException(message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static uint[] CreatePngCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var crc = index;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320U : 0);
            table[index] = crc;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
            crc = (crc >> 8) ^ PngCrcTable[(byte)(crc ^ value)];
        return crc;
    }

    private static void CheckPixelArea(int width, int height)
    {
        if (width < 1 || height < 1)
            throw new InvalidDataException("размеры изображения недопустимы.");
        if ((long)width * height > MaxPixels)
            throw new InvalidDataException("площадь изображения должна быть не больше 40 млн пикселей.");
    }

    private static void ValidatePdf(Stream input, CancellationToken cancellation)
    {
        const string message = "PDF повреждён, защищён паролем или не читается.";
        if (!HasPdfStructure(input))
            throw new InvalidDataException(message);
        input.Position = 0;
        try
        {
            var options = new ParsingOptions
            {
                UseLenientParsing = false,
                MaxStackDepth = 64,
                FilterProvider = new PdfValidationFilters(cancellation)
            };
            using var pdf = PdfDocument.Open(input, options);
            if (pdf.IsEncrypted || pdf.NumberOfPages < 1)
                throw new InvalidDataException(message);
            for (var pageNumber = 1; pageNumber <= pdf.NumberOfPages; pageNumber++)
            {
                cancellation.ThrowIfCancellationRequested();
                var page = pdf.GetPage(pageNumber);
                if (!double.IsFinite(page.Width) || !double.IsFinite(page.Height) || page.Width <= 0 || page.Height <= 0)
                    throw new InvalidDataException(message);
            }
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new InvalidDataException(message);
        }
    }

    private static bool HasPdfStructure(Stream input)
    {
        Span<byte> header = stackalloc byte[9];
        if (!TryRead(input, header) || !header[..5].SequenceEqual("%PDF-"u8) ||
            header[6] != '.' || header[8] is not ((byte)'\r' or (byte)'\n') ||
            !(header[5] == '1' && header[7] is >= (byte)'0' and <= (byte)'7' ||
              header[5] == '2' && header[7] == '0'))
            return false;

        Span<byte> tail = stackalloc byte[(int)Math.Min(1024, input.Length)];
        input.Position = input.Length - tail.Length;
        input.ReadExactly(tail);
        var footer = Encoding.ASCII.GetString(tail).TrimEnd('\r', '\n', ' ', '\t', '\f');
        if (!footer.EndsWith("%%EOF", StringComparison.Ordinal))
            return false;
        var start = footer.LastIndexOf("startxref", StringComparison.Ordinal);
        if (start < 0 || !long.TryParse(footer.AsSpan(start + 9, footer.Length - start - 14).Trim(),
                NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset < header.Length || offset > input.Length - 5)
            return false;

        input.Position = offset;
        Span<byte> target = stackalloc byte[(int)Math.Min(48, input.Length - offset)];
        input.ReadExactly(target);
        if (target.StartsWith("xref"u8) && IsPdfWhitespace(target[4]))
            return true;
        var at = SkipDigits(target, 0);
        if (at == 0 || at == target.Length || !IsPdfWhitespace(target[at]))
            return false;
        while (at < target.Length && IsPdfWhitespace(target[at]))
            at++;
        var generationEnd = SkipDigits(target, at);
        if (generationEnd == at || generationEnd == target.Length || !IsPdfWhitespace(target[generationEnd]))
            return false;
        while (generationEnd < target.Length && IsPdfWhitespace(target[generationEnd]))
            generationEnd++;
        return target[generationEnd..].StartsWith("obj"u8) && generationEnd + 3 < target.Length &&
               IsPdfWhitespace(target[generationEnd + 3]);
    }

    private static int SkipDigits(ReadOnlySpan<byte> bytes, int index)
    {
        while (index < bytes.Length && bytes[index] is >= (byte)'0' and <= (byte)'9')
            index++;
        return index;
    }

    private static bool IsPdfWhitespace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f';

    private static bool TryRead(Stream stream, Span<byte> bytes) =>
        stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length;
}
