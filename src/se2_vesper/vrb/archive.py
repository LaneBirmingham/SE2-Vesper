"""VRage3 binary archive container ("VR3B", *.vrb).

Layout (little endian), reverse engineered from
``Keen.VRage.Library.Serialization.Binary.Archive`` (VRage.Library.dll):

    ArchiveHeader (192 bytes)
      0   u32   magic        "VR3B"
      4   u32   version      1
      8   u64   checksum     xxh64(header with checksum zeroed, seed=magic)
      16  Entry bundle table
      52  Entry type table
      88  Entry chunk table  (offset 0 when absent)
      124 i32   bundle count
      128 i32   chunk count
      132 ChunkEntry main chunk
      172 ...   zero padding

    Entry (36 bytes):      i64 offset, u64 checksum, i64 size, i64 uncompressed, u8 compression, 3 pad
    ChunkEntry (40 bytes): Entry fields (33 bytes) + u8 delta_encoded + 2 pad + i32 root type NameIndex

Entry checksums are xxh64 of the on-disk (possibly compressed) bytes, seeded with
the magic. Compression: 0 = none, 1 = zlib, 2 = brotli.
"""

from __future__ import annotations

import struct
import zlib
from dataclasses import dataclass, field

import brotli
import xxhash

MAGIC = b"VR3B"
SEED = struct.unpack("<I", MAGIC)[0]
HEADER_SIZE = 192

COMPRESSION_NONE = 0
COMPRESSION_ZLIB = 1
COMPRESSION_BROTLI = 2

_ENTRY = struct.Struct("<qQqqB3x")
_CHUNK_ENTRY = struct.Struct("<qQqqBB2xi")


class ArchiveError(Exception):
    pass


def checksum(data: bytes) -> int:
    return xxhash.xxh64_intdigest(data, SEED)


def decompress(data: bytes, kind: int) -> bytes:
    if kind == COMPRESSION_NONE:
        return bytes(data)
    if kind == COMPRESSION_ZLIB:
        return zlib.decompress(data)
    if kind == COMPRESSION_BROTLI:
        return brotli.decompress(data)
    raise ArchiveError(f"unknown compression type {kind}")


def compress(data: bytes, kind: int) -> bytes:
    if kind == COMPRESSION_NONE:
        return bytes(data)
    if kind == COMPRESSION_ZLIB:
        return zlib.compress(data, 6)
    if kind == COMPRESSION_BROTLI:
        return brotli.compress(data, quality=9)
    raise ArchiveError(f"unknown compression type {kind}")


@dataclass
class Entry:
    offset: int = 0
    checksum: int = 0
    size: int = 0
    uncompressed_size: int = 0
    compression: int = COMPRESSION_NONE

    @classmethod
    def unpack(cls, buf: bytes, pos: int) -> "Entry":
        return cls(*_ENTRY.unpack_from(buf, pos))

    def pack(self) -> bytes:
        return _ENTRY.pack(self.offset, self.checksum, self.size, self.uncompressed_size, self.compression)


@dataclass
class ChunkEntry(Entry):
    delta_encoded: bool = False
    root_type: int = 0  # NameIndex into the type model

    @classmethod
    def unpack(cls, buf: bytes, pos: int) -> "ChunkEntry":
        off, ck, size, usize, comp, delta, root = _CHUNK_ENTRY.unpack_from(buf, pos)
        return cls(off, ck, size, usize, comp, bool(delta), root)

    def pack(self) -> bytes:
        return _CHUNK_ENTRY.pack(
            self.offset, self.checksum, self.size, self.uncompressed_size, self.compression,
            int(self.delta_encoded), self.root_type,
        )


@dataclass
class Bundle:
    """An assembly ("bundle") the archive's types come from, with its version."""

    name: str
    version: tuple[int, int, int, int]


@dataclass
class Chunk:
    name: str
    data: bytes  # uncompressed payload
    root_type: int
    compression: int = COMPRESSION_BROTLI
    delta_encoded: bool = False


@dataclass
class RawArchive:
    """Decompressed sections of a VR3B archive (no value decoding)."""

    version: int
    bundles: list[Bundle]
    type_table: bytes
    main: Chunk
    chunks: list[Chunk] = field(default_factory=list)
    bundle_compression: int = COMPRESSION_BROTLI
    type_compression: int = COMPRESSION_BROTLI
    chunk_table_compression: int = COMPRESSION_BROTLI


def _read_utf16(buf: bytes, pos: int) -> tuple[str, int]:
    (n,) = struct.unpack_from("<i", buf, pos)
    pos += 4
    return buf[pos:pos + n].decode("utf-16-le"), pos + n


def _write_utf16(s: str) -> bytes:
    b = s.encode("utf-16-le")
    return struct.pack("<i", len(b)) + b


