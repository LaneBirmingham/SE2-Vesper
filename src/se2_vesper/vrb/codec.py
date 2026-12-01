"""Decode / encode VR3B chunk payloads into plain Python values using the archive's own type model.

This is a port of ``ReflectionBinaryParser`` (VRage.Library) plus the symmetric writer. It needs no game
assemblies: every composite's member names, flags and schemas come from the archive's type table.

Value representation:

* composite      -> :class:`Obj` (a ``dict`` of member name -> value, ``.type`` = schema index,
                    ``.object_id`` for shared references). Absent optional members are missing keys.
* list / set     -> ``list`` (or :class:`Lst` when it carries a shared-reference object id);
                    ``bytes`` for byte collections
* dictionary     -> :class:`Pairs` (list of ``(key, value)`` tuples, preserves order and non-string keys)
* null           -> ``None``
* serialized by name (entity ids, definition guids, back references) -> :class:`Name`
* polymorphic non-composite values -> :class:`Boxed`
* Guid -> ``uuid.UUID``; float/double -> ``float``; integers -> ``int``; strings/DateTime -> ``str``
* blittable atomic of unknown type -> :class:`Raw`
"""

from __future__ import annotations

import struct
import uuid
from dataclasses import dataclass
from typing import Any

from .typemodel import (
    NULLABLE_BASE, P_BOOL, P_BYTE, P_CHAR, P_DATETIME, P_DECIMAL, P_DOUBLE, P_GUID, P_INT16, P_INT32, P_INT64,
    P_SBYTE, P_SINGLE, P_STRING, P_TIMESPAN, P_TYPE, P_UINT16, P_UINT32, P_UINT64, SF_COPY_FLAGS, SF_OPTIONAL,
    SF_POLYMORPHIC, SF_SHARED_REFERENCE, SF_TRANSFER_FLAGS, TF_COPY_FLAGS, TF_DISK_BLITTABLE, TF_NAMED_TYPE,
    TF_POLYMORPHIC, TF_SHARED_REFERENCE, TF_VALUE_TYPE, AtomicSchema, CompositeSchema, DictSchema, ListSchema,
    Member, Schema, SetSchema, TypeModel, to_serializer_flags, transfer,
)

PREFIX_VALUE = 0x00
PREFIX_DELTA = 0x80
PREFIX_NAME = 0x81
PREFIX_INLINE_TYPE = 0x82
PREFIX_NULL = 0xFF

_FMT = {P_SBYTE: "b", P_BYTE: "B", P_INT16: "h", P_UINT16: "H", P_INT32: "i", P_UINT32: "I", P_INT64: "q",
        P_UINT64: "Q", P_SINGLE: "f", P_DOUBLE: "d", P_TIMESPAN: "q"}
_STRUCTS = {k: struct.Struct("<" + v) for k, v in _FMT.items()}


class CodecError(Exception):
    pass


class Obj(dict):
    """A composite value. ``type`` is the schema index of its concrete type."""

    __slots__ = ("type", "object_id", "pad")

    def __init__(self, type: int, *args, object_id: int | None = None, **kw):
        if args or kw:
            super().__init__(*args, **kw)
        self.type = type
        self.object_id = object_id
        self.pad: bytes | None = None  # original bytes of a blittable struct whose padding was not zero

    def __repr__(self) -> str:
        return f"Obj<{self.type}>({dict.__repr__(self)})"


class Lst(list):
    """A list that carries a shared-reference object id."""

    def __init__(self, items=(), object_id: int | None = None):
        super().__init__(items)
        self.object_id = object_id


class Pairs(list):
    """Dictionary contents as an ordered list of (key, value) tuples."""

    def __init__(self, items=(), object_id: int | None = None):
        super().__init__(items)
        self.object_id = object_id


@dataclass(frozen=True)
class Name:
    """A value serialized by name: entity index, definition Guid, or a back reference to a shared object."""

    value: Any


@dataclass
class Boxed:
    """A non-composite value stored in a polymorphic slot; ``type`` is its schema index."""

    type: int
    value: Any
    object_id: int | None = None


@dataclass(frozen=True)
class Raw:
    data: bytes


@dataclass(frozen=True)
class TypeRef:
    """A System.Type value (stored as a name index)."""

    name: int


