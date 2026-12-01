"""Lossless JSON view of a decoded archive, meant for humans and agents to read and edit.

Conventions (``$``-prefixed keys are metadata, everything else is a real member name):

* ``{"$type": "Game2:Keen....ThrusterObjectBuilder", ...members}`` - composite in a polymorphic slot
* ``{"$id": 3, ...}``      - shared-reference object id (keep it unique; new objects get max+1)
* ``{"$name": ...}``       - value serialized by name (entity index, definition Guid, back reference)
* ``{"$type": T, "$value": v}`` - non-composite value in a polymorphic slot
* ``{"$bytes": base64}``   - byte collections;  ``{"$raw": hex}`` - opaque blittable value
* ``{"$pad": hex}``        - original bytes of a blittable struct with non-zero padding (optional)
* ``{"$float": "nan"|"inf"|"-inf"}`` - non-finite floats
* dictionaries are ``[[key, value], ...]``; absent optional members are simply missing keys.

The type model is not repeated here: converting back to binary reuses the type table of a template archive
(normally the file the JSON came from). New types can be imported from other archives with
:meth:`TypeModel.import_schema`.
"""

from __future__ import annotations

import base64
import math
import uuid
from typing import Any

from .codec import Boxed, CodecError, Lst, Name, Obj, Pairs, Raw, TypeRef, member_flags, schema_flags
from .typemodel import (
    P_BYTE, P_DECIMAL, P_DOUBLE, P_GUID, P_SINGLE, P_TYPE, NULLABLE_BASE, SF_POLYMORPHIC, SF_SHARED_REFERENCE,
    TF_NAMED_TYPE, TF_POLYMORPHIC, TF_SHARED_REFERENCE, AtomicSchema, CompositeSchema, DictSchema, ListSchema,
    Schema, SetSchema, TypeModel, to_serializer_flags,
)


class JsonViewError(CodecError):
    pass


def _allows_shared(s: Schema) -> bool:
    return not (isinstance(s, AtomicSchema) and s.index < 512)


# ---------------------------------------------------------------------------------------------
# tree -> json
# ---------------------------------------------------------------------------------------------

def _scalar_to_json(model: TypeModel, v: Any) -> Any:
    if isinstance(v, uuid.UUID):
        return str(v)
    if isinstance(v, float):
        if math.isnan(v):
            return {"$float": "nan"}
        if math.isinf(v):
            return {"$float": "inf" if v > 0 else "-inf"}
        return v
    if isinstance(v, Raw):
        return {"$raw": v.data.hex()}
    if isinstance(v, TypeRef):
        return {"$typeref": model.display_name(v.name)}
    if isinstance(v, bytes):
        return {"$bytes": base64.b64encode(v).decode()}
    return v


