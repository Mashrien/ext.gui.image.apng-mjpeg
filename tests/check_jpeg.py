#!/usr/bin/env python3
"""Headless native ABI checks. Pillow only generates/compares independent fixtures."""
import ctypes
import io
import json
import pathlib
import sys
from PIL import Image

ROOT = pathlib.Path(__file__).resolve().parents[1]
PLUGIN = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "bin/publish/linux-x64/ext.gui.image.apng-mjpeg.mnxp"
library = ctypes.CDLL(str(PLUGIN.resolve()))


class Info(ctypes.Structure):
    _fields_ = [(name, ctypes.c_int32) for name in ("width", "height", "frames", "plays")]


library.mnx_image_provider_abi_version.restype = ctypes.c_uint32
library.mnx_image_provider_describe.argtypes = [ctypes.c_void_p, ctypes.c_int32]
library.mnx_image_provider_inspect.argtypes = [ctypes.c_void_p, ctypes.c_int32, ctypes.POINTER(Info)]
library.mnx_image_provider_decode.argtypes = [ctypes.c_void_p, ctypes.c_int32,
    ctypes.POINTER(ctypes.c_void_p), ctypes.c_int64, ctypes.c_int32, ctypes.c_int32,
    ctypes.c_int32, ctypes.c_int32, ctypes.POINTER(ctypes.c_int32)]


def encode(image, **options):
    output = io.BytesIO()
    image.save(output, "JPEG", quality=92, **options)
    return output.getvalue()


def inspect(encoded, expected=0):
    info = Info()
    status = library.mnx_image_provider_inspect(encoded, len(encoded), ctypes.byref(info))
    assert status == expected, ("inspect", status, expected)
    return info


def decode(encoded, half=False, expected=0):
    info = inspect(encoded)
    width = (info.width + 1) // 2 if half else info.width
    height = (info.height + 1) // 2 if half else info.height
    stride = width * 4 + 12
    capacity = stride * height
    # Sentinel margins verify row padding and both ends of each native buffer.
    buffers = [(ctypes.c_ubyte * (capacity + 32))(*([0xA5] * (capacity + 32))) for _ in range(info.frames)]
    pointers = (ctypes.c_void_p * info.frames)(*[ctypes.addressof(buffer) + 16 for buffer in buffers])
    delays = (ctypes.c_int32 * info.frames)()
    status = library.mnx_image_provider_decode(encoded, len(encoded), pointers, capacity,
        width, height, stride, info.frames, delays)
    assert status == expected, ("decode", status, expected)
    pixels = []
    for buffer in buffers:
        assert bytes(buffer[:16]) == bytes([0xA5] * 16)
        assert bytes(buffer[-16:]) == bytes([0xA5] * 16)
        output = bytearray()
        for y in range(height):
            row = bytes(buffer[16 + y * stride:16 + (y + 1) * stride])
            assert row[width * 4:] == bytes([0xA5] * 12)
            output.extend(row[:width * 4])
        pixels.append(bytes(output))
    return info, pixels, list(delays)


