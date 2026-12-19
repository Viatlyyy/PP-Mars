using System.Buffers;
using System.IO.Compression;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace Mars.Application.Files;

internal sealed class PdfValidationFilters(CancellationToken cancellation)
    : BaseFilterProvider(CreateFilters(cancellation, new DecodeBudget()))
{
    private static Dictionary<string, IFilter> CreateFilters(CancellationToken cancellation, DecodeBudget budget)
    {
        var names = new[]
        {
            "ASCII85Decode", "A85", "ASCIIHexDecode", "AHx", "CCITTFaxDecode", "CCF", "DCTDecode", "DCT",
            "FlateDecode", "Fl", "JBIG2Decode", "JPXDecode", "RunLengthDecode", "RL", "LZWDecode", "LZW"
        };
        var filters = new Dictionary<string, IFilter>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var filter = DefaultFilterProvider.Instance.GetNamedFilters([NameToken.Create(name)])[0];
            filters.Add(name, new BoundedFilter(filter, budget, cancellation));
        }
        return filters;
    }

    private sealed class DecodeBudget
    {
        private const long PerStream = 64 * 1024 * 1024;
        private long remaining = 256 * 1024 * 1024;

        public void Check(long size)
        {
            if (size < 0 || size > PerStream || size > remaining)
                throw new InvalidDataException("PDF decoding budget exceeded.");
        }

        public void Consume(int size)
        {
            Check(size);
            remaining -= size;
        }
    }

    private sealed class BoundedFilter(IFilter inner, DecodeBudget budget, CancellationToken cancellation) : IFilter
    {
        public bool IsSupported => inner.IsSupported;

        public Memory<byte> Decode(Memory<byte> input, DictionaryToken dictionary, IFilterProvider provider, int filterIndex)
        {
            cancellation.ThrowIfCancellationRequested();
            budget.Check(input.Length);
            switch (inner)
            {
                case FlateFilter:
                    CheckPredictor(dictionary, filterIndex);
                    CheckFlateExpansion(input);
                    break;
                case LzwFilter:
                    CheckPredictor(dictionary, filterIndex);
                    if (input.Length > 4096)
                        throw new InvalidDataException("PDF LZW stream exceeds its validation budget.");
                    break;
                case RunLengthFilter:
                    CheckRunLengthExpansion(input.Span);
                    break;
                case CcittFaxDecodeFilter:
                    var parameters = DecodeParameterResolver.GetFilterParameters(dictionary, filterIndex);
                    var cols = Number(parameters, NameToken.Columns, 1728);
                    var height = Number(dictionary, NameToken.Height, Number(dictionary, NameToken.H, 0));
                    var rows = height > 0 ? height : Number(parameters, NameToken.Rows, 0);
                    if (cols is < 1 or > 100_000 || rows is < 1 or > 1_000_000)
                        throw new InvalidDataException("PDF fax dimensions are out of range.");
                    budget.Check(((cols + 7L) / 8) * rows);
                    break;
            }
            var decoded = inner.Decode(input, dictionary, provider, filterIndex);
            budget.Consume(decoded.Length);
            return decoded;
        }

        private static void CheckPredictor(DictionaryToken dictionary, int filterIndex)
        {
            var parameters = DecodeParameterResolver.GetFilterParameters(dictionary, filterIndex);
            var columns = Number(parameters, NameToken.Columns, 1);
            var colors = Number(parameters, NameToken.Colors, 1);
            var bits = Number(parameters, NameToken.BitsPerComponent, 8);
            if (columns is < 1 or > 1_000_000 || colors is < 1 or > 32 || bits is not (1 or 2 or 4 or 8 or 16))
                throw new InvalidDataException("PDF predictor dimensions are out of range.");
        }

        private static int Number(DictionaryToken dictionary, NameToken name, int defaultValue) =>
            dictionary.TryGet(name, out var token) && token is NumericToken number ? number.Int : defaultValue;

        private void CheckFlateExpansion(Memory<byte> input)
        {
            using var compressed = new MemoryStream(input.ToArray(), writable: false);
            using var stream = new ZLibStream(compressed, CompressionMode.Decompress);
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long length = 0;
                int read;
                while ((read = stream.Read(buffer)) != 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    length += read;
                    budget.Check(length);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private void CheckRunLengthExpansion(ReadOnlySpan<byte> input)
        {
            long length = 0;
            for (var i = 0; i < input.Length;)
            {
                var control = input[i++];
                if (control == 128)
                    break;
                if (control < 128)
                {
                    i += control + 1;
                    length += control + 1;
                }
                else
                {
                    i++;
                    length += 257 - control;
                }
                if (i > input.Length)
                    throw new InvalidDataException("Malformed PDF run-length stream.");
                budget.Check(length);
            }
        }
    }
}
