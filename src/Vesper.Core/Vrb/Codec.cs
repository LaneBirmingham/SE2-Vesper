using System.Buffers.Binary;
using System.Collections;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Vesper.Core.Vrb;

// Decode / encode VR3B chunk payloads into value trees using the archive's own type model. Python:
// se2_vesper/vrb/codec.py, a port of ReflectionBinaryParser (VRage.Library) plus the symmetric writer. It needs no game
// assemblies: every composite's member names, flags and schemas come from the archive's type table. The value tree is
// described at the top of Values.cs. A TypeModel and its caches are not thread safe: one document, one thread.

/// <summary>A payload that does not match its type model, or a value tree the encoder cannot write
/// (Python: <c>CodecError</c>).</summary>
public class CodecException(string message) : Exception(message);

/// <summary>How the codec reads one member of a composite with given parent flags (Python: a <c>struct_plan</c> row).</summary>
internal readonly record struct MemberPlan(string Name, Schema Schema, int Flags, bool Optional, int Offset);

/// <summary>Prefixes, flag arithmetic and per-schema plans shared by the decoder, encoder and JSON view.</summary>
public static class Codec
{
    public const byte PrefixValue = 0x00;
    public const byte PrefixDelta = 0x80;
    public const byte PrefixName = 0x81;
    public const byte PrefixInlineType = 0x82;
    public const byte PrefixNull = 0xFF;

    // fast kinds: how a schema's values can be handled without the general path
    internal const int KindGeneral = 0, KindPrim = 1, KindAtomic = 2, KindValueStruct = 3;

    /// <summary>The fixed-size primitives Python reads with <c>struct</c> (its <c>_STRUCTS</c>).</summary>
    internal static bool IsPrim(int index) => index is >= Predefined.SByte and <= Predefined.UInt64
        or Predefined.Single or Predefined.Double or Predefined.TimeSpan;

    /// <summary>KindPrim fixed-size primitive, KindAtomic other plain atomic, KindValueStruct value-type composite,
    /// KindGeneral anything else (proxies, nullables, polymorphic, shared or named values, collections).</summary>
    internal static int FastKind(TypeModel model, Schema s)
    {
        int k = s.FastKind;
        if (k >= 0) return k;
        if (s is AtomicSchema a)
        {
            if (a.IsProxy || (a.Flags & (TypeFlags.Polymorphic | TypeFlags.SharedReference | TypeFlags.NamedType)) != 0)
                k = KindGeneral;
            else
                k = IsPrim(a.Index) ? KindPrim : KindAtomic;
        }
        else if (s is CompositeSchema && model.ParseAsValueType(s))
        {
            k = KindValueStruct;
        }
        else
        {
            k = KindGeneral;
        }
        s.FastKind = k;
        return k;
    }

    /// <summary>(name, schema, serializer flags, optional, offset) per member of <paramref name="s"/> read with
    /// <paramref name="parent"/> flags (cached).</summary>
    internal static MemberPlan[] StructPlan(TypeModel model, CompositeSchema s, int parent)
    {
        if (!s.Plans.TryGetValue(parent, out var plan))
        {
            plan = new MemberPlan[s.Members.Count];
            for (int i = 0; i < plan.Length; i++)
            {
                var m = s.Members[i];
                plan[i] = new MemberPlan(m.Name, model.Schema(m.Schema), MemberFlags(model, m, parent),
                    (m.Flags & SerializerFlags.Optional) != 0, m.Offset);
            }
            s.Plans[parent] = plan;
        }
        return plan;
    }

    public static int MemberFlags(TypeModel model, Member m, int parent)
    {
        int f = m.Flags | TypeModel.ToSerializerFlags(model.Schema(m.Schema).Flags);
        if ((f & SerializerFlags.TransferFlags) != 0) f |= TypeModel.Transfer(parent);
        if ((f & SerializerFlags.CopyFlags) != 0) f |= parent;
        return f;
    }

    public static int SchemaFlags(Schema s, int parent)
    {
        if ((s.Flags & TypeFlags.CopyFlags) != 0) return parent | TypeModel.ToSerializerFlags(s.Flags);
        return TypeModel.Transfer(parent) | TypeModel.ToSerializerFlags(s.Flags);
    }

    internal static int BlittableSize(Schema s) => s switch
    {
        CompositeSchema c => c.Size,
        AtomicSchema a when a.Index < Predefined.FirstExplicit =>
            Predefined.PrimitiveSize(a.Index) is var p && p >= 0 ? p : a.Size,
        AtomicSchema a => a.Size,
        _ => -1,
    };