_GENERAL, _PRIM, _ATOMIC, _VSTRUCT = 0, 1, 2, 3


def fast_kind(model: TypeModel, s: Schema) -> int:
    """How the codec can handle values of ``s`` without the general path (cached per schema):
    _PRIM fixed-size primitive, _ATOMIC other plain atomic, _VSTRUCT value-type composite, _GENERAL anything else
    (proxies, nullables, polymorphic, shared or named values, collections)."""
    if isinstance(s, AtomicSchema):
        if s.is_proxy or s.flags & (TF_POLYMORPHIC | TF_SHARED_REFERENCE | TF_NAMED_TYPE):
            k = _GENERAL
        else:
            k = _PRIM if s.index in _STRUCTS else _ATOMIC
    elif isinstance(s, CompositeSchema) and model.parse_as_value_type(s):
        k = _VSTRUCT
    else:
        k = _GENERAL
    model.fast_kinds[s.index] = k
    return k


def struct_plan(model: TypeModel, s: CompositeSchema, parent: int) -> list[tuple[str, Schema, int, bool, int]]:
    """(name, schema, serializer flags, optional, offset) per member of ``s`` read with ``parent`` flags (cached)."""
    key = (s.index, parent)
    plan = model.plans.get(key)
    if plan is None:
        plan = model.plans[key] = [(m.name, model.schema(m.schema), member_flags(model, m, parent),
                                    bool(m.flags & SF_OPTIONAL), m.offset) for m in s.members]
    return plan


def member_flags(model: TypeModel, m: Member, parent: int) -> int:
    key = (id(m), parent)
    f = model.member_flags_cache.get(key)
    if f is None:
        f = model.member_flags_cache[key] = _member_flags(model, m, parent)
    return f


def _member_flags(model: TypeModel, m: Member, parent: int) -> int:
    f = m.flags | to_serializer_flags(model.schema(m.schema).flags)
    if f & SF_TRANSFER_FLAGS:
        f |= transfer(parent)
    if f & SF_COPY_FLAGS:
        f |= parent
    return f


def schema_flags(s: Schema, parent: int) -> int:
    if s.flags & TF_COPY_FLAGS:
        return parent | to_serializer_flags(s.flags)
    return transfer(parent) | to_serializer_flags(s.flags)


def blittable_size(model: TypeModel, s: Schema) -> int:
    if isinstance(s, CompositeSchema):
        return s.size
    if isinstance(s, AtomicSchema):
        if s.index < 512:
            from .typemodel import PRIMITIVE_SIZES
            return PRIMITIVE_SIZES.get(s.index, s.size)
        return s.size
    return -1


def padding_mask(model: TypeModel, s: CompositeSchema) -> bytes | None:
    """Byte mask (1 = padding) of a blittable composite, or None when members cover every byte."""
    cache = model.__dict__.setdefault("_padding_cache", {})
    if s.index in cache:
        return cache[s.index]
    covered = bytearray(s.size)
    for mem in s.members:
        ms = model.schema(mem.schema)
        size = blittable_size(model, ms)
        if size < 0:
            cache[s.index] = None
            return None
        sub = padding_mask(model, ms) if isinstance(ms, CompositeSchema) else None
        for k in range(size):
            if mem.offset + k < s.size and not (sub and sub[k]):
                covered[mem.offset + k] = 1
    mask = bytes(0 if c else 1 for c in covered)
    cache[s.index] = mask if any(mask) else None
    return cache[s.index]


def _allows_shared(s: Schema) -> bool:
    # Predefined atomics (strings, primitives) are never shared references; unknown/game types may be.
    return not (isinstance(s, AtomicSchema) and s.index < 512)


