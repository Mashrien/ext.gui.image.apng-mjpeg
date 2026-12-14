# PNG / APNG / JPEG / Motion-JPEG provider

`ext.gui.image.apng-mjpeg` **1.0.0** is one independent MNX native image
provider for **MNX GUI 3.0.0–3.0.999**, ABI **1**. It registers `.png`, `.apng`,
`.jpg`, `.jpeg`, `.jpe`, `.jfif`, `.mjpg`, and `.mjpeg`. Input signatures select
the decoder; extensions never substitute for format validation. Install this
single provider to override the host's existing PNG and JPEG preview decoders.

Everything is C# plus the .NET BCL. PNG inflation uses `ZLibStream`; the JPEG
Huffman, progressive-scan, inverse-DCT and color conversion code is internal.
There are no codec NuGet packages, native codec libraries, external processes,
network requests, or platform GUI decoders. The existing GUI contained only
JPEG header preflight code and platform decoders, so no internal pixel decoder
was available to reuse. The BCL has no portable JPEG decoder. The implementation
therefore supplies its own bounded decoder instead of adding a dependency.

## Formats and output

- PNG: all standard grayscale, RGB, palette, grayscale-alpha and RGBA bit
  depths; all five row filters; Adam7; palette and sample transparency.
- APNG: frame rectangles, SOURCE/OVER blending, all three disposal modes,
  separate poster images, frame delay fractions and repeat counts.
- JPEG: 8-bit Huffman baseline, extended sequential and progressive DCT;
  grayscale, YCbCr, direct RGB, Adobe CMYK/YCCK; chroma subsampling, custom
  Huffman/quantization tables and restart markers.
- MJPEG: finite concatenated complete JPEG images, optionally separated by
  whitespace; finite MIME `multipart/x-mixed-replace` bodies starting at a
  boundary, or preceded by MIME headers declaring that boundary. Each part
  requires `Content-Type: image/jpeg`; optional `Content-Length` must match.
  Both CRLF and LF lines work. A multipart closing boundary is required.
- Every MJPEG frame must have the same dimensions and its own JPEG tables.
  These formats do not provide reliable frame timing, so multi-frame MJPEG
  uses **33 milliseconds per frame** and repeats indefinitely. One frame is
  a still image with zero delay and one play.
- Output is composited, top-down, premultiplied BGRA8. JPEG is opaque. Full
  resolution and half resolution rounded upward are accepted. PNG half-size
  averages premultiplied 2×2 blocks; JPEG half-size selects every second
  decoded pixel after chroma expansion. Row padding is preserved.

AVI/QuickTime/MP4 containers, HTTP responses/chunked transfer, live camera
connections, MIME base64/quoted-printable, partial streams, abbreviated JPEGs
with omitted/shared tables, arithmetic/lossless/hierarchical JPEG, JPEG 2000,
and 12-bit JPEG are **not supported**. CMYK without a recognized Adobe marker
is rejected rather than guessing channel polarity. EXIF orientation, ICC,
gamma/HDR transforms and embedded thumbnails are not applied. Samples are
treated as sRGB; CMYK uses basic ink conversion rather than ICC color management.

See [PNG details](docs/PNG.md) for PNG/APNG parsing, compositing and limits.
JPEG coding follows [ITU-T T.81](https://www.w3.org/Graphics/JPEG/itu-t81.pdf).

## Limits and memory

All dimensions, frame counts and working budgets are checked before allocating
pixel/coefficient arrays. Header inspection walks the complete frame/chunk
envelope without decoding pixel rasters; entropy/filter integrity is checked
during decoding. JPEG segment lengths, Huffman trees, component identifiers,
table references, scan ordering and quantization entries are validated.

| Limit | PNG/APNG | JPEG/MJPEG |
| --- | --- | --- |
| Encoded input | 512 MiB | 128 MiB |
| Dimension | 16,384 | 16,384 |
| Canvas pixels | 16,777,216 | 16,777,216 |
| Frames | 1,024 | 1,024 |
| All full-size output pixels as BGRA | 512 MiB | 256 MiB |
| Additional bounded work | 65,536 chunks | 128 scans and 8,388,608 scanned blocks per JPEG |

The full-size frame limit applies to half-size requests too. Decoders write
directly to host-provided output frames and retain only one active frame's
working buffers. JPEG coefficient/sample storage is conservatively bounded by
`3 * 64 * MCU-columns * MCU-rows * sum(component-H * component-V)` bytes, with
a **128 MiB hard cap**; table/index/scratch overhead is below 1 MiB. PNG uses
up to 8 bytes per canvas pixel plus 4 MiB parser/row scratch. A shared host
reservation of **16 bytes per source canvas pixel plus 8 MiB**, in addition to
encoded input and all host output/display buffers, covers both decoders and
JPEG block padding. No source-size copy is made. These are implementation
limits, and the host's own lower preview budget still applies.

ABI 1 exports `mnx_image_provider_abi_version`, `mnx_image_provider_describe`,
`mnx_image_provider_inspect`, and `mnx_image_provider_decode`. The descriptor
advertises release/host bounds; the host performs version compatibility checks.
Caller buffers must remain valid and nonoverlapping for the call, including
separate output frames. No pointer is retained. A failed decode can have
partially written frames; the host must discard all outputs. ABI 1 has no
in-call cancellation facility; the host can cancel before or after decoding.

Both host frontends must prefer the matching installed provider before their
built-in PNG/JPEG paths. Animation settings and host budgets continue to apply.
Do not install obsolete standalone APNG/MJPEG providers alongside this combined
provider, because their extension claims overlap.

## Build and focused checks

Linux x64, with .NET 10 and NativeAOT prerequisites:

```sh
./build.sh
python3 tests/check_png.py
python3 tests/check_jpeg.py
```

The sole distributed binary is
`../MNX_Builds/ext.gui.image.apng-mjpeg/linux-x64/ext.gui.image.apng-mjpeg.mnxp`.
`build.sh` accepts an alternative output directory as its first argument.

Windows x64, from a Windows NativeAOT toolchain:

```powershell
./build.ps1
python tests/check_png.py ../MNX_Builds/ext.gui.image.apng-mjpeg/win-x64/ext.gui.image.apng-mjpeg.mnxp
python tests/check_jpeg.py ../MNX_Builds/ext.gui.image.apng-mjpeg/win-x64/ext.gui.image.apng-mjpeg.mnxp
```

NativeAOT embeds managed runtime support and produces one `.mnxp` per platform;
normal operating-system runtime libraries are still required. Builds use the
sibling projects' explicit x86-64-v3/AVX2 baseline and compiler pack 10.0.14 or
newer. Windows build/runtime have not been verified on this Linux machine.

Both headless harnesses call the actual native exports. The PNG harness uses
only Python's standard library. The JPEG harness uses Pillow **only for test
fixture encoding and independent reference pixels**, never in the plugin.
Checks cover static/progressive/subsampled/color/restart JPEG, raw and multipart
MJPEG, PNG bit depths/filters/Adam7, APNG composition/disposal/poster/timing,
half-size output, buffer guards, malformed data and allocation limits. They
do not open desktop windows. Sources are licensed under GPLv3; see `LICENSE`.

## Host compatibility and build numbering

This revision targets MNXArchiver **3.1** and `mnx` **1.4** (host contract 3.1). `mnxi` does not load archive modules. Release 1.1.0 uses an automatically incremented fourth version component from `BuildNumber.txt`; the native descriptor reports that exact assembly version. A normal project build or publish reserves a new counter. Set `PluginBuildNumber` explicitly only when reproducing an already reserved release across platforms.
