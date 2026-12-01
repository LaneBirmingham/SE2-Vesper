"""Self-describing type table of a VR3B archive.

Mirrors ``TypeModelReader`` / ``TypeModelWriter`` / ``ReflectedTypeModel`` from VRage.Library.
Indices below 512 refer to predefined (built-in .NET) types; explicit names and schemas start at 512.
"""

from __future__ import annotations

import struct
from dataclasses import dataclass, field
from typing import Iterator, Union

FIRST_EXPLICIT = 512

# SerializableTypeFlags (per type)
TF_POLYMORPHIC = 0x01
TF_SHARED_REFERENCE = 0x02
TF_VALUE_TYPE = 0x04
TF_KEY_TYPE = 0x08
TF_DISK_BLITTABLE = 0x10
TF_NAMED_TYPE = 0x20
TF_HUMAN_READABLE = 0x40
TF_COPY_FLAGS = 0x80

# SerializerFlags (per member / call site)
SF_POLYMORPHIC = 0x01
SF_NESTED_POLYMORPHIC = 0x02
SF_NESTED_NESTED_POLYMORPHIC = 0x04
SF_SHARED_REFERENCE = 0x08
SF_NESTED_SHARED_REFERENCE = 0x10
SF_NESTED_NESTED_SHARED_REFERENCE = 0x20
SF_OPTIONAL = 0x40
SF_COPY_FLAGS = 0x80
SF_TRANSFER_FLAGS = 0x100
SF_POLY_MASK = 0x07
SF_SHARED_MASK = 0x38
SF_COMPOSITE_MASK = SF_POLY_MASK | SF_SHARED_MASK


def to_serializer_flags(tf: int) -> int:
    f = 0
    if tf & TF_POLYMORPHIC:
        f |= SF_POLYMORPHIC
    if tf & TF_SHARED_REFERENCE:
        f |= SF_SHARED_REFERENCE
    if tf & TF_COPY_FLAGS:
        f |= SF_COPY_FLAGS
    return f


def transfer(flags: int) -> int:
    """Shift the 'nested' polymorphic/shared-reference bits down one level (SerializerEnumExtensions.Transfer)."""
    flags &= ~SF_OPTIONAL
    return (flags & ~SF_COMPOSITE_MASK) | ((flags & SF_POLY_MASK) >> 1) | (((flags & SF_SHARED_MASK) >> 4) << 3)


# --- Predefined types -------------------------------------------------------------------------

_BASE_PREDEFINED = [
    None, "System.Object", "System.String", "System.Type", "System.Boolean", "System.Char", "System.SByte",
    "System.Byte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64",
    "System.UInt64", None, "System.Single", "System.Double", "System.Decimal", "System.Array", "System.Enum",
    "System.Nullable`1", "System.Collections.Generic.List`1", "System.Collections.Generic.HashSet`1",
    "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.KeyValuePair`2", "System.Guid",
    "System.DateTime", "System.TimeSpan",
]
_VALUE_TYPES = {4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15, 16, 17, 25, 26, 27}
_GENERIC_DEFS = {20: 1, 21: 1, 22: 1, 23: 2, 24: 2}

P_OBJECT, P_STRING, P_TYPE, P_BOOL, P_CHAR, P_SBYTE, P_BYTE = 1, 2, 3, 4, 5, 6, 7
P_INT16, P_UINT16, P_INT32, P_UINT32, P_INT64, P_UINT64 = 8, 9, 10, 11, 12, 13
P_SINGLE, P_DOUBLE, P_DECIMAL, P_ARRAY, P_ENUM = 15, 16, 17, 18, 19
P_NULLABLE, P_LIST, P_HASHSET, P_DICTIONARY, P_KVP = 20, 21, 22, 23, 24
P_GUID, P_DATETIME, P_TIMESPAN = 25, 26, 27
ARRAY_BASE, NULLABLE_BASE = 64, 128

PRIMITIVE_SIZES = {P_BOOL: 1, P_CHAR: 2, P_SBYTE: 1, P_BYTE: 1, P_INT16: 2, P_UINT16: 2, P_INT32: 4, P_UINT32: 4,
                   P_INT64: 8, P_UINT64: 8, P_SINGLE: 4, P_DOUBLE: 8, P_DECIMAL: 16, P_GUID: 16}


# --- Names ------------------------------------------------------------------------------------

@dataclass(frozen=True)
class SimpleName:
    full_name: str
    kind: int = 0  # NamedTypeInfo.SpecialKind: 0 object, 1 value type, 2 interface, 3 delegate
    arity: int = 0


@dataclass(frozen=True)
class ArrayName:
    element: int  # NameIndex
    rank: int = 1


