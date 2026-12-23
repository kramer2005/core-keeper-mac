#!/usr/bin/env python3
"""Read the icon and version strings embedded in the Windows executable of your copy of the game.

    python3 -I exe_resources.py icon <game.exe> <out.png>   largest icon image
    python3 -I exe_resources.py info <game.exe>             version strings as KEY<tab>VALUE

Standard library only: walks the PE resource tree, so the app gets the game's own icon and copyright line without
anything from the game being stored in this repository.
"""
import struct
import sys
import zlib

RT_ICON, RT_GROUP_ICON, RT_VERSION = 3, 14, 16


def resources(path):
    """{type id: {name id: bytes}} for the numbered resources of a PE file (first language of each)."""
    data = open(path, "rb").read()
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe:pe + 4] != b"PE\0\0":
        sys.exit("%s is not a Windows executable" % path)
    sections, opt_size = struct.unpack_from("<H", data, pe + 6)[0], struct.unpack_from("<H", data, pe + 20)[0]
    table = pe + 24 + opt_size
    spans = []
    for i in range(sections):
        vsize, vaddr, rsize, raw = struct.unpack_from("<IIII", data, table + 40 * i + 8)
        spans.append((data[table + 40 * i:table + 40 * i + 8].rstrip(b"\0"), vaddr, max(vsize, rsize), raw))
    rsrc = next((s for s in spans if s[0] == b".rsrc"), None)
    if rsrc is None:
        sys.exit("%s has no resources" % path)
    base = rsrc[3]

    def offset(rva):
        for _, vaddr, size, raw in spans:
            if vaddr <= rva < vaddr + size:
                return raw + rva - vaddr
        sys.exit("bad resource address in %s" % path)

    def entries(off):
        named, ids = struct.unpack_from("<HH", data, base + off + 12)
        for i in range(named + ids):
            yield struct.unpack_from("<II", data, base + off + 16 + 8 * i)

    out = {}
    for rtype, sub in entries(0):
        if rtype & 0x80000000 or not sub & 0x80000000:
            continue
        for name, langs in entries(sub & 0x7FFFFFFF):
            _, leaf = next(entries(langs & 0x7FFFFFFF))
            rva, size = struct.unpack_from("<II", data, base + leaf)
            out.setdefault(rtype, {})[name & 0x7FFFFFFF] = data[offset(rva):offset(rva) + size]
    return out


def png_from_dib(dib):
    """A 32-bit icon bitmap (bottom-up BGRA) as PNG bytes."""
    header, width, height, _, bits = struct.unpack_from("<IiiHH", dib, 0)
    height //= 2  # the stored height covers the colour image and the mask
    if bits != 32:
        sys.exit("only 32-bit icons are supported, this one is %d-bit" % bits)
    rows = []
    for y in range(height - 1, -1, -1):
        row = bytearray(dib[header + y * width * 4: header + (y + 1) * width * 4])
        row[0::4], row[2::4] = row[2::4], row[0::4]
        rows.append(b"\0" + bytes(row))

    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(b"".join(rows), 9)) + chunk(b"IEND", b""))


def icon(path, out):
    res = resources(path)
    group = res[RT_GROUP_ICON][min(res[RT_GROUP_ICON])]  # Windows shows the first group as the program's icon
    best = None
    for i in range(struct.unpack_from("<H", group, 4)[0]):
        width, _, _, _, _, bits, _, ident = struct.unpack_from("<BBBBHHIH", group, 6 + 14 * i)
        key = (width or 256, bits)
        if best is None or key > best[0]:
            best = (key, ident)
    image = res[RT_ICON][best[1]]
    with open(out, "wb") as f:
        f.write(image if image.startswith(b"\x89PNG") else png_from_dib(image))
    print(best[0][0])


def info(path):
    blob = resources(path).get(RT_VERSION, {})
    if not blob:
        return
    text = next(iter(blob.values()))
    for key in ("CompanyName", "ProductName", "LegalCopyright", "FileVersion", "ProductVersion"):
        needle = (key + "\0").encode("utf-16-le")
        at = text.find(needle)
        if at < 0:
            continue
        at += len(needle)
        while text[at:at + 2] == b"\0\0":  # padding to the next 4-byte boundary
            at += 2
        end = at
        while end + 1 < len(text) and text[end:end + 2] != b"\0\0":
            end += 2
        print("%s\t%s" % (key, text[at:end].decode("utf-16-le", "replace").strip()))


if __name__ == "__main__":
    if len(sys.argv) == 4 and sys.argv[1] == "icon":
        icon(sys.argv[2], sys.argv[3])
    elif len(sys.argv) == 3 and sys.argv[1] == "info":
        info(sys.argv[2])
    else:
        sys.exit(__doc__)
