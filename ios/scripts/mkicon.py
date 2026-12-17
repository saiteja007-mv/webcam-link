#!/usr/bin/env python3
"""Stdlib-only opaque PNG app icon (RGB, no alpha): a camera-lens glyph on a dark gradient.
usage: mkicon.py out.png [size]   (draws at 1024 and box-downsamples, so small sizes stay smooth)"""
import struct, sys, zlib

out = sys.argv[1]
size = int(sys.argv[2]) if len(sys.argv) > 2 else 1024
N = 1024
cx = cy = N / 2

def pixel(x, y):
    t = y / N
    r, g, b = int(20 + 18 * t), int(24 + 22 * t), int(34 + 30 * t)   # dark slate gradient
    d = ((x - cx) ** 2 + (y - cy) ** 2) ** 0.5
    if 300 <= d <= 360: return (235, 238, 245)                      # lens barrel
    if 250 <= d < 300: return (40, 44, 58)
    if d < 250:                                                      # glass
        k = 1 - d / 250
        r, g, b = int(30 + 40 * k), int(60 + 90 * k), int(110 + 120 * k)
        if ((x - (cx - 80)) ** 2 + (y - (cy - 80)) ** 2) ** 0.5 < 55: return (230, 240, 255)  # glint
    return (r, g, b)

s = N / size
k = 1 if size >= N else 4          # k*k samples per output pixel
rows = []
for y in range(size):
    row = bytearray([0])
    for x in range(size):
        acc = [0, 0, 0]
        for j in range(k):
            for i in range(k):
                p = pixel((x + (i + 0.5) / k) * s, (y + (j + 0.5) / k) * s)
                acc[0] += p[0]; acc[1] += p[1]; acc[2] += p[2]
        row += bytes(c // (k * k) for c in acc)
    rows.append(bytes(row))

def chunk(tag, data):
    c = struct.pack(">I", len(data)) + tag + data
    return c + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 2, 0, 0, 0)) \
      + chunk(b"IDAT", zlib.compress(b"".join(rows), 9)) + chunk(b"IEND", b"")
open(out, "wb").write(png)
print(out, len(png), "bytes")