@dataclass(frozen=True)
class GenericName:
    definition: int  # NameIndex
    arguments: tuple[int, ...]


TypeName = Union[SimpleName, ArrayName, GenericName]


def _predefined_name(i: int) -> TypeName | None:
    if 0 <= i < len(_BASE_PREDEFINED):
        n = _BASE_PREDEFINED[i]
        if n is None:
            return None
        return SimpleName(n, 1 if i in _VALUE_TYPES else 0, _GENERIC_DEFS.get(i, 0))
    if ARRAY_BASE <= i < ARRAY_BASE + len(_BASE_PREDEFINED) and _BASE_PREDEFINED[i - ARRAY_BASE]:
        return ArrayName(i - ARRAY_BASE, 1)
    j = i - NULLABLE_BASE
    if 0 <= j < len(_BASE_PREDEFINED) and j in _VALUE_TYPES:
        return GenericName(P_NULLABLE, (j,))
    return None


# --- Schemas ----------------------------------------------------------------------------------

@dataclass
class Member:
    name: str
    flags: int  # SerializerFlags
    offset: int  # -1 unless the owning composite is disk blittable
    schema: int  # SchemaIndex


@dataclass
class Schema:
    index: int
    name: int  # NameIndex

    kind = "?"
    flags = 0


@dataclass
class AtomicSchema(Schema):
    flags: int = 0
    proxy: int = 0  # SchemaIndex of the name/proxy type, 0 when none
    size: int = -1
    kind = "atomic"

    @property
    def is_proxy(self) -> bool:
        return self.proxy != 0 and not (self.flags & TF_NAMED_TYPE)


@dataclass
class CompositeSchema(Schema):
    flags: int = 0
    name_schema: int = 0  # SchemaIndex used when serialized by name
    size: int = -1
    members: list[Member] = field(default_factory=list)
    kind = "composite"

    def member(self, name: str) -> Member | None:
        for m in self.members:
            if m.name == name:
                return m
        return None


@dataclass
class ListSchema(Schema):
    element: int = 0
    kind = "list"


@dataclass
class SetSchema(Schema):
    element: int = 0
    kind = "set"


@dataclass
class DictSchema(Schema):
    key: int = 0
    value: int = 0
    kind = "dict"


class TypeModelError(Exception):
    pass


class _Reader:
    def __init__(self, buf: bytes):
        self.buf = buf
        self.pos = 0

    def take(self, fmt: str):
        s = struct.Struct("<" + fmt)
        v = s.unpack_from(self.buf, self.pos)
        self.pos += s.size
        return v if len(v) > 1 else v[0]

    def string(self) -> str:
        n = self.take("i")
        v = self.buf[self.pos:self.pos + n].decode("utf-16-le")
        self.pos += n
        return v


def _w_string(s: str) -> bytes:
    b = s.encode("utf-16-le")
    return struct.pack("<i", len(b)) + b