def compare(encoded, half=False):
    info, frames, delays = decode(encoded, half)
    reference = Image.open(io.BytesIO(encoded)).convert("RGBA")
    if half:
        selected = Image.new("RGBA", ((info.width + 1) // 2, (info.height + 1) // 2))
        selected.putdata([reference.getpixel((x, y)) for y in range(0, info.height, 2) for x in range(0, info.width, 2)])
        reference = selected
    expected = reference.tobytes("raw", "BGRA")
    differences = [abs(a - b) for a, b in zip(frames[0], expected)]
    maximum = max(differences)
    mean = sum(differences) / len(differences)
    assert maximum <= 7 and mean <= 1.3, ("pixel mismatch", maximum, mean)
    assert delays == [0] and info.plays == 1
    return maximum, mean


assert library.mnx_image_provider_abi_version() == 1
length = library.mnx_image_provider_describe(None, 0)
description = ctypes.create_string_buffer(length)
assert library.mnx_image_provider_describe(description, length) == length
metadata = json.loads(description.raw)
assert (metadata["version"], metadata["minHostVersion"], metadata["maxHostVersion"]) == ("1.0.0", "3.0.0", "3.0.999")
assert {".jpg", ".jpeg", ".mjpg", ".mjpeg"}.issubset(metadata["extensions"])

image = Image.new("RGB", (37, 29))
image.putdata([((x * 7 + y * 3) % 256, (x * 2 + y * 11) % 256, (x * 13 + y * 5) % 256)
    for y in range(image.height) for x in range(image.width)])
fixtures = []
for progressive in (False, True):
    for sampling in (0, 1, 2):
        fixtures.append((f"RGB sampling={sampling} progressive={progressive}",
            encode(image, progressive=progressive, subsampling=sampling, optimize=True)))
    fixtures.append((f"grayscale progressive={progressive}", encode(image.convert("L"), progressive=progressive)))
    fixtures.append((f"CMYK progressive={progressive}", encode(image.convert("CMYK"), progressive=progressive)))
    fixtures.append((f"restart progressive={progressive}",
        encode(image, progressive=progressive, restart_marker_blocks=2)))
fixtures.append(("direct RGB", encode(image, keep_rgb=True, subsampling=0)))
fixtures.append(("one pixel", encode(Image.new("RGB", (1, 1), (90, 160, 220)))))
extended = bytearray(fixtures[0][1])
extended[extended.index(b"\xff\xc0") + 1] = 0xC1
fixtures.append(("8-bit extended sequential", bytes(extended)))
# Build YCCK from independently encoded four-channel samples. Pillow's CMYK
# encoder inverts its inputs; the Adobe transform tag selects YCCK on readback.
ycck = Image.new("CMYK", image.size)
ycbcr = image.convert("YCbCr")
ycck.putdata([(255 - y, 255 - cb, 255 - cr, (x * 3) % 100)
    for x, (y, cb, cr) in enumerate(ycbcr.getpixel((column, row))
        for row in range(ycbcr.height) for column in range(ycbcr.width))])
for progressive in (False, True):
    encoded = bytearray(encode(ycck, progressive=progressive))
    adobe = encoded.index(b"Adobe")
    encoded[adobe + 11] = 2
    fixtures.append((f"YCCK progressive={progressive}", bytes(encoded)))

for name, encoded in fixtures:
    try:
        maximum, mean = compare(encoded)
        compare(encoded, half=True)
        print(f"PASS {name}: max difference={maximum}, mean={mean:.3f}")
    except Exception:
        print(f"FAILED {name}")
        raise

red = encode(Image.new("RGB", (19, 11), (240, 25, 40)))
blue = encode(Image.new("RGB", (19, 11), (20, 35, 235)), progressive=True)
body = b"--camera\r\nContent-Type: image/jpeg\r\nContent-Length: " + str(len(red)).encode() + b"\r\n\r\n" + red
body += b"\r\n--camera\r\nContent-Type: image/jpeg\r\n\r\n" + blue + b"\r\n--camera--\r\n"
outer = b'Content-Type: multipart/x-mixed-replace; boundary="camera"\r\n\r\n' + body
for name, encoded in (("concatenated", red + blue), ("whitespace concatenated", red + b"\r\n" + blue),
    ("multipart body", body), ("MIME multipart", outer)):
    info, frames, delays = decode(encoded)
    assert (info.width, info.height, info.frames, info.plays) == (19, 11, 2, 0)
    assert delays == [33, 33]
    assert frames[0][2] > 230 and frames[0][0] < 50
    assert frames[1][0] > 230 and frames[1][2] < 50
    decode(encoded, half=True)
    print(f"PASS {name}: independent red/blue frames, timing and half-size")

for invalid in (b"not jpeg", b"RIFF\x00\x00\x00\x00AVI ", red[:-2], red + b"trailer",
    red + encode(Image.new("RGB", (2, 2))), red * 1025,
    body.replace(b"Content-Length: " + str(len(red)).encode(), b"Content-Length: 1"),
    body.replace(b"image/jpeg", b"image/png", 1), body[:-14],
    outer.replace(b'boundary="camera"', b'boundary="wrong"'),
    b"\xff\xd8\xff\xe0\xff\xff\x00\xff\xd9"):
    inspect(invalid, expected=1)

# Dimension bombs are rejected during inspection, before any coefficient allocation.
oversized = bytearray(red)
sof = oversized.index(b"\xff\xc0")
oversized[sof + 5:sof + 9] = b"\x40\x00\x40\x00"
inspect(bytes(oversized), expected=1)

# Structurally complete but corrupt entropy must fail decoding rather than escape the ABI.
corrupt = bytearray(red)
sos = corrupt.index(b"\xff\xda")
scan = sos + 2 + int.from_bytes(corrupt[sos + 2:sos + 4], "big")
corrupt[scan:-2] = bytes([0] * (len(corrupt) - scan - 2))
decode(bytes(corrupt), expected=4)

info = inspect(red)
buffer = (ctypes.c_ubyte * (info.width * info.height * 4))()
pointers = (ctypes.c_void_p * 1)(ctypes.addressof(buffer))
delays = (ctypes.c_int32 * 1)()
assert library.mnx_image_provider_decode(red, len(red), pointers, len(buffer) - 1,
    info.width, info.height, info.width * 4, 1, delays) == 3
assert library.mnx_image_provider_decode(red, len(red), pointers, len(buffer),
    info.width - 1, info.height, info.width * 4, 1, delays) == 3
assert library.mnx_image_provider_decode(red, len(red), None, len(buffer),
    info.width, info.height, info.width * 4, 1, delays) == 3
print("PASS malformed streams, size/frame limits, corrupt entropy and invalid destinations")
print(f"PASS native ABI: {len(fixtures)} JPEG variants, 4 MJPEG framings; no desktop or subprocess decoder")