class Decoder:
    """``track_path`` records the member path for error messages; it costs time on large files, so callers decode
    without it and re-run with it only to explain a failure (see ``document.decode``)."""

    def __init__(self, model: TypeModel, data: bytes, delta_encoded: bool = False, track_path: bool = True):
        if delta_encoded:
            raise CodecError("delta encoded chunks are not supported")
        self.m = model
        self.d = data
        self.pos = 0
        self.path: list[str] = []
        self.track = track_path

    # -- primitives --

    def _u8(self) -> int:
        b = self.d[self.pos]
        self.pos += 1
        return b

    def _peek(self) -> int:
        return self.d[self.pos]

    def _i32(self) -> int:
        (v,) = struct.unpack_from("<i", self.d, self.pos)
        self.pos += 4
        return v

    def _compact(self) -> int:
        return self._finish_compact(self._u8())

    def _finish_compact(self, first: int) -> int:
        b1, b2, b3 = self.d[self.pos:self.pos + 3]
        self.pos += 3
        v = b1 | (b2 << 8) | (b3 << 16) | (first << 24)
        return v - (1 << 32) if v & 0x80000000 else v

    def _string_body(self) -> str:
        n = self._i32()
        v = self.d[self.pos:self.pos + n].decode("utf-16-le")
        self.pos += n
        return v

    def error(self, msg: str) -> CodecError:
        where = f" (path {'.'.join(self.path) or '$'})" if self.track else ""
        return CodecError(f"{msg} at offset {self.pos}{where}")

    # -- values --

    def read_root(self, schema_index: int) -> Any:
        s = self.m.schema(schema_index)
        v = self.read_value(s, to_serializer_flags(s.flags))
        if self.pos != len(self.d):
            raise self.error(f"{len(self.d) - self.pos} trailing bytes after root value")
        return v

    def read_value(self, schema: Schema, flags: int) -> Any:
        m = self.m
        k = m.fast_kinds.get(schema.index)
        if k is None:
            k = fast_kind(m, schema)
        if k == _PRIM:
            st = _STRUCTS[schema.index]
            (v,) = st.unpack_from(self.d, self.pos)
            self.pos += st.size
            return v
        if k == _ATOMIC:
            return self.read_atomic(schema)
        if k == _VSTRUCT:
            return self.read_struct(schema, flags)  # type: ignore[arg-type]
        target = schema
        if isinstance(schema, AtomicSchema) and schema.is_proxy:
            target = m.final_proxy(schema)
            if m.is_nullable(schema) and not (target.flags & TF_VALUE_TYPE) and self._peek() != PREFIX_NULL:
                if self._u8() != PREFIX_VALUE:
                    raise self.error("expected value prefix for nullable proxy")
        if isinstance(target, AtomicSchema) and not (target.flags & (TF_POLYMORPHIC | TF_SHARED_REFERENCE | TF_NAMED_TYPE)):
            return self.read_atomic(schema)
        if m.parse_as_value_type(target) and not isinstance(target, AtomicSchema):
            return self.read_struct(target, flags)
        p = self._peek()
        if p == PREFIX_NULL:
            self.pos += 1
            return None
        if p == PREFIX_NAME:
            self.pos += 1
            nop = m.name_or_proxy(target)
            return Name(self.read_atomic(nop) if nop is not None else self._i32())
        poly_type = None
        if flags & SF_POLYMORPHIC:
            if p == PREFIX_INLINE_TYPE:
                raise self.error("in-line type names are not supported")
            idx = self._compact()
            if idx == 0:
                raise self.error("null schema index for polymorphic value")
            schema = target = m.schema(idx)
            poly_type = idx
        object_id = None
        if flags & SF_SHARED_REFERENCE and _allows_shared(target):
            object_id = self._compact()
        prefix = PREFIX_VALUE if m.parse_as_value_type(target) else self._u8()
        if not (prefix & 0x80 == 0 or prefix in (PREFIX_DELTA, PREFIX_NAME, PREFIX_NULL)):
            raise self.error(f"invalid prefix {prefix:#x}")
        flags |= to_serializer_flags(target.flags)
        if flags & SF_POLYMORPHIC and isinstance(schema, AtomicSchema) and schema.is_proxy:
            return Boxed(schema.index, self.read_value(m.final_proxy(schema), 0), object_id)
        if prefix == PREFIX_DELTA:
            raise self.error("delta encoded value")
        if isinstance(target, CompositeSchema):
            if prefix != PREFIX_VALUE:
                raise self.error(f"prefix {prefix:#x} is not valid for a structured object")
            obj = self.read_struct(target, flags)
            obj.object_id = object_id
            return obj
        if isinstance(target, AtomicSchema):
            v = self.read_atomic(schema)
            return Boxed(poly_type, v, object_id) if poly_type is not None or object_id is not None else v
        v = self.read_collection(target, prefix, flags, object_id)
        return Boxed(poly_type, v) if poly_type is not None else v

    def read_struct(self, s: CompositeSchema, flags: int) -> Obj:
        obj = Obj(s.index)
        start = self.pos
        blit = s.flags & TF_DISK_BLITTABLE
        track, path, read = self.track, self.path, self.read_value
        for name, ms, mflags, optional, offset in struct_plan(self.m, s, flags):
            if blit:
                self.pos = start + offset
            if optional:
                present = self.d[self.pos]
                self.pos += 1
                if not present:
                    continue
            if track:
                path.append(name)
                obj[name] = read(ms, mflags)
                path.pop()
            else:
                obj[name] = read(ms, mflags)
        if blit:
            self.pos = start + s.size
            mask = padding_mask(self.m, s)
            if mask is not None:
                raw = self.d[start:start + s.size]
                if any(b and pad for b, pad in zip(raw, mask)):
                    obj.pad = bytes(raw)
        return obj

    def read_collection(self, s: Schema, prefix: int, flags: int, object_id: int | None) -> Any:
        n = self._finish_compact(prefix)
        if n < 0:
            raise self.error(f"negative collection length {n}")
        if isinstance(s, DictSchema):
            ks, vs = self.m.schema(s.key), self.m.schema(s.value)
            vflags = schema_flags(vs, flags)
            out = Pairs(object_id=object_id)
            read, track = self.read_value, self.track
            for i in range(n):
                if track:
                    self.path.append(f"[{i}]")
                k = read(ks, 0)
                out.append((k, read(vs, vflags)))
                if track:
                    self.path.pop()
            return out
        assert isinstance(s, (ListSchema, SetSchema))
        es = self.m.schema(s.element)
        if es.index == P_BYTE and object_id is None:
            v = bytes(self.d[self.pos:self.pos + n])
            self.pos += n
            return v
        eflags = schema_flags(es, flags)
        out = Lst(object_id=object_id) if object_id is not None else []
        read = self.read_value
        if self.track:
            for i in range(n):
                self.path.append(f"[{i}]")
                out.append(read(es, eflags))
                self.path.pop()
        else:
            for _ in range(n):
                out.append(read(es, eflags))
        return out

    def read_atomic(self, s: Schema) -> Any:
        if not isinstance(s, AtomicSchema):
            raise self.error(f"expected an atomic schema, got {s.kind} {self.m.schema_display(s.index)}")
        if s.is_proxy:
            return self.read_atomic(self.m.schema(s.proxy))
        i = s.index
        if i in _STRUCTS:
            st = _STRUCTS[i]
            (v,) = st.unpack_from(self.d, self.pos)
            self.pos += st.size
            return v
        if i == P_BOOL:
            b = self._u8()
            if b > 1:
                raise self.error(f"bool byte {b}")
            return bool(b)
        if i in (P_STRING, P_DATETIME):
            p = self._u8()
            if p == PREFIX_NULL:
                return None
            if p != PREFIX_VALUE:
                raise self.error(f"bad string prefix {p:#x}")
            return self._string_body()
        if i == P_GUID:
            v = uuid.UUID(bytes_le=bytes(self.d[self.pos:self.pos + 16]))
            self.pos += 16
            return v
        if i == P_CHAR:
            (c,) = struct.unpack_from("<H", self.d, self.pos)
            self.pos += 2
            return chr(c)
        if i == P_DECIMAL:
            v = Raw(bytes(self.d[self.pos:self.pos + 16]))
            self.pos += 16
            return v
        if i == P_TYPE:
            p = self._u8()
            if p == PREFIX_NULL:
                return None
            if p == PREFIX_INLINE_TYPE:
                raise self.error("in-line type names are not supported")
            return TypeRef(self._finish_compact(p))
        if NULLABLE_BASE <= i < NULLABLE_BASE + 64:
            p = self._u8()
            if p == PREFIX_NULL:
                return None
            return self.read_atomic(self.m.schema(i - NULLABLE_BASE))
        if s.flags & TF_DISK_BLITTABLE and s.size >= 0:
            v = Raw(bytes(self.d[self.pos:self.pos + s.size]))
            self.pos += s.size
            return v
        raise self.error(f"cannot decode atomic type {self.m.schema_display(i)} without its game serializer")