def is_archive(data: bytes) -> bool:
    return len(data) >= HEADER_SIZE and data[:4] == MAGIC


def read_archive(data: bytes, verify: bool = True) -> RawArchive:
    if len(data) < HEADER_SIZE:
        raise ArchiveError("file too small for a VR3B header")
    if data[:4] == b"B3RV":
        raise ArchiveError("big endian archives are not supported")
    if data[:4] != MAGIC:
        raise ArchiveError("not a VR3B archive (bad magic)")
    version, hdr_ck = struct.unpack_from("<IQ", data, 4)
    if version > 1:
        raise ArchiveError(f"unsupported archive version {version}")
    if verify:
        hdr = bytearray(data[:HEADER_SIZE])
        hdr[8:16] = bytes(8)
        if checksum(bytes(hdr)) != hdr_ck:
            raise ArchiveError("header checksum mismatch")
    bundle_e = Entry.unpack(data, 16)
    type_e = Entry.unpack(data, 52)
    chunk_e = Entry.unpack(data, 88)
    bundle_count, chunk_count = struct.unpack_from("<ii", data, 124)
    main_e = ChunkEntry.unpack(data, 132)

    def section(e: Entry, name: str) -> bytes:
        if e.uncompressed_size == 0:
            return b""
        raw = data[e.offset:e.offset + e.size]
        if len(raw) != e.size:
            raise ArchiveError(f"{name}: truncated")
        if verify and checksum(raw) != e.checksum:
            raise ArchiveError(f"{name}: checksum mismatch")
        out = decompress(raw, e.compression)
        if len(out) != e.uncompressed_size:
            raise ArchiveError(f"{name}: size mismatch ({len(out)} != {e.uncompressed_size})")
        return out

    bundles = []
    btab = section(bundle_e, "[Bundle Table]")
    pos = 0
    for _ in range(bundle_count):
        name, pos = _read_utf16(btab, pos)
        ver = struct.unpack_from("<4i", btab, pos)
        pos += 16
        bundles.append(Bundle(name, tuple(ver)))

    chunks = []
    if chunk_e.offset > 0:
        ctab = section(chunk_e, "[Chunk Table]")
        pos = 0
        for _ in range(chunk_count):
            ce = ChunkEntry.unpack(ctab, pos)
            pos += _CHUNK_ENTRY.size
            name, pos = _read_utf16(ctab, pos)
            chunks.append(Chunk(name, section(ce, name), ce.root_type, ce.compression, ce.delta_encoded))

    return RawArchive(
        version=version,
        bundles=bundles,
        type_table=section(type_e, "[Type Table]"),
        main=Chunk("[Main]", section(main_e, "[Main]"), main_e.root_type, main_e.compression, main_e.delta_encoded),
        chunks=chunks,
        bundle_compression=bundle_e.compression,
        type_compression=type_e.compression,
        chunk_table_compression=chunk_e.compression,
    )


def write_archive(arc: RawArchive) -> bytes:
    """Serialize sections in the same order the game does: main, bundles, types, [chunks...], chunk table."""
    out = bytearray(HEADER_SIZE)

    def put(payload: bytes, kind: int, cls=Entry, **extra) -> Entry:
        disk = compress(payload, kind) if payload else b""
        e = cls(offset=len(out) if payload else 0, checksum=checksum(disk) if payload else 0,
                size=len(disk), uncompressed_size=len(payload), compression=kind if payload else 0, **extra)
        out.extend(disk)
        return e

    main_e = put(arc.main.data, arc.main.compression, ChunkEntry,
                 delta_encoded=arc.main.delta_encoded, root_type=arc.main.root_type)
    btab = b"".join(_write_utf16(b.name) + struct.pack("<4i", *b.version) for b in arc.bundles)
    bundle_e = put(btab, arc.bundle_compression)
    type_e = put(arc.type_table, arc.type_compression)
    chunk_e = Entry()
    if arc.chunks:
        ctab = bytearray()
        for c in arc.chunks:
            ce = put(c.data, c.compression, ChunkEntry, delta_encoded=c.delta_encoded, root_type=c.root_type)
            ctab += ce.pack() + _write_utf16(c.name)
        chunk_e = put(bytes(ctab), arc.chunk_table_compression)

    hdr = bytearray(HEADER_SIZE)
    struct.pack_into("<IIQ", hdr, 0, SEED, arc.version, 0)
    hdr[16:52] = bundle_e.pack()
    hdr[52:88] = type_e.pack()
    hdr[88:124] = chunk_e.pack()
    struct.pack_into("<ii", hdr, 124, len(arc.bundles), len(arc.chunks))
    hdr[132:172] = main_e.pack()
    struct.pack_into("<Q", hdr, 8, checksum(bytes(hdr)))
    out[:HEADER_SIZE] = hdr
    return bytes(out)
