"""High level load/save of a VR3B archive as a decoded value tree."""

from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from .archive import Bundle, Chunk, RawArchive, read_archive, write_archive
from .codec import CodecError, Decoder, Encoder
from .typemodel import TypeModel


@dataclass
class Document:
    model: TypeModel
    root: Any
    root_type: int  # NameIndex of the main chunk's root type
    bundles: list[Bundle]
    raw: RawArchive
    extra_chunks: dict[str, Any] = field(default_factory=dict)

    @property
    def root_schema(self) -> int:
        return schema_for_name(self.model, self.root_type)

    @property
    def root_type_name(self) -> str:
        return self.model.display_name(self.root_type)

    def encode(self) -> bytes:
        main = Encoder(self.model).write_root(self.root_schema, self.root)
        chunks = []
        for c in self.raw.chunks:
            data = c.data
            if c.name in self.extra_chunks:
                data = Encoder(self.model).write_root(schema_for_name(self.model, c.root_type), self.extra_chunks[c.name])
            chunks.append(Chunk(c.name, data, c.root_type, c.compression, c.delta_encoded))
        arc = RawArchive(
            version=self.raw.version, bundles=self.bundles, type_table=self.model.serialize(),
            main=Chunk("[Main]", main, self.root_type, self.raw.main.compression, self.raw.main.delta_encoded),
            chunks=chunks, bundle_compression=self.raw.bundle_compression,
            type_compression=self.raw.type_compression, chunk_table_compression=self.raw.chunk_table_compression,
        )
        return write_archive(arc)

    def save(self, path: str | Path) -> None:
        Path(path).write_bytes(self.encode())


def schema_for_name(model: TypeModel, name_index: int) -> int:
    for s in model.schemas:
        if s.name == name_index:
            return s.index
    want = model.display_name(name_index)
    idx = model.find_schema(want)
    if idx is None:
        raise KeyError(f"no schema for root type {want}")
    return idx


def _read(model: TypeModel, data: bytes, root_type: int, delta_encoded: bool = False) -> Any:
    schema = schema_for_name(model, root_type)
    try:
        return Decoder(model, data, delta_encoded, track_path=False).read_root(schema)
    except CodecError:
        # decode again tracking member paths, only to say where it failed
        Decoder(model, data, delta_encoded, track_path=True).read_root(schema)
        raise


def decode(data: bytes, decode_chunks: bool = True) -> Document:
    raw = read_archive(data)
    model = TypeModel.parse(raw.type_table)
    root = _read(model, raw.main.data, raw.main.root_type, raw.main.delta_encoded)
    extra = {}
    if decode_chunks:
        for c in raw.chunks:
            if not c.delta_encoded:
                extra[c.name] = _read(model, c.data, c.root_type)
    return Document(model, root, raw.main.root_type, list(raw.bundles), raw, extra)


def load(path: str | Path) -> Document:
    return decode(Path(path).read_bytes())