class TypeModel:
    """Names and schemas of one archive, plus helpers to resolve and extend them."""

    def __init__(self, names: list[TypeName] | None = None, schemas: list[Schema] | None = None):
        self.names: list[TypeName] = names or []
        self.schemas: list[Schema] = schemas or []
        self._predef_schemas: dict[int, Schema] = {}
        # per-schema answers used on every value the codec reads (schemas are only ever appended, never changed)
        self._nullable: dict[int, bool] = {}
        self._value_type: dict[int, bool] = {}
        self.member_flags_cache: dict[tuple[int, int], int] = {}
        self.plans: dict[tuple[int, int], list] = {}  # codec.struct_plan
        self.fast_kinds: dict[int, int] = {}  # codec.fast_kind
        self.member_names: dict[int, frozenset[str]] = {}  # composite schema -> member names (encoder check)
        self._reindex()

    # -- parsing / serialization --

    @classmethod
    def parse(cls, buf: bytes) -> "TypeModel":
        r = _Reader(buf)
        name_count, schema_count = r.take("i"), r.take("i")
        names: list[TypeName] = []
        for _ in range(name_count):
            k = r.take("B")
            if k == ord("N"):
                kind, arity = r.take("BB")
                names.append(SimpleName(r.string(), kind, arity))
            elif k == ord("A"):
                el, rank = r.take("iB")
                names.append(ArrayName(el, rank))
            elif k == ord("G"):
                d = r.take("i")
                c = r.take("B")
                names.append(GenericName(d, tuple(r.take("i") for _ in range(c))))
            else:
                raise TypeModelError(f"unknown name entry kind {k:#x}")
        schemas: list[Schema] = []
        for j in range(schema_count):
            idx = FIRST_EXPLICIT + j
            k = r.take("B")
            if k == ord("T"):
                nm, fl, proxy = r.take("iBi")
                size = r.take("i") if fl & TF_DISK_BLITTABLE else -1
                schemas.append(AtomicSchema(idx, nm, fl, proxy, size))
            elif k == ord("C"):
                nm, fl = r.take("iB")
                nsch = r.take("i") if fl & TF_NAMED_TYPE else 0
                size = r.take("i") if fl & TF_DISK_BLITTABLE else -1
                members = []
                for _ in range(r.take("H")):
                    mn = r.string()
                    mf = r.take("i")
                    mo = r.take("i") if fl & TF_DISK_BLITTABLE else -1
                    members.append(Member(mn, mf, mo, r.take("i")))
                schemas.append(CompositeSchema(idx, nm, fl, nsch, size, members))
            elif k == ord("D"):
                nm, key, val = r.take("iii")
                schemas.append(DictSchema(idx, nm, key, val))
            elif k == ord("L"):
                nm, el = r.take("ii")
                schemas.append(ListSchema(idx, nm, el))
            elif k == ord("S"):
                nm, el = r.take("ii")
                schemas.append(SetSchema(idx, nm, el))
            else:
                raise TypeModelError(f"unknown schema entry kind {k:#x}")
        if r.pos != len(buf):
            raise TypeModelError(f"type table has {len(buf) - r.pos} trailing bytes")
        return cls(names, schemas)

    def serialize(self) -> bytes:
        out = bytearray(struct.pack("<ii", len(self.names), len(self.schemas)))
        for n in self.names:
            if isinstance(n, SimpleName):
                out += b"N" + struct.pack("<BB", n.kind, n.arity) + _w_string(n.full_name)
            elif isinstance(n, ArrayName):
                out += b"A" + struct.pack("<iB", n.element, n.rank)
            else:
                out += b"G" + struct.pack("<iB", n.definition, len(n.arguments))
                out += b"".join(struct.pack("<i", a) for a in n.arguments)
        for s in self.schemas:
            if isinstance(s, AtomicSchema):
                out += b"T" + struct.pack("<iBi", s.name, s.flags, s.proxy)
                if s.flags & TF_DISK_BLITTABLE:
                    out += struct.pack("<i", s.size)
            elif isinstance(s, CompositeSchema):
                out += b"C" + struct.pack("<iB", s.name, s.flags)
                if s.flags & TF_NAMED_TYPE:
                    out += struct.pack("<i", s.name_schema)
                if s.flags & TF_DISK_BLITTABLE:
                    out += struct.pack("<i", s.size)
                out += struct.pack("<H", len(s.members))
                for m in s.members:
                    out += _w_string(m.name) + struct.pack("<i", m.flags)
                    if s.flags & TF_DISK_BLITTABLE:
                        out += struct.pack("<i", m.offset)
                    out += struct.pack("<i", m.schema)
            elif isinstance(s, DictSchema):
                out += b"D" + struct.pack("<iii", s.name, s.key, s.value)
            elif isinstance(s, ListSchema):
                out += b"L" + struct.pack("<ii", s.name, s.element)
            elif isinstance(s, SetSchema):
                out += b"S" + struct.pack("<ii", s.name, s.element)
        return bytes(out)

    # -- lookup --

    def _reindex(self) -> None:
        self._by_display: dict[str, int] = {}
        for s in self.schemas:
            self._by_display.setdefault(self.display_name(s.name), s.index)

    def name(self, index: int) -> TypeName | None:
        if index < FIRST_EXPLICIT:
            return _predefined_name(index)
        return self.names[index - FIRST_EXPLICIT]

    def display_name(self, index: int) -> str:
        n = self.name(index)
        if n is None:
            return f"<name {index}>"
        if isinstance(n, SimpleName):
            return n.full_name
        if isinstance(n, ArrayName):
            return self.display_name(n.element) + ("[]" if n.rank == 1 else "[" + "," * (n.rank - 1) + "]")
        args = ", ".join(self.display_name(a) for a in n.arguments)
        base = self.display_name(n.definition)
        return f"{base.split('`')[0]}<{args}>"

    def schema(self, index: int) -> Schema:
        if index == 0:
            raise TypeModelError("null schema index")
        if index >= FIRST_EXPLICIT:
            try:
                return self.schemas[index - FIRST_EXPLICIT]
            except IndexError:
                raise TypeModelError(f"schema index {index} out of range") from None
        s = self._predef_schemas.get(index)
        if s is None:
            s = self._make_predefined_schema(index)
            self._predef_schemas[index] = s
        return s

    @staticmethod
    def _make_predefined_schema(i: int) -> Schema:
        if i == P_OBJECT:
            return CompositeSchema(i, i, TF_POLYMORPHIC, 0, 0, [])
        n = _predefined_name(i)
        if n is None:
            raise TypeModelError(f"no predefined type at index {i}")
        if isinstance(n, ArrayName):
            return ListSchema(i, P_ARRAY, n.element)
        flags = 0
        if i in _VALUE_TYPES:
            flags = TF_VALUE_TYPE | TF_KEY_TYPE | TF_HUMAN_READABLE
            if i in PRIMITIVE_SIZES:
                flags |= TF_DISK_BLITTABLE
        elif i == P_STRING:
            flags = TF_KEY_TYPE | TF_HUMAN_READABLE
        if isinstance(n, GenericName):  # Nullable<T>
            flags = TF_VALUE_TYPE
        return AtomicSchema(i, i, flags, 0, PRIMITIVE_SIZES.get(i, -1))

    def schema_display(self, index: int) -> str:
        return self.display_name(self.schema(index).name)

    def find_schema(self, display_name: str) -> int | None:
        idx = self._by_display.get(display_name)
        if idx is not None:
            return idx
        for i, n in enumerate(_BASE_PREDEFINED):
            if n == display_name:
                return i
        return None

    def is_nullable(self, s: Schema) -> bool:
        r = self._nullable.get(s.index)
        if r is None:
            n = self.name(s.name)
            r = self._nullable[s.index] = isinstance(n, GenericName) and n.definition == P_NULLABLE
        return r

    def final_proxy(self, s: Schema) -> Schema:
        while isinstance(s, AtomicSchema) and s.is_proxy:
            s = self.schema(s.proxy)
        return s

    def name_or_proxy(self, s: Schema) -> Schema | None:
        if isinstance(s, AtomicSchema) and s.proxy:
            return self.schema(s.proxy)
        if isinstance(s, CompositeSchema) and s.name_schema:
            return self.schema(s.name_schema)
        return None

    def parse_as_value_type(self, s: Schema) -> bool:
        r = self._value_type.get(s.index)
        if r is None:
            if self.is_nullable(s) or s.flags & TF_POLYMORPHIC:
                r = False
            elif s.kind != "atomic":
                r = bool(s.flags & TF_VALUE_TYPE)
            else:
                r = True
            self._value_type[s.index] = r
        return r

    def iter_schemas(self) -> Iterator[Schema]:
        return iter(self.schemas)

    # -- extension (used when an edit introduces a type that the archive did not contain yet) --

    def import_schema(self, other: "TypeModel", index: int) -> int:
        """Copy schema ``index`` of ``other`` (and everything it references) into this model, returning the new index."""
        if index < FIRST_EXPLICIT:
            return index
        disp = other.display_name(other.schema(index).name)
        existing = self.find_schema(disp)
        if existing is not None:
            return existing
        src = other.schema(index)
        # Reserve the slot first so recursive references resolve to it.
        new_index = FIRST_EXPLICIT + len(self.schemas)
        placeholder = AtomicSchema(new_index, 0)
        self.schemas.append(placeholder)
        self._by_display[disp] = new_index
        name = self.import_name(other, src.name)
        if isinstance(src, AtomicSchema):
            new = AtomicSchema(new_index, name, src.flags, self.import_schema(other, src.proxy) if src.proxy else 0, src.size)
        elif isinstance(src, CompositeSchema):
            members = [Member(m.name, m.flags, m.offset, self.import_schema(other, m.schema)) for m in src.members]
            new = CompositeSchema(new_index, name, src.flags,
                                  self.import_schema(other, src.name_schema) if src.name_schema else 0, src.size, members)
        elif isinstance(src, ListSchema):
            new = ListSchema(new_index, name, self.import_schema(other, src.element))
        elif isinstance(src, SetSchema):
            new = SetSchema(new_index, name, self.import_schema(other, src.element))
        else:
            assert isinstance(src, DictSchema)
            new = DictSchema(new_index, name, self.import_schema(other, src.key), self.import_schema(other, src.value))
        self.schemas[new_index - FIRST_EXPLICIT] = new
        return new_index

    def import_name(self, other: "TypeModel", index: int) -> int:
        if index < FIRST_EXPLICIT:
            return index
        n = other.name(index)
        if isinstance(n, ArrayName):
            n = ArrayName(self.import_name(other, n.element), n.rank)
        elif isinstance(n, GenericName):
            n = GenericName(self.import_name(other, n.definition), tuple(self.import_name(other, a) for a in n.arguments))
        for i, existing in enumerate(self.names):
            if existing == n:
                return FIRST_EXPLICIT + i
        self.names.append(n)
        return FIRST_EXPLICIT + len(self.names) - 1
