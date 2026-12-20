#!/usr/bin/env python3
"""Compare two PNG files pixel by pixel without third-party packages.

Usage: python tools/perf/pngdiff.py a.png b.png

Prints the image size, the number of differing pixels and the largest per-channel difference.
Exit code 0 when the images are identical, 1 when they differ, 2 on a size/format mismatch or an unreadable file.
Supports non-interlaced 8-bit grey, grey+alpha, RGB and RGBA PNGs (what Godot's Image.SavePng writes).
"""
import struct
import sys
import zlib


def read_png(path):
    data = open(path, "rb").read()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    pos, idat, hdr = 8, [], None
    while pos < len(data):
        n, kind = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + n]
        pos += 12 + n
        if kind == b"IHDR":
            hdr = struct.unpack(">IIBBBBB", body)
        elif kind == b"IDAT":
            idat.append(body)
        elif kind == b"IEND":
            break
    w, h, depth, ctype, _, _, interlace = hdr
    channels = {0: 1, 2: 3, 4: 2, 6: 4}.get(ctype)
    if depth != 8 or channels is None or interlace:
        raise ValueError(f"{path}: unsupported PNG (depth {depth}, colour type {ctype}, interlace {interlace})")
    raw = zlib.decompress(b"".join(idat))
    stride = w * channels
    rows, prev = [], bytearray(stride)
    p = 0
    for _ in range(h):
        f = raw[p]
        line = bytearray(raw[p + 1:p + 1 + stride])
        p += 1 + stride
        for i in range(stride):
            a = line[i - channels] if i >= channels else 0
            b = prev[i]
            c = prev[i - channels] if i >= channels else 0
            if f == 1:
                line[i] = (line[i] + a) & 255
            elif f == 2:
                line[i] = (line[i] + b) & 255
            elif f == 3:
                line[i] = (line[i] + ((a + b) >> 1)) & 255
            elif f == 4:
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                pr = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 255
        rows.append(line)
        prev = line
    return w, h, channels, rows


def main():
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    try:
        wa, ha, ca, ra = read_png(sys.argv[1])
        wb, hb, cb, rb = read_png(sys.argv[2])
    except (OSError, ValueError, zlib.error) as e:
        print(e)
        return 2
    if (wa, ha, ca) != (wb, hb, cb):
        print(f"size/format differ: {wa}x{ha}x{ca} vs {wb}x{hb}x{cb}")
        return 2
    diff = mx = 0
    for la, lb in zip(ra, rb):
        if la == lb:
            continue
        for x in range(wa):
            pa, pb = la[x * ca:(x + 1) * ca], lb[x * ca:(x + 1) * ca]
            if pa != pb:
                diff += 1
                mx = max(mx, max(abs(u - v) for u, v in zip(pa, pb)))
    print(f"{wa}x{ha}: {diff} differing pixels, max channel diff {mx}")
    return 0 if diff == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