    /// <summary>Byte mask (1 = padding) of a blittable composite, or null when members cover every byte.</summary>
    internal static byte[]? PaddingMask(TypeModel model, CompositeSchema s)
    {
        if (s.PaddingDone) return s.PaddingMask;
        byte[]? result = null;
        var covered = new byte[Math.Max(s.Size, 0)];
        bool unknown = false;
        foreach (var mem in s.Members)
        {
            var ms = model.Schema(mem.Schema);
            int size = BlittableSize(ms);
            if (size < 0)
            {
                unknown = true;
                break;
            }
            var sub = ms is CompositeSchema cs ? PaddingMask(model, cs) : null;
            for (int k = 0; k < size; k++)
            {
                int at = mem.Offset + k;
                if (at >= 0 && at < covered.Length && !(sub is not null && k < sub.Length && sub[k] != 0))
                    covered[at] = 1;
            }
        }
        if (!unknown)
        {
            var mask = new byte[covered.Length];
            bool any = false;
            for (int i = 0; i < mask.Length; i++)
            {
                mask[i] = covered[i] != 0 ? (byte)0 : (byte)1;
                any |= mask[i] != 0;
            }
            if (any) result = mask;
        }
        s.PaddingMask = result;
        s.PaddingDone = true;
        return result;
    }

    /// <summary>Predefined atomics (strings, primitives) are never shared references; unknown/game types may be.</summary>
    internal static bool AllowsShared(Schema s) => !(s is AtomicSchema && s.Index < Predefined.FirstExplicit);

    /// <summary>Python's repr of a list of strings, for messages: <c>['A', 'B']</c>.</summary>
    internal static string ReprList(IEnumerable<string> items) =>
        "[" + string.Join(", ", items.Select(Json.PyJson.ReprString)) + "]";

    /// <summary>Roughly Python's repr of a value, for messages.</summary>
    internal static string Describe(object? v) => v switch
    {
        null => "None",
        string s => Json.PyJson.ReprString(s),
        char c => Json.PyJson.ReprString(c.ToString()),
        bool b => b ? "True" : "False",
        double d => Json.PyJson.FloatRepr(d),
        float f => Json.PyJson.FloatRepr(f),
        IFormattable fm => fm.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString() ?? v.GetType().Name,
    };

    internal static string TypeNameOf(object? v) => v?.GetType().Name ?? "NoneType";
}

/// <summary>Reads a chunk payload into a value tree. <c>trackPath</c> records the member path for error messages; it
/// costs time on large files, so callers decode without it and re-run with it only to explain a failure
/// (see <see cref="Document.Decode"/>).</summary>
public sealed class Decoder
{
    private readonly TypeModel _m;
    private readonly byte[] _d;
    private int _pos;
    private readonly List<string> _path = [];
    private readonly bool _track;

    public Decoder(TypeModel model, byte[] data, bool deltaEncoded = false, bool trackPath = true)
    {
        if (deltaEncoded) throw new CodecException("delta encoded chunks are not supported");
        _m = model;
        _d = data;
        _track = trackPath;
    }

    public int Position => _pos;

    // -- primitives --

