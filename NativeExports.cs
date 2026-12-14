using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mash.GUI.MNXArchiver.Plugins.Image.Apng;
using Mash.GUI.MNXArchiver.Plugins.Image.Mjpeg;

namespace Mash.GUI.MNXArchiver.Plugins.Image.ApngMjpeg;

/// <summary>One ABI provider for PNG/APNG and JPEG/MJPEG, dispatched by actual input signature.</summary>
internal static unsafe class NativeExports {
    private static readonly ImageProviderDescription Description =
        new ImageProviderDescription("apng-mjpeg", "PNG / APNG / JPEG / Motion-JPEG", MnxPluginRelease.Version, "3.1.0", "3.1.999.65535",
            [".png", ".apng", ".jpg", ".jpeg", ".jpe", ".jfif", ".mjpg", ".mjpeg"]);

    [UnmanagedCallersOnly(EntryPoint = "mnx_image_provider_abi_version", CallConvs = [typeof(CallConvCdecl)])]
    public static uint GetAbiVersion() {
        return ImageProviderProtocol.AbiVersion;
        }

    [UnmanagedCallersOnly(EntryPoint = "mnx_image_provider_describe", CallConvs = [typeof(CallConvCdecl)])]
    public static int Describe(byte* destination, int capacity) {
        try {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(Description, ImageProviderJson.Default.ImageProviderDescription);
            if (destination != null && capacity >= json.Length) {
                json.CopyTo(new Span<byte>(destination, json.Length));
                }
            return json.Length;
            }
        catch (Exception) {
            return -1;
            }
        }

    [UnmanagedCallersOnly(EntryPoint = "mnx_image_provider_inspect", CallConvs = [typeof(CallConvCdecl)])]
    public static ImageProviderStatus Inspect(byte* source, int length, ImageProviderImageInfo* image) {
        return IsPng(source, length) ? PngProvider.Inspect(source, length, image)
            : JpegProvider.Inspect(source, length, image);
        }

    [UnmanagedCallersOnly(EntryPoint = "mnx_image_provider_decode", CallConvs = [typeof(CallConvCdecl)])]
    public static ImageProviderStatus Decode(byte* source, int length, nint* frames, long capacity,
        int width, int height, int stride, int frameCount, int* delays) {
        return IsPng(source, length) ? PngProvider.Decode(source, length, frames, capacity, width, height, stride, frameCount, delays)
            : JpegProvider.Decode(source, length, frames, capacity, width, height, stride, frameCount, delays);
        }

    private static bool IsPng(byte* source, int length) {
        return source != null && length >= 8 && source[0] == 137
            && new ReadOnlySpan<byte>(source + 1, 7).SequenceEqual("PNG\r\n\x1a\n"u8);
        }
    }
