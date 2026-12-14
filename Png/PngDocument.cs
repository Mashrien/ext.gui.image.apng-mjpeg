using System.Buffers.Binary;

namespace Mash.GUI.MNXArchiver.Plugins.Image.Apng;

internal readonly record struct PngDataSlice(int Offset, int Length);

internal sealed class PngFrame {
    internal int Width;
    internal int Height;
    internal int X;
    internal int Y;
    internal int DelayMilliseconds;
    internal byte Disposal;
    internal byte Blend;
    internal bool UsesDefaultImage;
    internal readonly List<PngDataSlice> Data = new List<PngDataSlice>();
    internal long CompressedLength;
    }

/// <summary>Checks the entire chunk envelope before allocating any pixel buffers.</summary>
internal sealed class PngDocument {
    internal const int MaximumEncodedBytes = 512 * 1024 * 1024;
    internal const int MaximumCanvasBytes = 64 * 1024 * 1024;
    internal const long MaximumFrameBytes = 512L * 1024 * 1024;
    private const int MaximumChunks = 65536;
    internal int Width;
    internal int Height;
    internal int BitDepth;
    internal int ColorType;
    internal bool Interlaced;
    internal bool Animated;
    internal int TotalPlays = 1;
    internal byte[] Palette = Array.Empty<byte>();
    internal byte[] Transparency = Array.Empty<byte>();
    internal readonly List<PngFrame> Frames = new List<PngFrame>();
    internal PngFrame DefaultImage = new PngFrame();
    internal int Channels => ColorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
    private static readonly uint[] CrcTable = CreateCrcTable();

