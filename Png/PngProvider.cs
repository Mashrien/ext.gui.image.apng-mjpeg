namespace Mash.GUI.MNXArchiver.Plugins.Image.Apng;

internal static unsafe class PngProvider {
    internal static ImageProviderStatus Inspect(byte* source, int length, ImageProviderImageInfo* image) {
        if (image == null) {
            return ImageProviderStatus.InvalidDestination;
            }
        *image = default;
        if (source == null || length <= 0 || length > PngDocument.MaximumEncodedBytes) {
            return ImageProviderStatus.InvalidImage;
            }
        try {
            PngDocument document = PngDocument.Parse(new ReadOnlySpan<byte>(source, length));
            *image = new ImageProviderImageInfo {
                Width = document.Width, Height = document.Height,
                FrameCount = document.Frames.Count, TotalPlays = document.TotalPlays
                };
            return ImageProviderStatus.Success;
            }
        catch (Exception) {
            return ImageProviderStatus.InvalidImage;
            }
        }

    internal static ImageProviderStatus Decode(byte* source, int length, nint* frames, long capacity,
        int width, int height, int stride, int frameCount, int* delays) {
        if (source == null || length <= 0 || length > PngDocument.MaximumEncodedBytes) {
            return ImageProviderStatus.InvalidImage;
            }
        PngDocument document;
        try {
            document = PngDocument.Parse(new ReadOnlySpan<byte>(source, length));
            }
        catch (Exception) {
            return ImageProviderStatus.InvalidImage;
            }
        bool fullSize = width == document.Width && height == document.Height;
        bool halfSize = width == (document.Width + 1) / 2 && height == (document.Height + 1) / 2;
        if ((!fullSize && !halfSize) || frames == null || delays == null || frameCount != document.Frames.Count ||
            stride < (long)width * 4 || capacity < (long)stride * height || capacity > nint.MaxValue) {
            return ImageProviderStatus.InvalidDestination;
            }
        for (int frame = 0; frame < frameCount; frame++) {
            if (frames[frame] == 0) {
                return ImageProviderStatus.InvalidDestination;
                }
            }
        try {
            PngDecoder.Decode(source, document, frames, width, height, stride, delays);
            return ImageProviderStatus.Success;
            }
        catch (Exception) {
            // Output may be partially written; the host must discard every frame on failure.
            return ImageProviderStatus.DecodeFailed;
            }
        }
    }
