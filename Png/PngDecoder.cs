using System.IO.Compression;

namespace Mash.GUI.MNXArchiver.Plugins.Image.Apng;

/// <summary>Reconstructs scanlines into one compositing canvas and one optional disposal backup.</summary>
internal static unsafe class PngDecoder {
    private static readonly int[] PassX = [0, 4, 0, 2, 0, 1, 0];
    private static readonly int[] PassY = [0, 0, 4, 0, 2, 0, 1];
    private static readonly int[] PassStepX = [8, 8, 4, 4, 2, 2, 1];
    private static readonly int[] PassStepY = [8, 8, 8, 4, 4, 2, 2];

    internal static void Decode(byte* encoded, PngDocument document, nint* frames,
        int outputWidth, int outputHeight, int stride, int* delays) {
        byte[] canvas = new byte[checked(document.Width * document.Height * 4)];
        byte[]? previous = null;
        int maximumRowBytes = (document.Width * document.Channels * document.BitDepth + 7) / 8;
        byte[] currentRow = new byte[maximumRowBytes + 1];
        byte[] previousRow = new byte[maximumRowBytes];
        // A separate default PNG is a poster, never the initial animation canvas.
        // Validate its compressed payload too, then discard its pixels.
        if (document.Animated && !document.Frames[0].UsesDefaultImage) {
            DecodeFrame(encoded, document, document.DefaultImage, canvas, currentRow, previousRow);
            Array.Clear(canvas);
            }
        for (int frameIndex = 0; frameIndex < document.Frames.Count; frameIndex++) {
            PngFrame frame = document.Frames[frameIndex];
            if (frame.Disposal == 2 && frameIndex > 0) {
                previous ??= new byte[canvas.Length];
                canvas.CopyTo(previous, 0);
                }
            DecodeFrame(encoded, document, frame, canvas, currentRow, previousRow);
            CopyOutput(canvas, document.Width, document.Height, (byte*)frames[frameIndex], outputWidth, outputHeight, stride);
            delays[frameIndex] = document.Animated ? frame.DelayMilliseconds : 0;
            if (frame.Disposal == 1 || frame.Disposal == 2 && frameIndex == 0) {
                for (int row = 0; row < frame.Height; row++) {
                    canvas.AsSpan(((row + frame.Y) * document.Width + frame.X) * 4, frame.Width * 4).Clear();
                    }
                }
            else if (frame.Disposal == 2) {
                previous!.CopyTo(canvas, 0);
                }
            }
        }

    private static void DecodeFrame(byte* encoded, PngDocument document, PngFrame frame, byte[] canvas,
        byte[] current, byte[] previous) {
        using PngCompressedStream compressed = new PngCompressedStream(encoded, frame);
        PngDocument.Require(compressed.Length >= 6, "Truncated zlib stream.");
        int zlibHeader = compressed.ByteAt(0) * 256 + compressed.ByteAt(1);
        PngDocument.Require((zlibHeader >> 8 & 15) == 8 && (zlibHeader >> 12) <= 7 && zlibHeader % 31 == 0 &&
            (zlibHeader & 32) == 0, "Unsupported zlib header or preset dictionary.");
        uint expectedAdler = 0;
        for (int index = 4; index > 0; index--) {
            expectedAdler = expectedAdler << 8 | compressed.ByteAt(compressed.Length - index);
            }
        uint adlerLow = 1;
        uint adlerHigh = 0;
        using ZLibStream inflater = new ZLibStream(compressed, CompressionMode.Decompress);
        int passCount = document.Interlaced ? 7 : 1;
        int bitsPerPixel = document.Channels * document.BitDepth;
        int filterDistance = Math.Max(1, (bitsPerPixel + 7) / 8);
        // Two scanlines are the only decompression scratch, including for 16-bit/Adam7.
        for (int pass = 0; pass < passCount; pass++) {
            int startX = document.Interlaced ? PassX[pass] : 0;
            int startY = document.Interlaced ? PassY[pass] : 0;
            int stepX = document.Interlaced ? PassStepX[pass] : 1;
            int stepY = document.Interlaced ? PassStepY[pass] : 1;
            int width = Math.Max(0, (frame.Width - startX + stepX - 1) / stepX);
            int height = Math.Max(0, (frame.Height - startY + stepY - 1) / stepY);
            if (width == 0 || height == 0) {
                continue;
                }
            int rowBytes = (width * bitsPerPixel + 7) / 8;
            Array.Clear(previous);
            for (int row = 0; row < height; row++) {
                Span<byte> filtered = current.AsSpan(0, rowBytes + 1);
                inflater.ReadExactly(filtered);
                UpdateAdler(filtered, ref adlerLow, ref adlerHigh);
                Span<byte> pixels = current.AsSpan(1, rowBytes);
                Unfilter(current[0], pixels, previous.AsSpan(0, rowBytes), filterDistance);
                WritePixels(document, frame, pixels, canvas, width, startX, startY + row * stepY, stepX);
                pixels.CopyTo(previous);
                }
            }
        PngDocument.Require(inflater.ReadByte() == -1, "PNG stream expands beyond its declared scanlines.");
        PngDocument.Require((adlerHigh << 16 | adlerLow) == expectedAdler, "PNG zlib checksum mismatch or truncation.");
        }

    private static void UpdateAdler(ReadOnlySpan<byte> data, ref uint low, ref uint high) {
        foreach (byte value in data) {
            low = (low + value) % 65521;
            high = (high + low) % 65521;
            }
        }

