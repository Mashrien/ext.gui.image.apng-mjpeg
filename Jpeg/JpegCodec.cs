using System.Buffers.Binary;

namespace Mash.GUI.MNXArchiver.Plugins.Image.Mjpeg;

/// <summary>Bounded 8-bit Huffman JPEG decoder, implemented from ITU-T T.81.</summary>
internal static class JpegCodec {
    internal const int MaxPixels = 16 * 1024 * 1024;
    internal const int MaxWorkingBytes = 128 * 1024 * 1024;
    internal const int MaxScans = 128;
    private static readonly int[] Zigzag = [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
        ];
    private static readonly double[] Cosines = CreateCosines();

    internal readonly record struct Header(int Width, int Height, int Length);

    internal static Header Inspect(ReadOnlySpan<byte> source) {
        Reader reader = new Reader(source, false);
        return reader.Read();
        }

    internal static unsafe void Decode(ReadOnlySpan<byte> source, byte* destination,
        int width, int height, int stride) {
        Reader reader = new Reader(source, true);
        Header header = reader.Read();
        if (header.Length != source.Length) {
            throw Invalid("Unexpected data after JPEG image.");
            }
        reader.WritePixels(destination, width, height, stride);
        }

    private static InvalidDataException Invalid(string message) {
        return new InvalidDataException(message);
        }

    private static double[] CreateCosines() {
        double[] values = new double[64];
        for (int sample = 0; sample < 8; sample++) {
            for (int frequency = 0; frequency < 8; frequency++) {
                values[sample * 8 + frequency] = Math.Cos((2 * sample + 1) * frequency * Math.PI / 16)
                    * (frequency == 0 ? 1 / Math.Sqrt(2) : 1) / 2;
                }
            }
        return values;
        }

    private sealed class Component {
        internal readonly int Id;
        internal readonly int Horizontal;
        internal readonly int Vertical;
        internal readonly int Table;
        internal readonly int[] Approximation = Enumerable.Repeat(-1, 64).ToArray();
        internal int BlocksWide;
        internal int BlocksHigh;
        internal int ActualBlocksWide;
        internal int ActualBlocksHigh;
        internal int SampleWidth;
        internal int SampleHeight;
        internal int Predictor;
        internal int[]? Quantization;
        internal short[] Coefficients = [];
        internal byte[] Samples = [];

        internal Component(int id, int horizontal, int vertical, int table) {
            Id = id;
            Horizontal = horizontal;
            Vertical = vertical;
            Table = table;
            }

        internal void MakeSamples() {
            int sampleStride = BlocksWide * 8;
            Samples = new byte[checked(sampleStride * BlocksHigh * 8)];
            Span<double> temporary = stackalloc double[64];
            int[] quantization = Quantization ?? throw Invalid("Missing quantization table.");
            for (int blockY = 0; blockY < ActualBlocksHigh; blockY++) {
                for (int blockX = 0; blockX < ActualBlocksWide; blockX++) {
                    ReadOnlySpan<short> block = Coefficients.AsSpan((blockY * BlocksWide + blockX) * 64, 64);
                    // A separable inverse DCT avoids a large intermediate raster.
                    for (int frequencyY = 0; frequencyY < 8; frequencyY++) {
                        for (int x = 0; x < 8; x++) {
                            double sum = 0;
                            for (int frequencyX = 0; frequencyX < 8; frequencyX++) {
                                int coefficient = frequencyY * 8 + frequencyX;
                                sum += block[coefficient] * (double)quantization[coefficient]
                                    * Cosines[x * 8 + frequencyX];
                                }
                            temporary[frequencyY * 8 + x] = sum;
                            }
                        }
                    for (int y = 0; y < 8; y++) {
                        for (int x = 0; x < 8; x++) {
                            double sum = 128;
                            for (int frequencyY = 0; frequencyY < 8; frequencyY++) {
                                sum += temporary[frequencyY * 8 + x] * Cosines[y * 8 + frequencyY];
                                }
                            Samples[(blockY * 8 + y) * sampleStride + blockX * 8 + x] = Clamp(sum);
                            }
                        }
                    }
                }
            // Drop each coefficient plane before constructing the next sample plane.
            Coefficients = [];
            }