class Encoder:
    def __init__(self, model: TypeModel):
        self.m = model
        self.out = bytearray()
        self.path: list[str] = []

    def error(self, msg: str) -> CodecError:
        return CodecError(f"{msg} (path {'.'.join(self.path) or '$'})")

    def _u8(self, b: int) -> None:
        self.out.append(b)

    def _i32(self, v: int) -> None:
        self.out += struct.pack("<i", v)

    def _compact(self, v: int) -> None:
        u = v & 0xFFFFFFFF
        self.out += bytes(((u >> 24) & 0xFF, u & 0xFF, (u >> 8) & 0xFF, (u >> 16) & 0xFF))

    def _string(self, v: str | None) -> None:
        if v is None:
            self._u8(PREFIX_NULL)
            return
        self._u8(PREFIX_VALUE)
        b = v.encode("utf-16-le")
        self._i32(len(b))
        self.out += b

    def write_root(self, schema_index: int, value: Any) -> bytes:
        s = self.m.schema(schema_index)
        self.write_value(s, to_serializer_flags(s.flags), value)
        return bytes(self.out)

    def write_value(self, schema: Schema, flags: int, v: Any) -> None:
        m = self.m
        k = m.fast_kinds.get(schema.index)
        if k is None:
            k = fast_kind(m, schema)
        if k == _PRIM:
            try:
                self.out += _STRUCTS[schema.index].pack(v)
            except (struct.error, TypeError, ValueError) as e:
                raise self.error(f"bad value {v!r} for {m.schema_display(schema.index)}: {e}") from None
            return
        if k == _ATOMIC:
            self.write_atomic(schema, v)
            return
        if k == _VSTRUCT:
            self.write_struct(schema, flags, v)  # type: ignore[arg-type]
            return
        target = schema
        if isinstance(schema, AtomicSchema) and schema.is_proxy:
            target = m.final_proxy(schema)
            if m.is_nullable(schema) and not (target.flags & TF_VALUE_TYPE) and v is not None:
                self._u8(PREFIX_VALUE)
        if isinstance(target, AtomicSchema) and not (target.flags & (TF_POLYMORPHIC | TF_SHARED_REFERENCE | TF_NAMED_TYPE)):
            self.write_atomic(schema, v)
            return
        if m.parse_as_value_type(target) and not isinstance(target, AtomicSchema):
            self.write_struct(target, flags, v)
            return
        if v is None:
            self._u8(PREFIX_NULL)
            return
        if isinstance(v, Name):
            self._u8(PREFIX_NAME)
            nop = m.name_or_proxy(target)
            if nop is not None:
                self.write_atomic(nop, v.value)
            else:
                self._i32(v.value)
            return
        object_id = getattr(v, "object_id", None)
        if flags & SF_POLYMORPHIC:
            t = getattr(v, "type", None)
            if t is None:
                raise self.error(f"polymorphic slot needs a typed value (Obj or Boxed), got {type(v).__name__}")
            self._compact(t)
            schema = target = m.schema(t)
            if isinstance(v, Boxed) and not (isinstance(schema, AtomicSchema) and schema.is_proxy):
                v = v.value
        elif isinstance(v, Boxed):
            v = v.value
        if flags & SF_SHARED_REFERENCE and _allows_shared(target):
            if object_id is None:
                raise self.error("shared reference value is missing its object id")
            self._compact(object_id)
        flags |= to_serializer_flags(target.flags)
        if flags & SF_POLYMORPHIC and isinstance(schema, AtomicSchema) and schema.is_proxy:
            if not m.parse_as_value_type(target):
                self._u8(PREFIX_VALUE)
            self.write_value(m.final_proxy(schema), 0, v.value if isinstance(v, Boxed) else v)
            return
        if isinstance(target, CompositeSchema):
            if not m.parse_as_value_type(target):
                self._u8(PREFIX_VALUE)
            self.write_struct(target, flags, v)
            return
        if isinstance(target, AtomicSchema):
            if not m.parse_as_value_type(target):
                self._u8(PREFIX_VALUE)
            self.write_atomic(schema, v)
            return
        self.write_collection(target, flags, v)  # length doubles as the prefix

    def write_struct(self, s: CompositeSchema, flags: int, v: Any) -> None:
        if not isinstance(v, dict):
            raise self.error(f"expected an object for {self.m.schema_display(s.index)}, got {type(v).__name__}")
        blit = s.flags & TF_DISK_BLITTABLE
        start = len(self.out)
        if blit:
            pad = getattr(v, "pad", None)
            self.out += pad if pad is not None and len(pad) == s.size else bytes(s.size)
        plan = struct_plan(self.m, s, flags)
        known = self.m.member_names.get(s.index)
        if known is None:
            known = self.m.member_names[s.index] = frozenset(p[0] for p in plan)
        if not known.issuperset(v):
            unknown = [k for k in v if k not in known]
            raise self.error(f"unknown member(s) {unknown} for {self.m.schema_display(s.index)}")
        path, write = self.path, self.write_value
        for name, ms, mflags, optional, offset in plan:
            path.append(name)
            if blit:
                sub = Encoder(self.m)
                sub.path = path
                sub.write_value(ms, mflags, v[name])
                self.out[start + offset:start + offset + len(sub.out)] = sub.out
            elif optional:
                if name in v:
                    self.out.append(1)
                    write(ms, mflags, v[name])
                else:
                    self.out.append(0)
            else:
                if name not in v:
                    raise self.error(f"missing required member '{name}'")
                write(ms, mflags, v[name])
            path.pop()
        if blit and len(self.out) != start + s.size:
            raise self.error("blittable struct overflow")

    def write_collection(self, s: Schema, flags: int, v: Any) -> None:
        if isinstance(s, DictSchema):
            items = list(v.items()) if isinstance(v, dict) else list(v)
            self._compact(len(items))
            ks, vs = self.m.schema(s.key), self.m.schema(s.value)
            vflags = schema_flags(vs, flags)
            for i, (k, val) in enumerate(items):
                self.path.append(f"[{i}]")
                self.write_value(ks, 0, k)
                self.write_value(vs, vflags, val)
                self.path.pop()
            return
        if not isinstance(s, (ListSchema, SetSchema)):
            raise self.error(f"unexpected schema kind {s.kind}")
        es = self.m.schema(s.element)
        if isinstance(v, (bytes, bytearray)):
            if es.index != P_BYTE:
                raise self.error("bytes given for a non-byte collection")
            self._compact(len(v))
            self.out += v
            return
        self._compact(len(v))
        eflags = schema_flags(es, flags)
        for i, item in enumerate(v):
            self.path.append(f"[{i}]")
            self.write_value(es, eflags, item)
            self.path.pop()

    def write_atomic(self, s: Schema, v: Any) -> None:
        if not isinstance(s, AtomicSchema):
            raise self.error(f"expected an atomic schema, got {s.kind}")
        if s.is_proxy:
            self.write_atomic(self.m.schema(s.proxy), v)
            return
        i = s.index
        try:
            if i in _STRUCTS:
                self.out += _STRUCTS[i].pack(v)
            elif i == P_BOOL:
                self._u8(1 if v else 0)
            elif i in (P_STRING, P_DATETIME):
                self._string(v)
            elif i == P_GUID:
                self.out += (v if isinstance(v, uuid.UUID) else uuid.UUID(str(v))).bytes_le
            elif i == P_CHAR:
                self.out += struct.pack("<H", ord(v))
            elif i == P_DECIMAL:
                self.out += v.data
            elif i == P_TYPE:
                if v is None:
                    self._u8(PREFIX_NULL)
                else:
                    self._compact(v.name)
            elif NULLABLE_BASE <= i < NULLABLE_BASE + 64:
                if v is None:
                    self._u8(PREFIX_NULL)
                else:
                    self._u8(PREFIX_VALUE)
                    self.write_atomic(self.m.schema(i - NULLABLE_BASE), v)
            elif s.flags & TF_DISK_BLITTABLE and s.size >= 0:
                if not isinstance(v, Raw) or len(v.data) != s.size:
                    raise self.error(f"expected {s.size} raw bytes for {self.m.schema_display(i)}")
                self.out += v.data
            else:
                raise self.error(f"cannot encode atomic type {self.m.schema_display(i)}")
        except (struct.error, TypeError, ValueError, AttributeError) as e:
            raise self.error(f"bad value {v!r} for {self.m.schema_display(i)}: {e}") from None


__all__ = [
    "Boxed", "CodecError", "Decoder", "Encoder", "Lst", "Name", "Obj", "Pairs", "Raw", "TypeRef",
]