    private static void Unfilter(int filter, Span<byte> current, ReadOnlySpan<byte> previous, int distance) {
        PngDocument.Require(filter <= 4, "Invalid PNG scanline filter.");
        for (int index = 0; index < current.Length; index++) {
            int left = index >= distance ? current[index - distance] : 0;
            int above = previous[index];
            int upperLeft = index >= distance ? previous[index - distance] : 0;
            int prediction = filter switch {
                0 => 0, 1 => left, 2 => above, 3 => (left + above) / 2,
                4 => Paeth(left, above, upperLeft), _ => 0
                };
            current[index] = unchecked((byte)(current[index] + prediction));
            }
        }

    private static int Paeth(int left, int above, int upperLeft) {
        int prediction = left + above - upperLeft;
        int leftDistance = Math.Abs(prediction - left);
        int aboveDistance = Math.Abs(prediction - above);
        int cornerDistance = Math.Abs(prediction - upperLeft);
        return leftDistance <= aboveDistance && leftDistance <= cornerDistance ? left : aboveDistance <= cornerDistance ? above : upperLeft;
        }

    private static void WritePixels(PngDocument document, PngFrame frame, ReadOnlySpan<byte> row, byte[] canvas,
        int width, int startX, int y, int stepX) {
        Span<int> samples = stackalloc int[4];
        int channels = document.Channels;
        int maximumSample = (1 << document.BitDepth) - 1;
        for (int pixel = 0; pixel < width; pixel++) {
            for (int channel = 0; channel < channels; channel++) {
                samples[channel] = ReadSample(row, pixel * channels + channel, document.BitDepth);
                }
            int red;
            int green;
            int blue;
            int alpha = 255;
            if (document.ColorType == 3) {
                int paletteIndex = samples[0];
                PngDocument.Require(paletteIndex < document.Palette.Length / 3, "PNG references an absent palette entry.");
                red = document.Palette[paletteIndex * 3];
                green = document.Palette[paletteIndex * 3 + 1];
                blue = document.Palette[paletteIndex * 3 + 2];
                if (paletteIndex < document.Transparency.Length) {
                    alpha = document.Transparency[paletteIndex];
                    }
                }
            else {
                red = ScaleSample(samples[0], maximumSample);
                green = document.ColorType is 0 or 4 ? red : ScaleSample(samples[1], maximumSample);
                blue = document.ColorType is 0 or 4 ? red : ScaleSample(samples[2], maximumSample);
                if (document.ColorType is 4 or 6) {
                    alpha = ScaleSample(samples[channels - 1], maximumSample);
                    }
                else if (document.Transparency.Length > 0) {
                    bool transparent = samples[0] == PngDocument.Read16(document.Transparency, 0);
                    if (document.ColorType == 2) {
                        transparent &= samples[1] == PngDocument.Read16(document.Transparency, 2) &&
                            samples[2] == PngDocument.Read16(document.Transparency, 4);
                        }
                    alpha = transparent ? 0 : 255;
                    }
                }
            int destination = ((frame.Y + y) * document.Width + frame.X + startX + pixel * stepX) * 4;
            int premultipliedBlue = (blue * alpha + 127) / 255;
            int premultipliedGreen = (green * alpha + 127) / 255;
            int premultipliedRed = (red * alpha + 127) / 255;
            if (frame.Blend == 1) {
                int inverseAlpha = 255 - alpha;
                canvas[destination] = (byte)(premultipliedBlue + (canvas[destination] * inverseAlpha + 127) / 255);
                canvas[destination + 1] = (byte)(premultipliedGreen + (canvas[destination + 1] * inverseAlpha + 127) / 255);
                canvas[destination + 2] = (byte)(premultipliedRed + (canvas[destination + 2] * inverseAlpha + 127) / 255);
                canvas[destination + 3] = (byte)(alpha + (canvas[destination + 3] * inverseAlpha + 127) / 255);
                }
            else {
                canvas[destination] = (byte)premultipliedBlue;
                canvas[destination + 1] = (byte)premultipliedGreen;
                canvas[destination + 2] = (byte)premultipliedRed;
                canvas[destination + 3] = (byte)alpha;
                }
            }
        }

    private static int ReadSample(ReadOnlySpan<byte> row, int sample, int depth) {
        if (depth == 16) {
            return PngDocument.Read16(row, sample * 2);
            }
        if (depth == 8) {
            return row[sample];
            }
        int bit = sample * depth;
        return row[bit / 8] >> (8 - depth - bit % 8) & (1 << depth) - 1;
        }

    private static int ScaleSample(int sample, int maximum) {
        return (sample * 255 + maximum / 2) / maximum;
        }

    private static void CopyOutput(byte[] canvas, int sourceWidth, int sourceHeight, byte* destination,
        int width, int height, int stride) {
        if (width == sourceWidth && height == sourceHeight) {
            for (int y = 0; y < height; y++) {
                canvas.AsSpan(y * width * 4, width * 4).CopyTo(new Span<byte>(destination + (long)y * stride, width * 4));
                }
            return;
            }
        // Average premultiplied samples so transparent edges keep their correct color.
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                int sampleWidth = Math.Min(2, sourceWidth - x * 2);
                int sampleHeight = Math.Min(2, sourceHeight - y * 2);
                int samples = sampleWidth * sampleHeight;
                for (int channel = 0; channel < 4; channel++) {
                    int total = 0;
                    for (int dy = 0; dy < sampleHeight; dy++) {
                        for (int dx = 0; dx < sampleWidth; dx++) {
                            total += canvas[((y * 2 + dy) * sourceWidth + x * 2 + dx) * 4 + channel];
                            }
                        }
                    destination[(long)y * stride + x * 4 + channel] = (byte)((total + samples / 2) / samples);
                    }
                }
            }
        }
    }