        internal double Sample(int x, int y, int maxHorizontal, int maxVertical) {
            // Centered bilinear chroma expansion also handles odd image dimensions.
            double sourceX = (x + 0.5) * Horizontal / maxHorizontal - 0.5;
            double sourceY = (y + 0.5) * Vertical / maxVertical - 0.5;
            int left = (int)Math.Floor(sourceX);
            int top = (int)Math.Floor(sourceY);
            double xWeight = sourceX - left;
            double yWeight = sourceY - top;
            int right = Math.Clamp(left + 1, 0, SampleWidth - 1);
            int bottom = Math.Clamp(top + 1, 0, SampleHeight - 1);
            left = Math.Clamp(left, 0, SampleWidth - 1);
            top = Math.Clamp(top, 0, SampleHeight - 1);
            int stride = BlocksWide * 8;
            double upper = Samples[top * stride + left] * (1 - xWeight) + Samples[top * stride + right] * xWeight;
            double lower = Samples[bottom * stride + left] * (1 - xWeight) + Samples[bottom * stride + right] * xWeight;
            return upper * (1 - yWeight) + lower * yWeight;
            }
        }

    private static byte Clamp(double value) {
        return (byte)Math.Clamp((int)Math.Floor(value + 0.5), 0, 255);
        }

    private sealed class HuffmanTable {
        private readonly int[] _firstCode = new int[17];
        private readonly int[] _firstSymbol = new int[17];
        private readonly int[] _counts = new int[17];
        private readonly byte[] _symbols;

        internal HuffmanTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols) {
            _symbols = symbols.ToArray();
            int code = 0;
            int symbol = 0;
            for (int length = 1; length <= 16; length++) {
                int count = counts[length - 1];
                _firstCode[length] = code;
                _firstSymbol[length] = symbol;
                _counts[length] = count;
                // T.81 reserves the all-ones code for padding at every length.
                if (code + count >= (1 << length)) {
                    throw Invalid("Overfull Huffman table.");
                    }
                symbol += count;
                code = (code + count) << 1;
                }
            }