class _ToJson:
    def __init__(self, model: TypeModel):
        self.m = model

    def value(self, schema: Schema, flags: int, v: Any) -> Any:
        m = self.m
        target = m.final_proxy(schema) if isinstance(schema, AtomicSchema) else schema
        if isinstance(target, AtomicSchema) and not (target.flags & (TF_POLYMORPHIC | TF_SHARED_REFERENCE | TF_NAMED_TYPE)):
            return _scalar_to_json(m, v)
        if m.parse_as_value_type(target) and not isinstance(target, AtomicSchema):
            return self.struct(target, flags, v, poly=False)
        if v is None:
            return None
        if isinstance(v, Name):
            return {"$name": _scalar_to_json(m, v.value)}
        poly = bool(flags & SF_POLYMORPHIC)
        if poly:
            schema = target = m.schema(v.type)
        flags |= to_serializer_flags(target.flags)
        if isinstance(v, Boxed):
            out: dict[str, Any] = {}
            if poly:
                out["$type"] = m.schema_display(v.type)
            if v.object_id is not None:
                out["$id"] = v.object_id
            inner = m.final_proxy(schema) if isinstance(schema, AtomicSchema) else target
            out["$value"] = self.value(inner, 0, v.value) if isinstance(inner, AtomicSchema) else self.collection(inner, flags, v.value)
            return out
        if isinstance(target, CompositeSchema):
            return self.struct(target, flags, v, poly=poly)
        if isinstance(target, AtomicSchema):
            return _scalar_to_json(m, v)
        return self.collection(target, flags, v)

    def struct(self, s: CompositeSchema, flags: int, v: Obj, poly: bool) -> dict:
        out: dict[str, Any] = {}
        if poly:
            out["$type"] = self.m.schema_display(s.index)
        if getattr(v, "object_id", None) is not None:
            out["$id"] = v.object_id
        if getattr(v, "pad", None) is not None:
            out["$pad"] = v.pad.hex()
        for mem in s.members:
            if mem.name in v:
                out[mem.name] = self.value(self.m.schema(mem.schema), member_flags(self.m, mem, flags), v[mem.name])
        return out

    def collection(self, s: Schema, flags: int, v: Any) -> Any:
        oid = getattr(v, "object_id", None)
        if isinstance(s, DictSchema):
            ks, vs = self.m.schema(s.key), self.m.schema(s.value)
            vflags = schema_flags(vs, flags)
            items = [[self.value(ks, 0, k), self.value(vs, vflags, x)] for k, x in v]
        elif isinstance(v, (bytes, bytearray)):
            items = {"$bytes": base64.b64encode(v).decode()}
        else:
            es = self.m.schema(s.element)
            eflags = schema_flags(es, flags)
            items = [self.value(es, eflags, x) for x in v]
        if oid is not None:
            return {"$id": oid, "$items": items}
        return items


# ---------------------------------------------------------------------------------------------
# json -> tree
# ---------------------------------------------------------------------------------------------

