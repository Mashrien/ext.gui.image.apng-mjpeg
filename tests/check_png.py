#!/usr/bin/env python3
"""Generated fixtures exercise the actual NativeAOT exports, without a desktop."""
import ctypes
import json
import pathlib
import struct
import sys
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[1]
PLUGIN = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT.parent / 'MNX_Builds/ext.gui.image.apng-mjpeg/linux-x64/ext.gui.image.apng-mjpeg.mnxp'
SIGNATURE = b'\x89PNG\r\n\x1a\n'


def chunk(kind, payload=b''):
    return struct.pack('>I', len(payload)) + kind + payload + struct.pack('>I', zlib.crc32(kind + payload))


def ihdr(width, height, depth=8, color=6, interlace=0):
    return chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, depth, color, 0, 0, interlace))


def png(width, height, raw, depth=8, color=6, extra=b'', interlace=0, compressed=None):
    return SIGNATURE + ihdr(width, height, depth, color, interlace) + extra + chunk(b'IDAT', zlib.compress(raw) if compressed is None else compressed) + chunk(b'IEND')


def bgra(red, green, blue, alpha=255):
    return bytes(((blue * alpha + 127) // 255, (green * alpha + 127) // 255, (red * alpha + 127) // 255, alpha))


class Info(ctypes.Structure):
    _fields_ = [('width', ctypes.c_int), ('height', ctypes.c_int), ('frames', ctypes.c_int), ('plays', ctypes.c_int)]


library = ctypes.CDLL(str(PLUGIN.resolve()))
library.mnx_image_provider_abi_version.restype = ctypes.c_uint
library.mnx_image_provider_describe.argtypes = [ctypes.c_void_p, ctypes.c_int]
library.mnx_image_provider_inspect.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.POINTER(Info)]
library.mnx_image_provider_decode.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.POINTER(ctypes.c_void_p), ctypes.c_longlong,
                                             ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.POINTER(ctypes.c_int)]


def inspect(data, status=0):
    info = Info()
    result = library.mnx_image_provider_inspect(data, len(data), ctypes.byref(info))
    assert result == status, ('inspect', result, status)
    return info


