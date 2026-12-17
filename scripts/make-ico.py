#!/usr/bin/env python3
"""Значок Windows (src/EliteRec.App/Assets/eliterec.ico) из PNG комплекта docs/brand: один .ico со всеми размерами."""
import pathlib, struct

root = pathlib.Path(__file__).resolve().parent.parent
sizes = [16, 32, 48, 64, 128, 256]
images = [(root / "docs" / "brand" / f"eliterec-{size}.png").read_bytes() for size in sizes]
offset = 6 + 16 * len(sizes)
entries = b""
for size, image in zip(sizes, images):
    # 0 в поле размера означает 256; кадры — PNG как есть (Windows Vista и новее)
    entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(image), offset)
    offset += len(image)
(root / "src" / "EliteRec.App" / "Assets" / "eliterec.ico").write_bytes(struct.pack("<HHH", 0, 1, len(sizes)) + entries + b"".join(images))