    private CodecException Error(string msg)
    {
        string where = _track ? $" (path {(_path.Count > 0 ? string.Join('.', _path) : "$")})" : "";
        return new CodecException($"{msg} at offset {_pos}{where}");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Need(int n)
    {
        if (n < 0 || _pos > _d.Length - n) throw Error($"unexpected end of data (need {n} bytes)");
    }

    private byte U8()
    {
        Need(1);
        return _d[_pos++];
    }

    private byte Peek()
    {
        Need(1);
        return _d[_pos];
    }

    private int I32()
    {
        Need(4);
        int v = BinaryPrimitives.ReadInt32LittleEndian(_d.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    private int Compact() => FinishCompact(U8());

    /// <summary>A "compact" int: the high byte first (it doubles as the prefix), then the low three bytes.</summary>
    private int FinishCompact(byte first)
    {
        Need(3);
        uint v = _d[_pos] | ((uint)_d[_pos + 1] << 8) | ((uint)_d[_pos + 2] << 16) | ((uint)first << 24);
        _pos += 3;
        return unchecked((int)v);
    }

    private string StringBody()
    {
        int n = I32();
        if (n < 0 || n % 2 != 0) throw Error($"bad string byte length {n}");
        Need(n);
        var s = Utf16.Decode(_d.AsSpan(_pos, n));
        _pos += n;
        return s;
    }

    private byte[] Bytes(int n)
    {
        Need(n);
        var b = _d.AsSpan(_pos, n).ToArray();
        _pos += n;
        return b;
    }

    private object ReadPrim(int index)
    {
        int size = Predefined.PrimitiveSize(index is Predefined.TimeSpan ? Predefined.Int64 : index);
        Need(size);
        var s = _d.AsSpan(_pos, size);
        _pos += size;
        return index switch
        {
            Predefined.SByte => (sbyte)s[0],
            Predefined.Byte => s[0],
            Predefined.Int16 => BinaryPrimitives.ReadInt16LittleEndian(s),
            Predefined.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(s),
            Predefined.Int32 => Boxes.Int(BinaryPrimitives.ReadInt32LittleEndian(s)),
            Predefined.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(s),
            Predefined.Int64 or Predefined.TimeSpan => BinaryPrimitives.ReadInt64LittleEndian(s),
            Predefined.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(s),
            Predefined.Single => Boxes.Single(BinaryPrimitives.ReadSingleLittleEndian(s)),
            Predefined.Double => Boxes.Double(BinaryPrimitives.ReadDoubleLittleEndian(s)),
            _ => throw Error($"schema {index} is not a primitive"),
        };
    }

    // -- values --

    public object? ReadRoot(int schemaIndex)
    {
        var s = _m.Schema(schemaIndex);
        var v = ReadValue(s, TypeModel.ToSerializerFlags(s.Flags));
        if (_pos != _d.Length) throw Error($"{_d.Length - _pos} trailing bytes after root value");
        return v;
    }

    public object? ReadValue(Schema schema, int flags)
    {
        var m = _m;
        switch (Codec.FastKind(m, schema))
        {
            case Codec.KindPrim: return ReadPrim(schema.Index);
            case Codec.KindAtomic: return ReadAtomic(schema);
            case Codec.KindValueStruct: return ReadStruct((CompositeSchema)schema, flags);
        }
        var target = schema;
        if (schema is AtomicSchema { IsProxy: true })
        {
            target = m.FinalProxy(schema);
            if (m.IsNullable(schema) && (target.Flags & TypeFlags.ValueType) == 0 && Peek() != Codec.PrefixNull)
            {
                if (U8() != Codec.PrefixValue) throw Error("expected value prefix for nullable proxy");
            }
        }
        if (target is AtomicSchema
            && (target.Flags & (TypeFlags.Polymorphic | TypeFlags.SharedReference | TypeFlags.NamedType)) == 0)
            return ReadAtomic(schema);
        if (target is CompositeSchema vs && m.ParseAsValueType(target)) return ReadStruct(vs, flags);
        byte p = Peek();
        if (p == Codec.PrefixNull)
        {
            _pos++;
            return null;
        }
        if (p == Codec.PrefixName)
        {
            _pos++;
            var nop = m.NameOrProxy(target);
            return new Name(nop is not null ? ReadAtomic(nop) : I32());
        }
        int? polyType = null;
        if ((flags & SerializerFlags.Polymorphic) != 0)
        {
            if (p == Codec.PrefixInlineType) throw Error("in-line type names are not supported");
            int idx = Compact();
            if (idx == 0) throw Error("null schema index for polymorphic value");
            schema = target = m.Schema(idx);
            polyType = idx;
        }
        int? objectId = null;
        if ((flags & SerializerFlags.SharedReference) != 0 && Codec.AllowsShared(target)) objectId = Compact();
        byte prefix = m.ParseAsValueType(target) ? Codec.PrefixValue : U8();
        if (!((prefix & 0x80) == 0 || prefix is Codec.PrefixDelta or Codec.PrefixName or Codec.PrefixNull))
            throw Error($"invalid prefix 0x{prefix:x}");
        flags |= TypeModel.ToSerializerFlags(target.Flags);
        if ((flags & SerializerFlags.Polymorphic) != 0 && schema is AtomicSchema { IsProxy: true })
            return new Boxed(schema.Index, ReadValue(m.FinalProxy(schema), 0), objectId);
        if (prefix == Codec.PrefixDelta) throw Error("delta encoded value");
        if (target is CompositeSchema cs)
        {
            if (prefix != Codec.PrefixValue) throw Error($"prefix 0x{prefix:x} is not valid for a structured object");
            var obj = ReadStruct(cs, flags);
            obj.ObjectId = objectId;
            return obj;
        }
        if (target is AtomicSchema)
        {
            var v = ReadAtomic(schema);
            return polyType is not null || objectId is not null ? new Boxed(polyType, v, objectId) : v;
        }
        var coll = ReadCollection(target, prefix, flags, objectId);
        return polyType is not null ? new Boxed(polyType, coll) : coll;
    }

    public Obj ReadStruct(CompositeSchema s, int flags)
    {
        var plan = Codec.StructPlan(_m, s, flags);
        int start = _pos;
        bool blit = (s.Flags & TypeFlags.DiskBlittable) != 0;
        var names = s.MemberNameArray;
        var values = new object?[plan.Length];
        string[]? ownKeys = null;
        // duplicate member names: a plain object filled member by member, one value per name like Python's dict
        Obj? slow = s.UniqueNames ? null : new Obj(s.Index);
        int count = 0;
        for (int i = 0; i < plan.Length; i++)
        {
            ref readonly var mp = ref plan[i];
            if (blit) _pos = start + mp.Offset;
            if (mp.Optional && U8() == 0)
            {
                if (ownKeys is null && slow is null)
                {
                    // an absent member: from here on the keys are this object's own
                    ownKeys = new string[plan.Length];
                    names.AsSpan(0, count).CopyTo(ownKeys);
                }
                continue;
            }
            if (_track) _path.Add(mp.Name);
            var v = ReadValue(mp.Schema, mp.Flags);
            if (_track) _path.RemoveAt(_path.Count - 1);
            if (slow is not null)
            {
                slow[mp.Name] = v;
                continue;
            }
            if (ownKeys is not null) ownKeys[count] = mp.Name;
            values[count++] = v;
        }
        var obj = slow ?? new Obj(s.Index, ownKeys ?? names, values, count, sharedKeys: ownKeys is null);
        if (blit)
        {
            _pos = start;
            Need(s.Size);
            _pos = start + s.Size;
            var mask = Codec.PaddingMask(_m, s);
            if (mask is not null)
            {
                var raw = _d.AsSpan(start, s.Size);
                for (int i = 0; i < raw.Length; i++)
                {
                    if (raw[i] != 0 && mask[i] != 0)
                    {
                        obj.Pad = raw.ToArray();
                        break;
                    }
                }
            }
        }
        return obj;
    }

    private object ReadCollection(Schema s, byte prefix, int flags, int? objectId)
    {
        int n = FinishCompact(prefix);
        if (n < 0) throw Error($"negative collection length {n}");
        if (s is DictSchema ds)
        {
            var ks = _m.Schema(ds.Key);
            var vs = _m.Schema(ds.Value);
            int vflags = Codec.SchemaFlags(vs, flags);
            var outPairs = new Pairs(objectId);
            outPairs.Capacity = Math.Clamp(_d.Length - _pos, 0, n);
            for (int i = 0; i < n; i++)
            {
                if (_track) _path.Add($"[{i}]");
                var k = ReadValue(ks, 0);
                outPairs.Add(new KeyValuePair<object?, object?>(k, ReadValue(vs, vflags)));
                if (_track) _path.RemoveAt(_path.Count - 1);
            }
            return outPairs;
        }
        int element = s switch
        {
            ListSchema l => l.Element,
            SetSchema st => st.Element,
            _ => throw Error($"unexpected schema kind {s.Kind}"),
        };
        var es = _m.Schema(element);
        if (es.Index == Predefined.Byte && objectId is null) return Bytes(n);
        int eflags = Codec.SchemaFlags(es, flags);
        // n comes from the file: never trust it for an allocation bigger than the bytes left
        int cap = Math.Clamp(_d.Length - _pos, 0, n);
        List<object?> items = objectId is not null ? new Lst(objectId) { Capacity = cap } : new List<object?>(cap);
        for (int i = 0; i < n; i++)
        {
            if (_track) _path.Add($"[{i}]");
            items.Add(ReadValue(es, eflags));
            if (_track) _path.RemoveAt(_path.Count - 1);
        }
        return items;
    }

    public object? ReadAtomic(Schema s)
    {
        if (s is not AtomicSchema a)
            throw Error($"expected an atomic schema, got {s.Kind} {_m.SchemaDisplay(s.Index)}");
        if (a.IsProxy) return ReadAtomic(_m.Schema(a.Proxy));
        int i = a.Index;
        if (Codec.IsPrim(i)) return ReadPrim(i);
        switch (i)
        {
            case Predefined.Bool:
            {
                byte b = U8();
                if (b > 1) throw Error($"bool byte {b}");
                return b == 1 ? Boxes.True : Boxes.False;
            }
            case Predefined.String:
            case Predefined.DateTime:
            {
                byte p = U8();
                if (p == Codec.PrefixNull) return null;
                if (p != Codec.PrefixValue) throw Error($"bad string prefix 0x{p:x}");
                return StringBody();
            }
            case Predefined.Guid:
            {
                Need(16);
                var g = new Guid(_d.AsSpan(_pos, 16));
                _pos += 16;
                return g;
            }
            case Predefined.Char:
            {
                Need(2);
                char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(_d.AsSpan(_pos));
                _pos += 2;
                return c;
            }
            case Predefined.Decimal:
                return new Raw(Bytes(16));
            case Predefined.Type:
            {
                byte p = U8();
                if (p == Codec.PrefixNull) return null;
                if (p == Codec.PrefixInlineType) throw Error("in-line type names are not supported");
                return new TypeRef(FinishCompact(p));
            }
        }
        if (i >= Predefined.NullableBase && i < Predefined.NullableBase + 64)
        {
            byte p = U8();
            if (p == Codec.PrefixNull) return null;
            return ReadAtomic(_m.Schema(i - Predefined.NullableBase));
        }
        if ((a.Flags & TypeFlags.DiskBlittable) != 0 && a.Size >= 0) return new Raw(Bytes(a.Size));
        throw Error($"cannot decode atomic type {_m.SchemaDisplay(i)} without its game serializer");
    }
}

/// <summary>Shared boxes for the most common scalars: a big save holds millions of zeros, ones and flags, and boxes
/// are immutable, so one of each is enough.</summary>
internal static class Boxes
{
    public static readonly object True = true, False = false;
    private static readonly object[] Ints = Enumerable.Range(-128, 1152).Select(i => (object)i).ToArray();
    private static readonly object SingleZero = 0f, SingleOne = 1f, DoubleZero = 0.0, DoubleOne = 1.0;

    public static object Int(int v) => (uint)(v + 128) < (uint)Ints.Length ? Ints[v + 128] : v;

    // by bits: -0.0 is not 0.0 here
    public static object Single(float v) => BitConverter.SingleToInt32Bits(v) switch
    {
        0 => SingleZero,
        0x3f800000 => SingleOne,
        _ => v,
    };

    public static object Double(double v) => BitConverter.DoubleToInt64Bits(v) switch
    {
        0 => DoubleZero,
        0x3ff0000000000000 => DoubleOne,
        _ => v,
    };
}

/// <summary>Writes a value tree back to a chunk payload, byte for byte what the decoder read.</summary>
public sealed class Encoder(TypeModel model)
{
    private readonly TypeModel _m = model;
    private readonly ByteWriter _out = new(1 << 16);
    private readonly List<string> _path = [];

    private CodecException Error(string msg) =>
        new($"{msg} (path {(_path.Count > 0 ? string.Join('.', _path) : "$")})");

    private void Compact(int v)
    {
        uint u = unchecked((uint)v);
        _out.U8((byte)(u >> 24));
        _out.U8((byte)u);
        _out.U8((byte)(u >> 8));
        _out.U8((byte)(u >> 16));
    }

    private void WriteString(object? v)
    {
        string? s = v switch
        {
            null => null,
            string str => str,
            char c => c.ToString(),
            _ => throw new InvalidCastException($"a string is needed, got {Codec.TypeNameOf(v)}"),
        };
        if (s is null)
        {
            _out.U8(Codec.PrefixNull);
            return;
        }
        _out.U8(Codec.PrefixValue);
        _out.I32(s.Length * 2);
        _out.Bytes(Utf16.Encode(s));
    }

    public byte[] WriteRoot(int schemaIndex, object? value)
    {
        var s = _m.Schema(schemaIndex);
        WriteValue(s, TypeModel.ToSerializerFlags(s.Flags), value);
        return _out.ToArray();
    }

    public void WriteValue(Schema schema, int flags, object? v)
    {
        var m = _m;
        switch (Codec.FastKind(m, schema))
        {
            case Codec.KindPrim:
                try
                {
                    WritePrim(schema.Index, v);
                }
                catch (Exception e) when (e is InvalidCastException or OverflowException)
                {
                    throw Error($"bad value {Codec.Describe(v)} for {m.SchemaDisplay(schema.Index)}: {e.Message}");
                }
                return;
            case Codec.KindAtomic:
                WriteAtomic(schema, v);
                return;
            case Codec.KindValueStruct:
                WriteStruct((CompositeSchema)schema, flags, v);
                return;
        }
        var target = schema;
        if (schema is AtomicSchema { IsProxy: true })
        {
            target = m.FinalProxy(schema);
            if (m.IsNullable(schema) && (target.Flags & TypeFlags.ValueType) == 0 && v is not null)
                _out.U8(Codec.PrefixValue);
        }
        if (target is AtomicSchema
            && (target.Flags & (TypeFlags.Polymorphic | TypeFlags.SharedReference | TypeFlags.NamedType)) == 0)
        {
            WriteAtomic(schema, v);
            return;
        }
        if (target is CompositeSchema vs && m.ParseAsValueType(target))
        {
            WriteStruct(vs, flags, v);
            return;
        }
        if (v is null)
        {
            _out.U8(Codec.PrefixNull);
            return;
        }
        if (v is Name n)
        {
            _out.U8(Codec.PrefixName);
            var nop = m.NameOrProxy(target);
            if (nop is not null)
            {
                WriteAtomic(nop, n.Value);
            }
            else
            {
                if (!VrbValues.TryInteger(n.Value, out var iv) || iv < int.MinValue || iv > int.MaxValue)
                    throw Error($"bad name value {Codec.Describe(n.Value)}: a 32 bit integer is needed");
                _out.I32((int)iv);
            }
            return;
        }
        int? objectId = (v as IHasObjectId)?.ObjectId;
        if ((flags & SerializerFlags.Polymorphic) != 0)
        {
            int? t = v switch
            {
                Obj o => o.Type,
                Boxed b => b.Type,
                _ => null,
            };
            if (t is null)
                throw Error($"polymorphic slot needs a typed value (Obj or Boxed), got {Codec.TypeNameOf(v)}");
            Compact(t.Value);
            schema = target = m.Schema(t.Value);
            if (v is Boxed bx && schema is not AtomicSchema { IsProxy: true }) v = bx.Value;
        }
        else if (v is Boxed bx)
        {
            v = bx.Value;
        }
        if ((flags & SerializerFlags.SharedReference) != 0 && Codec.AllowsShared(target))
        {
            if (objectId is null) throw Error("shared reference value is missing its object id");
            Compact(objectId.Value);
        }
        flags |= TypeModel.ToSerializerFlags(target.Flags);
        if ((flags & SerializerFlags.Polymorphic) != 0 && schema is AtomicSchema { IsProxy: true })
        {
            if (!m.ParseAsValueType(target)) _out.U8(Codec.PrefixValue);
            WriteValue(m.FinalProxy(schema), 0, v is Boxed b2 ? b2.Value : v);
            return;
        }
        if (target is CompositeSchema cs)
        {
            if (!m.ParseAsValueType(target)) _out.U8(Codec.PrefixValue);
            WriteStruct(cs, flags, v);
            return;
        }
        if (target is AtomicSchema)
        {
            if (!m.ParseAsValueType(target)) _out.U8(Codec.PrefixValue);
            WriteAtomic(schema, v);
            return;
        }
        WriteCollection(target, flags, v); // the length doubles as the prefix
    }

    public void WriteStruct(CompositeSchema s, int flags, object? v)
    {
        if (v is not IDictionary<string, object?> d)
            throw Error($"expected an object for {_m.SchemaDisplay(s.Index)}, got {Codec.TypeNameOf(v)}");
        bool blit = (s.Flags & TypeFlags.DiskBlittable) != 0;
        int start = _out.Length;
        if (blit)
        {
            var pad = (v as Obj)?.Pad;
            if (pad is not null && pad.Length == s.Size) _out.Bytes(pad);
            else _out.Zeros(s.Size);
        }
        var plan = Codec.StructPlan(_m, s, flags);
        var names = s.MemberNameArray;
        var obj = v as Obj;
        var known = s.MemberNames ??= new HashSet<string>(names, StringComparer.Ordinal);
        if (!AllKnown(d, known))
        {
            var unknown = d.Keys.Where(k => !known.Contains(k)).ToList();
            throw Error($"unknown member(s) {Codec.ReprList(unknown)} for {_m.SchemaDisplay(s.Index)}");
        }
        for (int i = 0; i < plan.Length; i++)
        {
            ref readonly var mp = ref plan[i];
            _path.Add(mp.Name);
            object? mv;
            bool present = obj is not null ? obj.TryGetAt(i, names, mp.Name, out mv) : d.TryGetValue(mp.Name, out mv);
            if (blit)
            {
                if (!present) throw Error($"missing required member '{mp.Name}'");
                // write at the end, then move the bytes into the member's slot (Python: a sub-encoder and a splice)
                int memStart = _out.Length;
                WriteValue(mp.Schema, mp.Flags, mv);
                int n = _out.Length - memStart;
                if (mp.Offset < 0 || mp.Offset + n > s.Size) throw Error("blittable struct overflow");
                _out.Written.Slice(memStart, n).CopyTo(_out.Written.Slice(start + mp.Offset, n));
                _out.Truncate(memStart);
            }
            else if (mp.Optional)
            {
                if (present)
                {
                    _out.U8(1);
                    WriteValue(mp.Schema, mp.Flags, mv);
                }
                else
                {
                    _out.U8(0);
                }
            }
            else
            {
                if (!present) throw Error($"missing required member '{mp.Name}'");
                WriteValue(mp.Schema, mp.Flags, mv);
            }
            _path.RemoveAt(_path.Count - 1);
        }
        if (blit && _out.Length != start + s.Size) throw Error("blittable struct overflow");
    }

    private void WriteCollection(Schema s, int flags, object? v)
    {
        if (s is DictSchema ds)
        {
            var items = ToPairs(v);
            Compact(items.Count);
            var ks = _m.Schema(ds.Key);
            var vs = _m.Schema(ds.Value);
            int vflags = Codec.SchemaFlags(vs, flags);
            for (int i = 0; i < items.Count; i++)
            {
                _path.Add($"[{i}]");
                WriteValue(ks, 0, items[i].Key);
                WriteValue(vs, vflags, items[i].Value);
                _path.RemoveAt(_path.Count - 1);
            }
            return;
        }
        int element = s switch
        {
            ListSchema l => l.Element,
            SetSchema st => st.Element,
            _ => throw Error($"unexpected schema kind {s.Kind}"),
        };
        var es = _m.Schema(element);
        if (v is byte[] bytes)
        {
            if (es.Index != Predefined.Byte) throw Error("bytes given for a non-byte collection");
            Compact(bytes.Length);
            _out.Bytes(bytes);
            return;
        }
        var list = ToList(v);
        Compact(list.Count);
        int eflags = Codec.SchemaFlags(es, flags);
        int idx = 0;
        foreach (var item in list)
        {
            _path.Add($"[{idx++}]");
            WriteValue(es, eflags, item);
            _path.RemoveAt(_path.Count - 1);
        }
    }

    private static bool AllKnown(IDictionary<string, object?> d, HashSet<string> known)
    {
        if (d is Obj o)
        {
            foreach (var k in o.KeySpan)
                if (!known.Contains(k)) return false;
            return true;
        }
        foreach (var k in d.Keys)
            if (!known.Contains(k)) return false;
        return true;
    }

    private IList ToList(object? v) => v switch
    {
        IList l => l,
        string => throw Error("expected a list, got a string"),
        IEnumerable e => e.Cast<object?>().ToList(),
        _ => throw Error($"expected a list, got {Codec.TypeNameOf(v)}"),
    };

    private IReadOnlyList<KeyValuePair<object?, object?>> ToPairs(object? v)
    {
        switch (v)
        {
            case Pairs p:
                return p;
            case IDictionary d:
            {
                var r = new List<KeyValuePair<object?, object?>>(d.Count);
                foreach (DictionaryEntry e in d) r.Add(new(e.Key, e.Value));
                return r;
            }
            case IEnumerable e when v is not string:
            {
                var r = new List<KeyValuePair<object?, object?>>();
                foreach (var item in e)
                {
                    r.Add(item switch
                    {
                        KeyValuePair<object?, object?> kv => kv,
                        ITuple { Length: 2 } t => new(t[0], t[1]),
                        IList { Count: 2 } l => new(l[0], l[1]),
                        _ => throw Error($"expected a (key, value) pair, got {Codec.TypeNameOf(item)}"),
                    });
                }
                return r;
            }
            default:
                throw Error($"expected a dictionary, got {Codec.TypeNameOf(v)}");
        }
    }

    public void WriteAtomic(Schema s, object? v)
    {
        if (s is not AtomicSchema a) throw Error($"expected an atomic schema, got {s.Kind}");
        if (a.IsProxy)
        {
            WriteAtomic(_m.Schema(a.Proxy), v);
            return;
        }
        int i = a.Index;
        try
        {
            if (Codec.IsPrim(i))
            {
                WritePrim(i, v);
                return;
            }
            switch (i)
            {
                case Predefined.Bool:
                    _out.U8(VrbValues.Truthy(v) ? (byte)1 : (byte)0);
                    return;
                case Predefined.String:
                case Predefined.DateTime:
                    WriteString(v);
                    return;
                case Predefined.Guid:
                {
                    var g = v switch
                    {
                        Guid gg => gg,
                        string str => PyUuid.Parse(str),
                        null => throw new InvalidCastException("a Guid is needed"),
                        _ => PyUuid.Parse(v.ToString() ?? ""),
                    };
                    Span<byte> b = stackalloc byte[16];
                    g.TryWriteBytes(b);
                    _out.Bytes(b);
                    return;
                }
                case Predefined.Char:
                {
                    char c = v switch
                    {
                        char ch => ch,
                        string { Length: 1 } str => str[0],
                        _ => throw new InvalidCastException("a single character is needed"),
                    };
                    _out.U8((byte)c);
                    _out.U8((byte)(c >> 8));
                    return;
                }
                case Predefined.Decimal:
                    // Python writes any length here; a decimal is always 16 bytes, anything else would corrupt the file
                    if (v is not Raw { Data.Length: 16 } raw) throw new InvalidCastException("16 raw bytes are needed");
                    _out.Bytes(raw.Data);
                    return;
                case Predefined.Type:
                    if (v is null) _out.U8(Codec.PrefixNull);
                    else if (v is TypeRef tr) Compact(tr.Name);
                    else throw new InvalidCastException("a TypeRef is needed");
                    return;
            }
            if (i >= Predefined.NullableBase && i < Predefined.NullableBase + 64)
            {
                if (v is null)
                {
                    _out.U8(Codec.PrefixNull);
                }
                else
                {
                    _out.U8(Codec.PrefixValue);
                    WriteAtomic(_m.Schema(i - Predefined.NullableBase), v);
                }
                return;
            }
            if ((a.Flags & TypeFlags.DiskBlittable) != 0 && a.Size >= 0)
            {
                if (v is not Raw r || r.Data.Length != a.Size)
                    throw Error($"expected {a.Size} raw bytes for {_m.SchemaDisplay(i)}");
                _out.Bytes(r.Data);
                return;
            }
            throw Error($"cannot encode atomic type {_m.SchemaDisplay(i)}");
        }
        catch (Exception e) when (e is InvalidCastException or OverflowException or FormatException)
        {
            throw Error($"bad value {Codec.Describe(v)} for {_m.SchemaDisplay(i)}: {e.Message}");
        }
    }

    /// <summary>A fixed-size primitive. Any integer that fits goes in an integer slot and any number in a float slot,
    /// as <c>struct.pack</c> allows.</summary>
    private void WritePrim(int index, object? v)
    {
        switch (index)
        {
            case Predefined.Int32 when v is int iv:
                _out.I32(iv);
                return;
            case Predefined.Single when v is float fv:
                _out.I32(BitConverter.SingleToInt32Bits(fv));
                return;
            case Predefined.Single:
            {
                double d = ToDouble(v);
                float f = (float)d;
                if (float.IsInfinity(f) && !double.IsInfinity(d)) throw new OverflowException("float too large to pack with f format");
                _out.I32(BitConverter.SingleToInt32Bits(f));
                return;
            }
            case Predefined.Double:
            {
                long bits = BitConverter.DoubleToInt64Bits(ToDouble(v));
                _out.I32((int)bits);
                _out.I32((int)(bits >> 32));
                return;
            }
        }
        var n = ToInteger(v);
        switch (index)
        {
            case Predefined.SByte: _out.U8(unchecked((byte)(sbyte)Fit(n, sbyte.MinValue, sbyte.MaxValue))); return;
            case Predefined.Byte: _out.U8((byte)Fit(n, byte.MinValue, byte.MaxValue)); return;
            case Predefined.Int16: _out.U16(unchecked((ushort)(short)Fit(n, short.MinValue, short.MaxValue))); return;
            case Predefined.UInt16: _out.U16((ushort)Fit(n, ushort.MinValue, ushort.MaxValue)); return;
            case Predefined.Int32: _out.I32((int)Fit(n, int.MinValue, int.MaxValue)); return;
            case Predefined.UInt32: _out.I32(unchecked((int)(uint)Fit(n, uint.MinValue, uint.MaxValue))); return;
            case Predefined.Int64:
            case Predefined.TimeSpan:
            {
                long l = (long)Fit(n, long.MinValue, long.MaxValue);
                _out.I32((int)l);
                _out.I32((int)(l >> 32));
                return;
            }
            case Predefined.UInt64:
            {
                ulong u = (ulong)Fit(n, ulong.MinValue, ulong.MaxValue);
                _out.I32(unchecked((int)u));
                _out.I32(unchecked((int)(u >> 32)));
                return;
            }
            default:
                throw Error($"schema {index} is not a primitive");
        }
    }

    private static BigInteger ToInteger(object? v)
    {
        if (VrbValues.TryInteger(v, out var n)) return n;
        if (v is bool b) return b ? 1 : 0;
        throw new InvalidCastException($"required argument is not an integer ({Codec.TypeNameOf(v)})");
    }

    private static BigInteger Fit(BigInteger n, BigInteger min, BigInteger max) =>
        n >= min && n <= max ? n : throw new OverflowException($"argument out of range ({min} <= number <= {max})");

    private static double ToDouble(object? v) => v switch
    {
        double d => d,
        float f => f,
        bool b => b ? 1 : 0,
        _ when VrbValues.TryInteger(v, out var n) => (double)n,
        _ => throw new InvalidCastException($"required argument is not a float ({Codec.TypeNameOf(v)})"),
    };
}

/// <summary>Python's <c>uuid.UUID(str)</c> parsing: braces, "urn:uuid:" and hyphens anywhere are allowed.</summary>
internal static class PyUuid
{
    public static Guid Parse(string s)
    {
        var hex = s.Replace("urn:", "").Replace("uuid:", "").Trim('{', '}').Replace("-", "");
        if (hex.Length != 32 || !Guid.TryParseExact(hex, "N", out var g))
            throw new FormatException("badly formed hexadecimal UUID string");
        return g;
    }
}