    internal static PngDocument Parse(ReadOnlySpan<byte> encoded) {
        Require(encoded.Length is >= 45 and <= MaximumEncodedBytes &&
            encoded.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Invalid PNG signature or input length.");
        PngDocument document = new PngDocument();
        int offset = 8;
        int chunkCount = 0;
        int expectedFrames = 0;
        uint sequence = 0;
        bool hasHeader = false;
        bool hasPalette = false;
        bool hasTransparency = false;
        bool hasImageData = false;
        bool imageDataEnded = false;
        bool hasEnd = false;
        PngFrame? activeFrame = null;
        while (offset < encoded.Length) {
            Require(++chunkCount <= MaximumChunks && encoded.Length - offset >= 12, "Too many or truncated PNG chunks.");
            uint chunkLength = Read32(encoded, offset);
            Require(chunkLength <= (uint)(encoded.Length - offset - 12), "Invalid PNG chunk length.");
            int length = (int)chunkLength;
            ReadOnlySpan<byte> type = encoded.Slice(offset + 4, 4);
            ReadOnlySpan<byte> payload = encoded.Slice(offset + 8, length);
            for (int character = 0; character < 4; character++) {
                Require(type[character] is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z', "Invalid chunk name.");
                }
            Require((type[2] & 32) == 0, "Reserved PNG chunk bit is set.");
            Require(Crc(encoded.Slice(offset + 4, length + 4)) == Read32(encoded, offset + 8 + length), "PNG CRC mismatch.");
            Require(hasHeader || type.SequenceEqual("IHDR"u8), "IHDR must be first.");
            if (hasImageData && !type.SequenceEqual("IDAT"u8)) {
                imageDataEnded = true;
                }
            if (type.SequenceEqual("IHDR"u8)) {
                Require(!hasHeader && length == 13, "Invalid or duplicate IHDR.");
                document.Width = Dimension(Read32(payload, 0));
                document.Height = Dimension(Read32(payload, 4));
                Require((long)document.Width * document.Height * 4 <= MaximumCanvasBytes, "Canvas exceeds provider memory limit.");
                document.BitDepth = payload[8];
                document.ColorType = payload[9];
                Require(ValidDepth(document.ColorType, document.BitDepth) && payload[10] == 0 && payload[11] == 0 && payload[12] <= 1,
                    "Unsupported PNG color type, depth, compression, filter, or interlace.");
                document.Interlaced = payload[12] == 1;
                document.DefaultImage = new PngFrame { Width = document.Width, Height = document.Height, UsesDefaultImage = true };
                hasHeader = true;
                }
            else if (type.SequenceEqual("PLTE"u8)) {
                Require(!hasPalette && !hasImageData && !hasTransparency && length is > 0 and <= 768 && length % 3 == 0 &&
                    document.ColorType is not 0 and not 4, "Invalid palette.");
                Require(document.ColorType != 3 || length / 3 <= 1 << document.BitDepth, "Palette exceeds indexed sample depth.");
                document.Palette = payload.ToArray();
                hasPalette = true;
                }
            else if (type.SequenceEqual("tRNS"u8)) {
                Require(!hasTransparency && !hasImageData, "Invalid transparency placement.");
                int maximumSample = (1 << document.BitDepth) - 1;
                bool valid = document.ColorType switch {
                    0 => length == 2 && Read16(payload, 0) <= maximumSample,
                    2 => length == 6 && Read16(payload, 0) <= maximumSample && Read16(payload, 2) <= maximumSample && Read16(payload, 4) <= maximumSample,
                    3 => hasPalette && length > 0 && length <= document.Palette.Length / 3,
                    _ => false
                    };
                Require(valid, "Invalid transparency samples.");
                document.Transparency = payload.ToArray();
                hasTransparency = true;
                }
            else if (type.SequenceEqual("acTL"u8)) {
                Require(!document.Animated && !hasImageData && length == 8, "Invalid animation control.");
                uint frames = Read32(payload, 0);
                uint plays = Read32(payload, 4);
                Require(frames is >= 1 and <= ImageProviderProtocol.MaxFrames && plays <= int.MaxValue, "Animation count exceeds ABI limits.");
                expectedFrames = (int)frames;
                document.TotalPlays = (int)plays;
                document.Animated = true;
                Require((long)document.Width * document.Height * 4 * expectedFrames <= MaximumFrameBytes, "Animation exceeds provider frame memory limit.");
                }
            else if (type.SequenceEqual("fcTL"u8)) {
                Require(document.Animated && length == 26 && Read32(payload, 0) == sequence++, "Invalid frame control sequence.");
                Require(activeFrame is null || activeFrame.CompressedLength > 0, "Frame has no image data.");
                Require(document.Frames.Count < expectedFrames, "Too many animation frames.");
                PngFrame frame = new PngFrame {
                    Width = Dimension(Read32(payload, 4)), Height = Dimension(Read32(payload, 8)),
                    X = checked((int)Read32(payload, 12)), Y = checked((int)Read32(payload, 16)),
                    Disposal = payload[24], Blend = payload[25], UsesDefaultImage = !hasImageData
                    };
                Require((long)frame.X + frame.Width <= document.Width && (long)frame.Y + frame.Height <= document.Height &&
                    frame.Disposal <= 2 && frame.Blend <= 1, "Invalid frame rectangle or operation.");
                int denominator = Read16(payload, 22);
                denominator = denominator == 0 ? 100 : denominator;
                int numerator = Read16(payload, 20);
                // Preserve a zero delay; GUI policy controls the minimum playback interval.
                frame.DelayMilliseconds = (numerator * 1000 + denominator / 2) / denominator;
                if (!hasImageData) {
                    Require(document.Frames.Count == 0 && frame.X == 0 && frame.Y == 0 &&
                        frame.Width == document.Width && frame.Height == document.Height, "Default frame must cover the canvas.");
                    document.DefaultImage = frame;
                    }
                document.Frames.Add(frame);
                activeFrame = frame;
                }
            else if (type.SequenceEqual("IDAT"u8)) {
                Require(!imageDataEnded && (document.ColorType != 3 || hasPalette), "Invalid IDAT order or missing palette.");
                AddData(document.DefaultImage, offset + 8, length);
                hasImageData = true;
                }
            else if (type.SequenceEqual("fdAT"u8)) {
                Require(document.Animated && hasImageData && length >= 4 && Read32(payload, 0) == sequence++ &&
                    activeFrame is not null && !activeFrame.UsesDefaultImage, "Invalid frame data sequence.");
                AddData(activeFrame!, offset + 12, length - 4);
                }
            else if (type.SequenceEqual("IEND"u8)) {
                Require(length == 0 && hasImageData && document.DefaultImage.CompressedLength > 0 && offset + 12 == encoded.Length,
                    "Invalid or incomplete PNG end.");
                hasEnd = true;
                }
            else {
                Require((type[0] & 32) != 0, "Unknown critical PNG chunk.");
                // Metadata is never inflated or interpreted as pixels. This preview decoder
                // assumes sRGB samples; ICC/HDR transforms and EXIF orientation are not applied.
                }
            offset += length + 12;
            }
        Require(hasEnd, "PNG has no IEND.");
        if (document.Animated) {
            Require(document.Frames.Count == expectedFrames && activeFrame is not null && activeFrame.CompressedLength > 0,
                "Animation frame count or final frame is incomplete.");
            }
        else {
            document.Frames.Add(document.DefaultImage);
            }
        return document;
        }

    private static void AddData(PngFrame frame, int offset, int length) {
        if (length > 0) {
            frame.Data.Add(new PngDataSlice(offset, length));
            frame.CompressedLength += length;
            }
        }

    private static int Dimension(uint value) {
        Require(value is >= 1 and <= ImageProviderProtocol.MaxDimension, "Dimensions exceed image ABI limits.");
        return (int)value;
        }

    private static bool ValidDepth(int colorType, int depth) {
        return colorType switch {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => depth is 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            _ => false
            };
        }

    internal static ushort Read16(ReadOnlySpan<byte> bytes, int offset) {
        return BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
        }

    internal static uint Read32(ReadOnlySpan<byte> bytes, int offset) {
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
        }

    internal static void Require(bool condition, string explanation) {
        if (!condition) {
            throw new InvalidDataException(explanation);
            }
        }

    private static uint Crc(ReadOnlySpan<byte> bytes) {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes) {
            crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
            }
        return ~crc;
        }

    private static uint[] CreateCrcTable() {
        uint[] table = new uint[256];
        for (uint entry = 0; entry < table.Length; entry++) {
            uint value = entry;
            for (int bit = 0; bit < 8; bit++) {
                value = (value & 1) != 0 ? 0xedb88320U ^ (value >> 1) : value >> 1;
                }
            table[entry] = value;
            }
        return table;
        }
    }