class _FromJson:
    def __init__(self, model: TypeModel):
        self.m = model
        self.path: list[str] = []

    def error(self, msg: str) -> JsonViewError:
        return JsonViewError(f"{msg} (path {'.'.join(self.path) or '$'})")

    def resolve_type(self, name: str) -> int:
        idx = self.m.find_schema(name)
        if idx is None:
            raise self.error(f"type '{name}' is not in this archive's type model (import it first)")
        return idx

    def scalar(self, s: Schema, j: Any) -> Any:
        """Atomic value of schema ``s`` (proxies resolved)."""
        while isinstance(s, AtomicSchema) and s.is_proxy:
            s = self.m.schema(s.proxy)
        i = s.index
        if j is None:
            return None
        if isinstance(j, dict):
            if "$float" in j:
                return {"nan": math.nan, "inf": math.inf, "-inf": -math.inf}[j["$float"]]
            if "$raw" in j:
                return Raw(bytes.fromhex(j["$raw"]))
            if "$typeref" in j:
                for k in range(len(self.m.names)):
                    if self.m.display_name(512 + k) == j["$typeref"]:
                        return TypeRef(512 + k)
                raise self.error(f"unknown type name {j['$typeref']}")
            raise self.error(f"unexpected object for atomic {self.m.schema_display(i)}: {list(j)}")
        if i == P_GUID:
            return uuid.UUID(j)
        if i in (P_SINGLE, P_DOUBLE):
            return float(j)
        if NULLABLE_BASE <= i < NULLABLE_BASE + 64:
            return self.scalar(self.m.schema(i - NULLABLE_BASE), j)
        if i == P_DECIMAL or i == P_TYPE:
            raise self.error(f"unsupported json for {self.m.schema_display(i)}")
        return j

    def value(self, schema: Schema, flags: int, j: Any) -> Any:
        m = self.m
        target = m.final_proxy(schema) if isinstance(schema, AtomicSchema) else schema
        if isinstance(target, AtomicSchema) and not (target.flags & (TF_POLYMORPHIC | TF_SHARED_REFERENCE | TF_NAMED_TYPE)):
            return self.scalar(schema, j)
        if m.parse_as_value_type(target) and not isinstance(target, AtomicSchema):
            return self.struct(target, flags, j)
        if j is None:
            return None
        if isinstance(j, dict) and "$name" in j:
            nop = m.name_or_proxy(target)
            return Name(self.scalar(nop, j["$name"]) if nop is not None else int(j["$name"]))
        poly_type = None
        if flags & SF_POLYMORPHIC:
            if not isinstance(j, dict) or "$type" not in j:
                raise self.error("polymorphic value needs a \"$type\"")
            poly_type = self.resolve_type(j["$type"])
            schema = target = m.schema(poly_type)
        flags |= to_serializer_flags(target.flags)
        object_id = j.get("$id") if isinstance(j, dict) else None
        if isinstance(j, dict) and "$value" in j:
            inner = m.final_proxy(schema) if isinstance(schema, AtomicSchema) else target
            if isinstance(inner, AtomicSchema):
                return Boxed(poly_type, self.scalar(inner, j["$value"]), object_id)
            return Boxed(poly_type, self.collection(inner, flags, j["$value"], None), object_id)
        if isinstance(target, CompositeSchema):
            obj = self.struct(target, flags, j)
            obj.object_id = object_id
            return obj
        if isinstance(target, AtomicSchema):
            v = self.scalar(schema, j)
            return Boxed(None, v, object_id) if object_id is not None else v
        if isinstance(j, dict) and "$items" in j:
            return self.collection(target, flags, j["$items"], object_id)
        return self.collection(target, flags, j, None)

    def struct(self, s: CompositeSchema, flags: int, j: Any) -> Obj:
        if not isinstance(j, dict):
            raise self.error(f"expected an object for {self.m.schema_display(s.index)}")
        obj = Obj(s.index)
        if "$pad" in j:
            obj.pad = bytes.fromhex(j["$pad"])
        names = {mem.name for mem in s.members}
        extra = [k for k in j if not k.startswith("$") and k not in names]
        if extra:
            raise self.error(f"unknown member(s) {extra} for {self.m.schema_display(s.index)}; "
                             f"valid: {sorted(names)}")
        for mem in s.members:
            if mem.name in j:
                self.path.append(mem.name)
                obj[mem.name] = self.value(self.m.schema(mem.schema), member_flags(self.m, mem, flags), j[mem.name])
                self.path.pop()
        return obj

    def collection(self, s: Schema, flags: int, j: Any, object_id: int | None) -> Any:
        if isinstance(s, DictSchema):
            ks, vs = self.m.schema(s.key), self.m.schema(s.value)
            vflags = schema_flags(vs, flags)
            out = Pairs(object_id=object_id)
            for i, pair in enumerate(j):
                self.path.append(f"[{i}]")
                k, x = pair
                out.append((self.value(ks, 0, k), self.value(vs, vflags, x)))
                self.path.pop()
            return out
        assert isinstance(s, (ListSchema, SetSchema)), s
        if isinstance(j, dict) and "$bytes" in j:
            data = base64.b64decode(j["$bytes"])
            return Lst(list(data), object_id) if object_id is not None else data
        es = self.m.schema(s.element)
        eflags = schema_flags(es, flags)
        items = []
        for i, x in enumerate(j):
            self.path.append(f"[{i}]")
            items.append(self.value(es, eflags, x))
            self.path.pop()
        if es.index == P_BYTE and object_id is None:
            return bytes(items)
        return Lst(items, object_id) if object_id is not None else items


def to_json(model: TypeModel, schema_index: int, value: Any) -> Any:
    s = model.schema(schema_index)
    return _ToJson(model).value(s, to_serializer_flags(s.flags), value)


def from_json(model: TypeModel, schema_index: int, j: Any) -> Any:
    s = model.schema(schema_index)
    return _FromJson(model).value(s, to_serializer_flags(s.flags), j)
