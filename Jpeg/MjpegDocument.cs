using System.Globalization;
using System.Text;

namespace Mash.GUI.MNXArchiver.Plugins.Image.Mjpeg;

/// <summary>Indexes complete JPEG frames without retaining or decoding a pixel raster.</summary>
internal sealed class MjpegDocument {
    internal const int MaxEncodedBytes = 128 * 1024 * 1024;
    internal const long MaxOutputBytes = 256L * 1024 * 1024;
    internal const int FrameDelayMilliseconds = 33;
    private const int MaxHeaderBytes = 16 * 1024;
    internal readonly record struct Frame(int Offset, int Length);
    internal List<Frame> Frames { get; } = [];
    internal int Width { get; private set; }
    internal int Height { get; private set; }

    internal static MjpegDocument Read(ReadOnlySpan<byte> source) {
        if (source.Length is < 4 or > MaxEncodedBytes) {
            throw new InvalidDataException("Encoded image exceeds the supported size range.");
            }
        MjpegDocument document = new MjpegDocument();
        if (source[0] == 255 && source[1] == 0xD8) {
            int offset = 0;
            while (offset < source.Length) {
                offset += document.AddFrame(source, offset);
                SkipWhitespace(source, ref offset);
                }
            }
        else {
            document.ReadMultipart(source);
            }
        if (document.Frames.Count == 0) {
            throw new InvalidDataException("No JPEG frames were found.");
            }
        return document;
        }

    private int AddFrame(ReadOnlySpan<byte> source, int offset) {
        if (Frames.Count == ImageProviderProtocol.MaxFrames) {
            throw new InvalidDataException("Too many Motion-JPEG frames.");
            }
        JpegCodec.Header header = JpegCodec.Inspect(source[offset..]);
        if (Frames.Count == 0) {
            Width = header.Width;
            Height = header.Height;
            }
        else if (Width != header.Width || Height != header.Height) {
            throw new InvalidDataException("Motion-JPEG frames must share dimensions.");
            }
        if ((long)Width * Height * 4 * (Frames.Count + 1) > MaxOutputBytes) {
            throw new InvalidDataException("Motion-JPEG decoded frame budget exceeded.");
            }
        Frames.Add(new Frame(offset, header.Length));
        return header.Length;
        }

    private void ReadMultipart(ReadOnlySpan<byte> source) {
        int offset = 0;
        string? declaredBoundary = null;
        if (!source.StartsWith("--"u8)) {
            Dictionary<string, string> headers = ReadHeaders(source, ref offset);
            if (!headers.TryGetValue("Content-Type", out string? contentType)) {
                throw new InvalidDataException("A JPEG or multipart signature is required.");
                }
            string[] fields = contentType.Split(';');
            if (!fields[0].Trim().Equals("multipart/x-mixed-replace", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Unsupported multipart media type.");
                }
            foreach (string field in fields.Skip(1)) {
                int equals = field.IndexOf('=');
                if (equals > 0 && field[..equals].Trim().Equals("boundary", StringComparison.OrdinalIgnoreCase)) {
                    if (declaredBoundary is not null) {
                        throw new InvalidDataException("Duplicate MIME boundary parameter.");
                        }
                    declaredBoundary = "--" + field[(equals + 1)..].Trim().Trim('"');
                    }
                }
            if (declaredBoundary is null) {
                throw new InvalidDataException("MIME boundary parameter is missing.");
                }
            }
        string boundary = ReadLine(source, ref offset);
        if (!boundary.StartsWith("--", StringComparison.Ordinal) || boundary.Length is < 3 or > 72
            || boundary.Any(character => character < 33 || character > 126)
            || (declaredBoundary is not null && boundary != declaredBoundary)) {
            throw new InvalidDataException("Invalid MIME boundary.");
            }
        while (true) {
            Dictionary<string, string> headers = ReadHeaders(source, ref offset);
            if (!headers.TryGetValue("Content-Type", out string? mediaType)
                || !mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Every multipart frame must have Content-Type: image/jpeg.");
                }
            int length = AddFrame(source, offset);
            if (headers.TryGetValue("Content-Length", out string? contentLength)
                && (!int.TryParse(contentLength, NumberStyles.None, CultureInfo.InvariantCulture, out int declaredLength)
                    || declaredLength != length)) {
                throw new InvalidDataException("Multipart Content-Length does not match its JPEG frame.");
                }
            if (headers.TryGetValue("Content-Transfer-Encoding", out string? encoding)
                && !encoding.Equals("binary", StringComparison.OrdinalIgnoreCase)
                && !encoding.Equals("8bit", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Encoded MIME frame bodies are unsupported.");
                }
            offset += length;
            if (ReadLine(source, ref offset).Length != 0) {
                throw new InvalidDataException("Expected newline after multipart JPEG frame.");
                }
            string separator = ReadLine(source, ref offset, allowEnd: true);
            if (separator == boundary + "--") {
                SkipWhitespace(source, ref offset);
                if (offset != source.Length) {
                    throw new InvalidDataException("Unexpected multipart epilogue.");
                    }
                return;
                }
            if (separator != boundary) {
                throw new InvalidDataException("Missing or inconsistent multipart boundary.");
                }
            }
        }

    private static Dictionary<string, string> ReadHeaders(ReadOnlySpan<byte> source, ref int offset) {
        int start = offset;
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true) {
            string line = ReadLine(source, ref offset);
            if (offset - start > MaxHeaderBytes || headers.Count > 64) {
                throw new InvalidDataException("Multipart headers exceed the supported limit.");
                }
            if (line.Length == 0) {
                return headers;
                }
            int colon = line.IndexOf(':');
            if (colon <= 0 || !headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim())) {
                throw new InvalidDataException("Malformed or duplicate multipart header.");
                }
            }
        }

    private static string ReadLine(ReadOnlySpan<byte> source, ref int offset, bool allowEnd = false) {
        int start = offset;
        while (offset < source.Length && source[offset] != 10) {
            if (offset - start >= MaxHeaderBytes || source[offset] > 127 || source[offset] == 0) {
                throw new InvalidDataException("Invalid or oversized multipart header line.");
                }
            offset++;
            }
        int length = offset - start;
        if (offset == source.Length && !allowEnd) {
            throw new InvalidDataException("Truncated multipart header or boundary.");
            }
        if (offset < source.Length) {
            offset++;
            }
        if (length > 0 && source[start + length - 1] == 13) {
            length--;
            }
        return Encoding.ASCII.GetString(source.Slice(start, length));
        }

    private static void SkipWhitespace(ReadOnlySpan<byte> source, ref int offset) {
        while (offset < source.Length && source[offset] is 9 or 10 or 13 or 32) {
            offset++;
            }
        }
    }
