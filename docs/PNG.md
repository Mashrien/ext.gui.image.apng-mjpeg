# PNG / APNG image provider

This documents the PNG/APNG portion of the combined `ext.gui.image.apng-mjpeg`
1.0.0 NativeAOT provider. Its `.png` and `.apng` extension registrations override
the built-in PNG preview when installed in MNX GUI 3.x; JPEG/MJPEG is described
in the [main README](../README.md). The PNG implementation is C# plus the .NET BCL `ZLibStream`; it has
no image-codec package, external executable, or separately shipped native DLL.

## Supported images

- PNG grayscale (1/2/4/8/16 bit), RGB (8/16), indexed color (1/2/4/8),
  grayscale-alpha (8/16), and RGBA (8/16).
- All five PNG row filters, noninterlaced images, and all seven Adam7 passes.
- Palette and grayscale/RGB `tRNS` transparency, including 16-bit comparisons
  before reduction to 8-bit output.
- APNG frame rectangles, SOURCE and OVER blending, and NONE, BACKGROUND, and
  PREVIOUS disposal. A separate default PNG/poster is validated and excluded
  from animation playback. First-frame PREVIOUS acts as BACKGROUND.
- Frame delay fractions rounded to milliseconds (zero denominator means 100),
  total play counts, and zero/infinite repeats. The host owns minimum-delay
  playback policy. Still-image delay is zero and total plays is one.
- Fully composited, top-down premultiplied BGRA8 output, either original size
  or half size rounded upward. Half size averages premultiplied 2x2 blocks,
  with partial blocks at odd edges. Caller stride padding is untouched.

The decoder follows the [W3C PNG Third Edition](https://www.w3.org/TR/png-3/),
including its APNG chunk and rendering rules.

## Boundaries and integrity

Inspection validates the complete PNG signature/chunk envelope, every chunk's
CRC, critical chunk names, required chunk ordering, palette/transparency,
APNG sequence numbers, frame count and frame rectangles. Pixel decoding then
validates filter bytes, palette references, zlib header/checksum, and exact
inflated scanline lengths. Ancillary metadata is CRC checked but is never
inflated or recursively parsed.

Explicit limits apply before pixel allocation:

| Limit | Value |
| --- | --- |
| Encoded input | 512 MiB |
| Each canvas dimension | 16,384 pixels |
| Canvas BGRA8 bytes | 64 MiB (16,777,216 pixels) |
| Animation frames | 1,024 |
| All full-size output frames combined | 512 MiB |
| PNG chunks | 65,536 |
| Total plays | 0 through 2,147,483,647 (ABI signed integer limit) |

The full-size frame limit also applies to half-size requests because inspection
precedes the output-size selection. Decode retains one full-size canvas and
one optional disposal backup, plus two scanlines and bounded chunk descriptors.
It writes output directly into the host-owned frames and never caches another
complete animation. Reserve `width * height * 8`, host output/display buffers,
and 4 MiB for parser/row scratch in the host preflight budget. The combined
provider's shared host reservation is 16 bytes per source pixel plus 8 MiB,
which also covers JPEG coefficient/sample planes and block padding.

Color samples are assumed to be sRGB. ICC, gamma/chromaticity, HDR color-space
transforms, and EXIF orientation are not applied. Thus non-sRGB tagged images
can differ in color from a color-managed viewer. Ancillary metadata validity
beyond CRC/envelope is not assessed. Unsupported critical extensions and
nonstandard compression/filter methods are rejected. This is an in-memory
preview decoder, not a PNG editor or encoder.

## Contract and integration

The checked-in `ImageProviderProtocol.cs` and `include/mnx_image_provider.h`
match MNX image ABI **1**. The four exports are:

- `mnx_image_provider_abi_version`
- `mnx_image_provider_describe`
- `mnx_image_provider_inspect`
- `mnx_image_provider_decode`

The descriptor declares plugin release **1.0.0** and an inclusive host release
range **3.0.0–3.0.999**. The host validates both that plugin release against its
accepted plugin range and its own release against this provider's host range.
ABI 1 has no host-version argument or handshake, so the provider cannot
independently query the host's release. The provider validates each caller's
frame count, dimensions, pointers, stride, and capacity and retains no pointers.
Source and output storage must remain valid and nonoverlapping for the call;
frame buffers must not alias one another. On any decode failure the host must
discard all frames, because some buffers can already have been written.

ABI 1 has no cancellation callback/token and decode cannot be interrupted from
within this ABI. The host can cancel before/after the synchronous call. The
provider performs no I/O or background work and bounds all inflation by the
expected scanline count.

PNG overrides need provider-first dispatch in both the shared
`windows/Previews/ImagePreflight.cs` path and GTK's
`src/Previews/PreviewWindow.cs`. If no provider claims the extension, the host
can fall back to its built-in decoder. Animation settings and host memory limits
still apply to the provider's reported frame count. Installing the plugin alone
in an older host which always prioritizes built-in PNG will not override PNG.

## Build and focused checks

Linux x64 (requires .NET 10 SDK and NativeAOT prerequisites):

```sh
./build.sh
python3 tests/check_png.py
```

The resulting single distributable file is
`../MNX_Builds/ext.gui.image.apng-mjpeg/linux-x64/ext.gui.image.apng-mjpeg.mnxp`.
An optional first argument to `build.sh` selects another output directory.

Windows x64, from a Windows NativeAOT build environment:

```powershell
./build.ps1
python tests/check_png.py ../MNX_Builds/ext.gui.image.apng-mjpeg/win-x64/ext.gui.image.apng-mjpeg.mnxp
```

`NativeExtension.targets` renames the shared native binary to `.mnxp` and uses
the existing project's explicit x86-64-v3/AVX2 baseline. The SDK's BCL platform
compression support is included in the NativeAOT artifact; normal operating
system runtime libraries are still required. The compiler pack is pinned to
at least 10.0.14, matching the current sibling provider build convention.

The Python standard-library harness loads the actual native artifact and
creates its fixtures in memory. It covers all 15 legal color/depth combinations,
all row filters, Adam7, compositing/disposal/poster behavior, delays/repeats,
odd half-size output, buffer guards/padding, corrupt CRCs/sequences/zlib,
truncation, invalid destinations, and allocation limits. No desktop is opened.
Linux native build and tests have been run. Windows script is provided but the
Windows build and runtime have not been verified.
