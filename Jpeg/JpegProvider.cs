namespace Mash.GUI.MNXArchiver.Plugins.Image.Mjpeg;

internal static unsafe class JpegProvider {
    internal static ImageProviderStatus Inspect(byte* source, int length, ImageProviderImageInfo* image) {
        if (image == null) {
            return ImageProviderStatus.InvalidDestination;
            }
        *image = default;
        if (source == null || length is < 4 or > MjpegDocument.MaxEncodedBytes) {
            return ImageProviderStatus.InvalidImage;
            }
        try {
            MjpegDocument document = MjpegDocument.Read(new ReadOnlySpan<byte>(source, length));
            *image = new ImageProviderImageInfo {
                Width = document.Width,
                Height = document.Height,
                FrameCount = document.Frames.Count,
                TotalPlays = document.Frames.Count == 1 ? 1 : 0
                };
            return ImageProviderStatus.Success;
            }
        catch (Exception) {
            return ImageProviderStatus.InvalidImage;
            }
        }

    internal static ImageProviderStatus Decode(byte* source, int length, nint* frames,
        long capacity, int width, int height, int stride, int frameCount, int* delays) {
        if (source == null || length is < 4 or > MjpegDocument.MaxEncodedBytes) {
            return ImageProviderStatus.InvalidImage;
            }
        MjpegDocument document;
        try {
            document = MjpegDocument.Read(new ReadOnlySpan<byte>(source, length));
            }
        catch (Exception) {
            return ImageProviderStatus.InvalidImage;
            }
        if (frames == null || delays == null || frameCount != document.Frames.Count
            || !ValidDestination(document, capacity, width, height, stride)) {
            return ImageProviderStatus.InvalidDestination;
            }
        for (int index = 0; index < frameCount; index++) {
            if (frames[index] == 0) {
                return ImageProviderStatus.InvalidDestination;
                }
            }
        try {
            for (int index = 0; index < frameCount; index++) {
                MjpegDocument.Frame frame = document.Frames[index];
                JpegCodec.Decode(new ReadOnlySpan<byte>(source + frame.Offset, frame.Length),
                    (byte*)frames[index], width, height, stride);
                delays[index] = frameCount == 1 ? 0 : MjpegDocument.FrameDelayMilliseconds;
                }
            return ImageProviderStatus.Success;
            }
        catch (Exception) {
            return ImageProviderStatus.DecodeFailed;
            }
        }

    private static bool ValidDestination(MjpegDocument document, long capacity, int width, int height, int stride) {
        bool full = width == document.Width && height == document.Height;
        bool half = width == (document.Width + 1) / 2 && height == (document.Height + 1) / 2;
        long required = (long)stride * height;
        return (full || half) && stride >= width * 4 && capacity >= required
            && required * document.Frames.Count <= MjpegDocument.MaxOutputBytes;
        }
    }