def decode(data, expected=None, status=0, half=False):
    info = inspect(data)
    width, height = ((info.width + 1) // 2, (info.height + 1) // 2) if half else (info.width, info.height)
    stride = width * 4 + 7
    capacity = stride * height
    arrays = [(ctypes.c_ubyte * (capacity + 32))(*([0xa5] * (capacity + 32))) for _ in range(info.frames)]
    pointers = (ctypes.c_void_p * info.frames)(*(ctypes.addressof(array) for array in arrays))
    delays = (ctypes.c_int * info.frames)(*([-1] * info.frames))
    result = library.mnx_image_provider_decode(data, len(data), pointers, capacity, width, height, stride, info.frames, delays)
    assert result == status, ('decode', result, status)
    pixels = []
    for array in arrays:
        assert bytes(array[capacity:]) == b'\xa5' * 32, 'output guard overwritten'
        for row in range(height):
            assert bytes(array[row * stride + width * 4:(row + 1) * stride]) == b'\xa5' * 7, 'stride padding overwritten'
        pixels.append(b''.join(bytes(array[row * stride:row * stride + width * 4]) for row in range(height)))
    if expected is not None:
        assert pixels == expected, (pixels, expected)
    return list(delays)


def control(sequence, width, height, x=0, y=0, numerator=1, denominator=10, disposal=0, blend=0):
    return chunk(b'fcTL', struct.pack('>IIIIIHHBB', sequence, width, height, x, y, numerator, denominator, disposal, blend))


def animated(frames, width=2, height=1, plays=3, poster=None):
    data = SIGNATURE + ihdr(width, height) + chunk(b'acTL', struct.pack('>II', len(frames), plays))
    if poster is not None:
        data += chunk(b'IDAT', zlib.compress(poster))
    sequence = 0
    for index, (raw, settings) in enumerate(frames):
        data += control(sequence, **settings)
        sequence += 1
        compressed = zlib.compress(raw)
        if index == 0 and poster is None:
            # Exercise arbitrary IDAT boundaries, including a split zlib trailer.
            data += chunk(b'IDAT', compressed[:3]) + chunk(b'IDAT', compressed[3:-2]) + chunk(b'IDAT', compressed[-2:])
        else:
            for part in (compressed[:2], compressed[2:]):
                data += chunk(b'fdAT', struct.pack('>I', sequence) + part)
                sequence += 1
    return data + chunk(b'IEND')


def packed(samples, depth):
    if depth == 16:
        return b''.join(struct.pack('>H', value) for value in samples)
    if depth == 8:
        return bytes(samples)
    output = bytearray((len(samples) * depth + 7) // 8)
    for index, value in enumerate(samples):
        bit = index * depth
        output[bit // 8] |= value << (8 - depth - bit % 8)
    return bytes(output)


def check_samples():
    count = 0
    for color, depths in ((0, (1, 2, 4, 8, 16)), (2, (8, 16)), (3, (1, 2, 4, 8)), (4, (8, 16)), (6, (8, 16))):
        for depth in depths:
            maximum = (1 << depth) - 1
            middle = maximum // 2
            scale = lambda value: (value * 255 + maximum // 2) // maximum
            extra = b''
            if color == 0:
                samples = [0, middle, maximum]
                extra = chunk(b'tRNS', struct.pack('>H', middle))
                expected = bgra(0, 0, 0) + bgra(scale(middle), scale(middle), scale(middle), 0) + bgra(255, 255, 255)
                if depth == 1:
                    expected = bgra(0, 0, 0, 0) * 2 + bgra(255, 255, 255)
            elif color == 2:
                samples = [maximum, middle, 0, 0, maximum, middle, middle, 0, maximum]
                extra = chunk(b'tRNS', struct.pack('>HHH', 0, maximum, middle))
                expected = bgra(255, scale(middle), 0) + bgra(0, 255, scale(middle), 0) + bgra(scale(middle), 0, 255)
            elif color == 3:
                samples = [0, 1, 0]
                extra = chunk(b'PLTE', bytes((255, 0, 0, 0, 255, 0))) + chunk(b'tRNS', bytes((255, 127)))
                expected = bgra(255, 0, 0) + bgra(0, 255, 0, 127) + bgra(255, 0, 0)
            elif color == 4:
                samples = [0, maximum, middle, middle, maximum, 0]
                expected = bgra(0, 0, 0) + bgra(scale(middle), scale(middle), scale(middle), scale(middle)) + bgra(255, 255, 255, 0)
            else:
                samples = [maximum, 0, middle, maximum, 0, maximum, middle, middle, maximum, maximum, maximum, 0]
                expected = bgra(255, 0, scale(middle)) + bgra(0, 255, scale(middle), scale(middle)) + bgra(255, 255, 255, 0)
            decode(png(3, 1, b'\0' + packed(samples, depth), depth, color, extra), [expected])
            count += 1
    return count


def check_filters():
    previous = bytes((index * 11 + 7) % 256 for index in range(12))
    current = bytes((index * 29 + 9) % 256 for index in range(12))
    expected = b''.join(bgra(*row[index:index+3]) for row in (previous, current) for index in range(0, 12, 3))
    for filter_type in range(5):
        filtered = bytearray()
        for index, value in enumerate(current):
            left = current[index - 3] if index >= 3 else 0
            above = previous[index]
            corner = previous[index - 3] if index >= 3 else 0
            prediction = left + above - corner
            choices = [left, above, corner]
            paeth = min(choices, key=lambda sample: abs(prediction - sample))
            prediction = (0, left, above, (left + above) // 2, paeth)[filter_type]
            filtered.append((value - prediction) & 255)
        decode(png(4, 2, b'\0' + previous + bytes((filter_type,)) + filtered, color=2), [expected])


def check_adam7():
    width, height = 9, 7
    pixels = [[((x * 31) & 255, (y * 47) & 255, (x * y * 19) & 255, (x * 13 + y * 17) & 255) for x in range(width)] for y in range(height)]
    raw = bytearray()
    for start_x, start_y, step_x, step_y in ((0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)):
        for y in range(start_y, height, step_y):
            if start_x < width:
                raw.append(0)
                for x in range(start_x, width, step_x):
                    raw.extend(pixels[y][x])
    expected = b''.join(bgra(*pixel) for row in pixels for pixel in row)
    decode(png(width, height, raw, interlace=1), [expected])
    # A tiny packed/interlaced image has six empty passes.
    decode(png(1, 1, b'\0\x80', depth=1, color=0, interlace=1), [bgra(255, 255, 255)])


def check_animation():
    red = bytes((255, 0, 0, 255))
    green = bytes((0, 255, 0, 255))
    half_blue = bytes((0, 0, 255, 128))
    clear = bytes(4)
    animation = animated([
        (b'\0' + red * 2, dict(width=2, height=1, numerator=3, denominator=0)),
        (b'\0' + half_blue, dict(width=1, height=1, disposal=2, blend=1)),
        (b'\0' + green, dict(width=1, height=1, x=1, disposal=1, numerator=0)),
        (b'\0' + clear, dict(width=1, height=1)),
    ])
    info = inspect(animation)
    assert (info.frames, info.plays) == (4, 3)
    delays = decode(animation, [bgra(255, 0, 0) * 2, bytes((128, 0, 127, 255)) + bgra(255, 0, 0),
                                bgra(255, 0, 0) + bgra(0, 255, 0), clear * 2])
    assert delays == [30, 100, 0, 100], delays
    poster = animated([(b'\0' + green, dict(width=1, height=1, x=1, disposal=2)),
                       (b'\0' + half_blue, dict(width=1, height=1, blend=1))], poster=b'\0' + red * 2, plays=0)
    assert inspect(poster).plays == 0
    decode(poster, [clear + bgra(0, 255, 0), bgra(0, 0, 255, 128) + clear])
    half = png(3, 1, b'\0' + red + green + half_blue)
    decode(half, [bytes((0, 128, 128, 255)) + bgra(0, 0, 255, 128)], half=True)
    return animation


def check_rejections(animation):
    valid = png(1, 1, b'\0\xff\0\0\xff')
    broken_crc = bytearray(valid)
    broken_crc[29] ^= 1
    for malformed in (bytes(broken_crc), valid[:-1], valid + b'x', SIGNATURE + ihdr(16385, 1) + chunk(b'IEND'),
                      SIGNATURE + ihdr(8192, 8192) + chunk(b'IEND'),
                      SIGNATURE + ihdr(1, 1) + chunk(b'ABCD') + chunk(b'IDAT', zlib.compress(b'\0' * 5)) + chunk(b'IEND'),
                      SIGNATURE + ihdr(1, 1) + chunk(b'acTL', struct.pack('>II', 1025, 1)) + chunk(b'IEND'),
                      SIGNATURE + ihdr(4096, 4096) + chunk(b'acTL', struct.pack('>II', 9, 1)) + chunk(b'IEND')):
        inspect(malformed, 1)
    # Correct CRCs cannot conceal duplicate/out-of-order APNG sequence numbers.
    position = animation.index(b'fcTL', 8)
    length = struct.unpack_from('>I', animation, position - 4)[0]
    payload = bytearray(animation[position+4:position+4+length])
    payload[3] = 1
    malformed = animation[:position-4] + chunk(b'fcTL', payload) + animation[position+length+8:]
    inspect(malformed, 1)
    for raw in (b'\5\xff\0\0\xff', b'\0\xff\0\0', b'\0\xff\0\0\xffEXCESS'):
        decode(png(1, 1, raw), status=4)
    compressed = zlib.compress(b'\0\xff\0\0\xff')
    decode(png(1, 1, b'', compressed=compressed[:-2]), status=4)
    decode(png(1, 1, b'', compressed=compressed[:-1] + bytes((compressed[-1] ^ 1,))), status=4)
    decode(png(1, 1, b'\0\x01', color=3, extra=chunk(b'PLTE', b'\0\0\0')), status=4)
    buffer = (ctypes.c_ubyte * 4)(*([0xa5] * 4))
    pointers = (ctypes.c_void_p * 1)(ctypes.addressof(buffer))
    delay = (ctypes.c_int * 1)(-1)
    for capacity, width, height, stride, frames in ((3, 1, 1, 4, 1), (4, 2, 1, 4, 1), (4, 1, 1, -1, 1), (4, 1, 1, 4, 0)):
        assert library.mnx_image_provider_decode(valid, len(valid), pointers, capacity, width, height, stride, frames, delay) == 3
        assert bytes(buffer) == b'\xa5' * 4
    assert library.mnx_image_provider_decode(valid, len(valid), None, 4, 1, 1, 4, 1, delay) == 3
    assert library.mnx_image_provider_decode(valid, len(valid), pointers, 4, 1, 1, 4, 1, None) == 3
    assert library.mnx_image_provider_inspect(None, 0, ctypes.byref(Info())) == 1
    assert library.mnx_image_provider_inspect(valid, len(valid), None) == 3


assert library.mnx_image_provider_abi_version() == 1
length = library.mnx_image_provider_describe(None, 0)
assert 0 < length <= 16384
buffer = ctypes.create_string_buffer(length)
assert library.mnx_image_provider_describe(buffer, length) == length
description = json.loads(buffer.raw)
assert description == {'id': 'apng-mjpeg', 'name': 'PNG / APNG / JPEG / Motion-JPEG', 'version': '1.0.0', 'minHostVersion': '3.0.0',
                       'maxHostVersion': '3.0.999', 'extensions': ['.png', '.apng', '.jpg', '.jpeg', '.jpe', '.jfif', '.mjpg', '.mjpeg']}
small = ctypes.create_string_buffer(b'unchanged')
assert library.mnx_image_provider_describe(small, 1) == length and small.value == b'unchanged'
combinations = check_samples()
check_filters()
check_adam7()
animation = check_animation()
check_rejections(animation)
print(f'PASS: native ABI/descriptor, {combinations} PNG color/depth combinations, 5 filters, Adam7, APNG blend/disposal/poster/timing/repeats, half size, padded buffers, malformed and bounded inputs')