        internal int Read(ref EntropyReader reader) {
            int code = 0;
            for (int length = 1; length <= 16; length++) {
                code = (code << 1) | reader.Bits(1);
                int index = code - _firstCode[length];
                if (index >= 0 && index < _counts[length]) {
                    return _symbols[_firstSymbol[length] + index];
                    }
                }
            throw Invalid("Invalid Huffman code.");
            }
        }

    private ref struct EntropyReader {
        private readonly ReadOnlySpan<byte> _source;
        private int _bits;
        private int _remaining;
        internal int Offset;

        internal EntropyReader(ReadOnlySpan<byte> source, int offset) {
            _source = source;
            Offset = offset;
            }

        internal int Bits(int count) {
            int value = 0;
            while (count-- > 0) {
                if (_remaining == 0) {
                    if (Offset >= _source.Length) {
                        throw Invalid("Truncated entropy data.");
                        }
                    _bits = _source[Offset++];
                    if (_bits == 255 && (Offset >= _source.Length || _source[Offset++] != 0)) {
                        throw Invalid("Unexpected marker inside entropy data.");
                        }
                    _remaining = 8;
                    }
                value = (value << 1) | ((_bits >> --_remaining) & 1);
                }
            return value;
            }

        internal int Signed(int count) {
            int value = Bits(count);
            return count == 0 || value >= (1 << (count - 1)) ? value : value - ((1 << count) - 1);
            }

        internal void Align() {
            if (_remaining > 0 && (_bits & ((1 << _remaining) - 1)) != (1 << _remaining) - 1) {
                throw Invalid("Invalid entropy padding.");
                }
            _remaining = 0;
            }

        internal void Restart(int sequence) {
            Align();
            if (Offset >= _source.Length || _source[Offset++] != 255) {
                throw Invalid("Missing restart marker.");
                }
            while (Offset < _source.Length && _source[Offset] == 255) {
                Offset++;
                }
            if (Offset >= _source.Length || _source[Offset++] != 0xD0 + sequence) {
                throw Invalid("Incorrect restart marker sequence.");
                }
            }
        }

    private ref struct Reader {
        private readonly ReadOnlySpan<byte> _source;
        private readonly bool _decode;
        private readonly List<Component> _components = [];
        private readonly int[]?[] _quantization = new int[4][];
        private readonly HuffmanTable?[] _dcTables = new HuffmanTable[4];
        private readonly HuffmanTable?[] _acTables = new HuffmanTable[4];
        private int _offset;
        private int _width;
        private int _height;
        private int _maxHorizontal;
        private int _maxVertical;
        private int _mcuColumns;
        private int _mcuRows;
        private int _restartInterval;
        private int _scanCount;
        private long _scanBlocks;
        private bool _progressive;
        private int _adobeTransform = -1;
        private bool _jfif;

        internal Reader(ReadOnlySpan<byte> source, bool decode) {
            _source = source;
            _decode = decode;
            }

        internal Header Read() {
            if (_source.Length < 4 || _source[0] != 255 || _source[1] != 0xD8) {
                throw Invalid("JPEG SOI signature is missing.");
                }
            _offset = 2;
            while (_offset < _source.Length) {
                int marker = ReadMarker();
                if (marker == 0xD9) {
                    if (_scanCount == 0 || _components.Any(component => component.Approximation[0] < 0)) {
                        throw Invalid("JPEG has incomplete component scans.");
                        }
                    ValidateColorSpace();
                    return new Header(_width, _height, _offset);
                    }
                ReadOnlySpan<byte> segment = ReadSegment();
                switch (marker) {
                    case 0xC0:
                    case 0xC1:
                    case 0xC2:
                        ReadFrame(segment, marker == 0xC2);
                        break;
                    case 0xDB:
                        ReadQuantization(segment);
                        break;
                    case 0xC4:
                        ReadHuffman(segment);
                        break;
                    case 0xDD:
                        if (segment.Length != 2) {
                            throw Invalid("Invalid restart interval.");
                            }
                        _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(segment);
                        break;
                    case 0xDA:
                        ReadScan(segment);
                        break;
                    case 0xE0:
                        _jfif |= segment.StartsWith("JFIF\0"u8);
                        break;
                    case 0xEE:
                        if (segment.StartsWith("Adobe"u8)) {
                            if (segment.Length != 12) {
                                throw Invalid("Invalid Adobe color marker.");
                                }
                            _adobeTransform = segment[11];
                            }
                        break;
                    default:
                        if (marker != 0xFE && marker is not (>= 0xE0 and <= 0xEF)) {
                            throw Invalid("Unsupported JPEG coding mode or marker.");
                            }
                        break;
                    }
                }
            throw Invalid("JPEG EOI marker is missing.");
            }

        private int ReadMarker() {
            if (_offset >= _source.Length || _source[_offset++] != 255) {
                throw Invalid("Expected a JPEG marker.");
                }
            while (_offset < _source.Length && _source[_offset] == 255) {
                _offset++;
                }
            if (_offset >= _source.Length) {
                throw Invalid("Truncated JPEG marker.");
                }
            int marker = _source[_offset++];
            if (marker == 0 || marker == 0xD8 || marker is >= 0xD0 and <= 0xD7 || marker == 1) {
                throw Invalid("Unexpected standalone JPEG marker.");
                }
            return marker;
            }

        private ReadOnlySpan<byte> ReadSegment() {
            if (_source.Length - _offset < 2) {
                throw Invalid("Truncated JPEG segment length.");
                }
            int length = BinaryPrimitives.ReadUInt16BigEndian(_source.Slice(_offset, 2));
            if (length < 2 || length > _source.Length - _offset) {
                throw Invalid("Invalid JPEG segment length.");
                }
            ReadOnlySpan<byte> segment = _source.Slice(_offset + 2, length - 2);
            _offset += length;
            return segment;
            }

        private void ReadFrame(ReadOnlySpan<byte> frame, bool progressive) {
            if (_components.Count != 0 || frame.Length < 6 || frame[0] != 8) {
                throw Invalid("Only a single 8-bit DCT frame is supported.");
                }
            _height = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
            _width = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(3, 2));
            int count = frame[5];
            if (_width is < 1 or > ImageProviderProtocol.MaxDimension
                || _height is < 1 or > ImageProviderProtocol.MaxDimension || (long)_width * _height > MaxPixels
                || count is not (1 or 3 or 4) || frame.Length != 6 + count * 3) {
                throw Invalid("Unsupported JPEG dimensions or component count.");
                }
            _progressive = progressive;
            int samplingBlocks = 0;
            for (int index = 0; index < count; index++) {
                int offset = 6 + index * 3;
                int id = frame[offset];
                int horizontal = frame[offset + 1] >> 4;
                int vertical = frame[offset + 1] & 15;
                int table = frame[offset + 2];
                if (horizontal is < 1 or > 4 || vertical is < 1 or > 4 || table > 3
                    || _components.Any(component => component.Id == id)) {
                    throw Invalid("Invalid JPEG component descriptor.");
                    }
                // A single component is always encoded as individual 8x8 blocks.
                if (count == 1) {
                    horizontal = vertical = 1;
                    }
                _maxHorizontal = Math.Max(_maxHorizontal, horizontal);
                _maxVertical = Math.Max(_maxVertical, vertical);
                samplingBlocks += horizontal * vertical;
                _components.Add(new Component(id, horizontal, vertical, table));
                }
            if (samplingBlocks > 10) {
                throw Invalid("Too many data units per JPEG MCU.");
                }
            _mcuColumns = DivideUp(_width, _maxHorizontal * 8);
            _mcuRows = DivideUp(_height, _maxVertical * 8);
            long working = 0;
            foreach (Component component in _components) {
                component.SampleWidth = DivideUp(_width * component.Horizontal, _maxHorizontal);
                component.SampleHeight = DivideUp(_height * component.Vertical, _maxVertical);
                component.ActualBlocksWide = DivideUp(component.SampleWidth, 8);
                component.ActualBlocksHigh = DivideUp(component.SampleHeight, 8);
                component.BlocksWide = _mcuColumns * component.Horizontal;
                component.BlocksHigh = _mcuRows * component.Vertical;
                int coefficients = checked(component.BlocksWide * component.BlocksHigh * 64);
                working += (long)coefficients * 3;
                if (working > MaxWorkingBytes) {
                    throw Invalid("JPEG working memory limit exceeded.");
                    }
                }
            if (_decode) {
                foreach (Component component in _components) {
                    component.Coefficients = new short[component.BlocksWide * component.BlocksHigh * 64];
                    }
                }
            }

        private void ReadQuantization(ReadOnlySpan<byte> segment) {
            while (!segment.IsEmpty) {
                int table = segment[0] & 15;
                int precision = segment[0] >> 4;
                int size = precision == 0 ? 64 : 128;
                if (precision > 1 || table > 3 || segment.Length < size + 1) {
                    throw Invalid("Invalid quantization table.");
                    }
                int[] values = new int[64];
                for (int index = 0; index < 64; index++) {
                    int value = precision == 0 ? segment[index + 1]
                        : BinaryPrimitives.ReadUInt16BigEndian(segment.Slice(1 + index * 2, 2));
                    if (value == 0) {
                        throw Invalid("Zero quantization entry.");
                        }
                    values[Zigzag[index]] = value;
                    }
                _quantization[table] = values;
                segment = segment[(size + 1)..];
                }
            }

        private void ReadHuffman(ReadOnlySpan<byte> segment) {
            while (!segment.IsEmpty) {
                if (segment.Length < 17) {
                    throw Invalid("Truncated Huffman table.");
                    }
                int kind = segment[0] >> 4;
                int id = segment[0] & 15;
                int count = 0;
                for (int index = 1; index <= 16; index++) {
                    count += segment[index];
                    }
                if (kind > 1 || id > 3 || count is < 1 or > 256 || segment.Length < count + 17) {
                    throw Invalid("Invalid Huffman table.");
                    }
                HuffmanTable table = new HuffmanTable(segment.Slice(1, 16), segment.Slice(17, count));
                (kind == 0 ? _dcTables : _acTables)[id] = table;
                segment = segment[(17 + count)..];
                }
            }

        private void ReadScan(ReadOnlySpan<byte> scan) {
            if (_components.Count == 0 || scan.Length < 6 || ++_scanCount > MaxScans) {
                throw Invalid("Invalid JPEG scan header.");
                }
            int count = scan[0];
            if (count < 1 || count > _components.Count || scan.Length != 1 + count * 2 + 3) {
                throw Invalid("Invalid scan component count.");
                }
            int start = scan[^3];
            int end = scan[^2];
            int high = scan[^1] >> 4;
            int low = scan[^1] & 15;
            if (_progressive) {
                if (start > end || end > 63 || (start == 0 ? end != 0 : count != 1)
                    || low > 13 || high > 13 || (high != 0 && high != low + 1)) {
                    throw Invalid("Invalid progressive scan parameters.");
                    }
                }
            else if (start != 0 || end != 63 || high != 0 || low != 0) {
                throw Invalid("Invalid sequential scan parameters.");
                }
            Component[] components = new Component[count];
            HuffmanTable?[] dc = new HuffmanTable[count];
            HuffmanTable?[] ac = new HuffmanTable[count];
            for (int index = 0; index < count; index++) {
                int id = scan[1 + index * 2];
                Component component = _components.FirstOrDefault(candidate => candidate.Id == id)
                    ?? throw Invalid("Unknown scan component.");
                if (Array.IndexOf(components, component) >= 0) {
                    throw Invalid("Duplicate scan component.");
                    }
                components[index] = component;
                int selector = scan[2 + index * 2];
                if ((selector >> 4) > 3 || (selector & 15) > 3) {
                    throw Invalid("Invalid scan Huffman selector.");
                    }
                dc[index] = _dcTables[selector >> 4];
                ac[index] = _acTables[selector & 15];
                if ((start == 0 && high == 0 && dc[index] is null) || (end > 0 && ac[index] is null)) {
                    throw Invalid("Required Huffman table is missing.");
                    }
                int[] quantization = _quantization[component.Table] ?? throw Invalid("Quantization table is missing.");
                if (component.Quantization is not null && !component.Quantization.AsSpan().SequenceEqual(quantization)) {
                    throw Invalid("A component changed quantization tables between scans.");
                    }
                component.Quantization = quantization;
                if (start > 0 && component.Approximation[0] < 0) {
                    throw Invalid("AC scan precedes its DC scan.");
                    }
                for (int coefficient = start; coefficient <= end; coefficient++) {
                    if (component.Approximation[coefficient] != (high == 0 ? -1 : high)) {
                        throw Invalid("Duplicate or out-of-order progressive scan.");
                        }
                    component.Approximation[coefficient] = low;
                    }
                component.Predictor = 0;
                }
            int columns = count == 1 ? components[0].ActualBlocksWide : _mcuColumns;
            int rows = count == 1 ? components[0].ActualBlocksHigh : _mcuRows;
            int blocksPerMcu = count == 1 ? 1 : components.Sum(component => component.Horizontal * component.Vertical);
            _scanBlocks += (long)columns * rows * blocksPerMcu;
            if (_scanBlocks > 8 * 1024 * 1024) {
                throw Invalid("JPEG scan work limit exceeded.");
                }
            if (!_decode) {
                SkipEntropy();
                return;
                }
            EntropyReader entropy = new EntropyReader(_source, _offset);
            int eobRun = 0;
            int restartSequence = 0;
            for (int mcu = 0; mcu < columns * rows; mcu++) {
                if (_restartInterval > 0 && mcu > 0 && mcu % _restartInterval == 0) {
                    if (eobRun != 0) {
                        throw Invalid("EOB run crosses restart marker.");
                        }
                    entropy.Restart(restartSequence);
                    restartSequence = (restartSequence + 1) & 7;
                    foreach (Component component in components) {
                        component.Predictor = 0;
                        }
                    }
                for (int index = 0; index < count; index++) {
                    Component component = components[index];
                    int horizontal = count == 1 ? 1 : component.Horizontal;
                    int vertical = count == 1 ? 1 : component.Vertical;
                    for (int y = 0; y < vertical; y++) {
                        for (int x = 0; x < horizontal; x++) {
                            int blockX = (mcu % columns) * horizontal + x;
                            int blockY = (mcu / columns) * vertical + y;
                            Span<short> block = component.Coefficients.AsSpan((blockY * component.BlocksWide + blockX) * 64, 64);
                            DecodeBlock(ref entropy, block, component, dc[index], ac[index], start, end, high, low, ref eobRun);
                            }
                        }
                    }
                }
            if (eobRun != 0) {
                throw Invalid("EOB run exceeds scan dimensions.");
                }
            entropy.Align();
            _offset = entropy.Offset;
            }

        private void SkipEntropy() {
            while (_offset < _source.Length) {
                if (_source[_offset++] != 255) {
                    continue;
                    }
                int markerStart = _offset - 1;
                while (_offset < _source.Length && _source[_offset] == 255) {
                    _offset++;
                    }
                if (_offset >= _source.Length) {
                    throw Invalid("Truncated entropy marker.");
                    }
                int marker = _source[_offset++];
                if (marker == 0 || marker is >= 0xD0 and <= 0xD7) {
                    continue;
                    }
                _offset = markerStart;
                return;
                }
            throw Invalid("Truncated JPEG scan.");
            }

        private void DecodeBlock(ref EntropyReader entropy, Span<short> block, Component component,
            HuffmanTable? dc, HuffmanTable? ac, int start, int end, int high, int low, ref int eobRun) {
            int shift = 1 << low;
            if (start == 0) {
                if (high == 0) {
                    int length = dc!.Read(ref entropy);
                    if (length > 11) {
                        throw Invalid("Invalid DC coefficient size.");
                        }
                    component.Predictor += entropy.Signed(length);
                    block[0] = CheckedCoefficient(component.Predictor * shift);
                    }
                else {
                    block[0] = unchecked((short)((ushort)block[0] | (entropy.Bits(1) << low)));
                    }
                if (end == 0) {
                    return;
                    }
                start = 1;
                }
            if (high > 0) {
                RefineAc(ref entropy, block, ac!, start, end, shift, ref eobRun);
                return;
                }
            if (eobRun > 0) {
                eobRun--;
                return;
                }
            int coefficient = start;
            while (coefficient <= end) {
                int symbol = ac!.Read(ref entropy);
                int run = symbol >> 4;
                int length = symbol & 15;
                if (length == 0) {
                    if (run == 15) {
                        coefficient += 16;
                        if (coefficient > end + 1) {
                            throw Invalid("AC zero run exceeds block.");
                            }
                        continue;
                        }
                    if (!_progressive && run != 0) {
                        throw Invalid("Invalid sequential EOB code.");
                        }
                    eobRun = _progressive ? (1 << run) + entropy.Bits(run) - 1 : 0;
                    return;
                    }
                coefficient += run;
                if (length > 10 || coefficient > end) {
                    throw Invalid("Invalid AC coefficient.");
                    }
                block[Zigzag[coefficient++]] = CheckedCoefficient(entropy.Signed(length) * shift);
                }
            }

        private static void RefineAc(ref EntropyReader entropy, Span<short> block, HuffmanTable table,
            int start, int end, int shift, ref int eobRun) {
            int coefficient = start;
            if (eobRun == 0) {
                while (coefficient <= end) {
                    int symbol = table.Read(ref entropy);
                    int run = symbol >> 4;
                    int length = symbol & 15;
                    int newValue = 0;
                    if (length == 0 && run != 15) {
                        eobRun = (1 << run) + entropy.Bits(run);
                        break;
                        }
                    if (length != 0) {
                        if (length != 1) {
                            throw Invalid("Invalid refinement coefficient size.");
                            }
                        newValue = entropy.Bits(1) != 0 ? shift : -shift;
                        }
                    else {
                        // ZRL skips sixteen coefficients which are still zero.
                        run = 16;
                        }
                    while (coefficient <= end) {
                        int index = Zigzag[coefficient];
                        if (block[index] != 0) {
                            RefineCoefficient(ref entropy, block, index, shift);
                            }
                        else if (run == 0) {
                            break;
                            }
                        else {
                            run--;
                            }
                        coefficient++;
                        if (newValue == 0 && run == 0) {
                            break;
                            }
                        }
                    if (run != 0 || (newValue != 0 && coefficient > end)) {
                        throw Invalid("Refinement zero run exceeds block.");
                        }
                    if (newValue != 0) {
                        block[Zigzag[coefficient++]] = (short)newValue;
                        }
                    }
                }
            if (eobRun > 0) {
                while (coefficient <= end) {
                    int index = Zigzag[coefficient++];
                    if (block[index] != 0) {
                        RefineCoefficient(ref entropy, block, index, shift);
                        }
                    }
                eobRun--;
                }
            }

        private static void RefineCoefficient(ref EntropyReader entropy, Span<short> block, int index, int shift) {
            if (entropy.Bits(1) != 0 && (Math.Abs((int)block[index]) & shift) == 0) {
                block[index] = CheckedCoefficient(block[index] + (block[index] < 0 ? -shift : shift));
                }
            }

        private static short CheckedCoefficient(int value) {
            if (value is < short.MinValue or > short.MaxValue) {
                throw Invalid("JPEG coefficient exceeds supported range.");
                }
            return (short)value;
            }

        private void ValidateColorSpace() {
            if ((_components.Count == 3 && _adobeTransform > 1)
                || (_components.Count == 4 && _adobeTransform is not (0 or 2))) {
                throw Invalid("Unsupported JPEG color space.");
                }
            }

        internal unsafe void WritePixels(byte* destination, int width, int height, int stride) {
            foreach (Component component in _components) {
                component.MakeSamples();
                }
            bool rgb = _components.Count == 3 && (_adobeTransform == 0 || (!_jfif && _adobeTransform < 0
                && _components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B'));
            bool half = width != _width || height != _height;
            for (int y = 0; y < height; y++) {
                byte* row = destination + (long)y * stride;
                for (int x = 0; x < width; x++) {
                    int sourceX = half ? x * 2 : x;
                    int sourceY = half ? y * 2 : y;
                    double first = _components[0].Sample(sourceX, sourceY, _maxHorizontal, _maxVertical);
                    double red = first;
                    double green = first;
                    double blue = first;
                    if (_components.Count > 1) {
                        double second = _components[1].Sample(sourceX, sourceY, _maxHorizontal, _maxVertical);
                        double third = _components[2].Sample(sourceX, sourceY, _maxHorizontal, _maxVertical);
                        if (rgb || (_components.Count == 4 && _adobeTransform == 0)) {
                            red = first;
                            green = second;
                            blue = third;
                            }
                        else {
                            red = first + 1.402 * (third - 128);
                            green = first - 0.344136 * (second - 128) - 0.714136 * (third - 128);
                            blue = first + 1.772 * (second - 128);
                            }
                        if (_components.Count == 4) {
                            double black = _components[3].Sample(sourceX, sourceY, _maxHorizontal, _maxVertical) / 255;
                            // Adobe CMYK stores inverted inks. YCCK encodes uninverted C/M/Y as YCbCr.
                            if (_adobeTransform == 2) {
                                red = 255 - Math.Clamp(red, 0, 255);
                                green = 255 - Math.Clamp(green, 0, 255);
                                blue = 255 - Math.Clamp(blue, 0, 255);
                                }
                            red *= black;
                            green *= black;
                            blue *= black;
                            }
                        }
                    row[x * 4] = Clamp(blue);
                    row[x * 4 + 1] = Clamp(green);
                    row[x * 4 + 2] = Clamp(red);
                    row[x * 4 + 3] = 255;
                    }
                }
            }

        private static int DivideUp(int value, int divisor) {
            return (value + divisor - 1) / divisor;
            }
        }
    }
