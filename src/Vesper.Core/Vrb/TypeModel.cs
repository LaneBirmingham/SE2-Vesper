using System.Buffers.Binary;
using System.Text;

namespace Vesper.Core.Vrb;

// Self-describing type table of a VR3B archive. Python: se2_vesper/vrb/typemodel.py.
//
// Mirrors TypeModelReader / TypeModelWriter / ReflectedTypeModel from VRage.Library. Indices below 512 refer to
// predefined (built-in .NET) types; explicit names and schemas start at 512.

/// <summary>SerializableTypeFlags (per type). Python: <c>TF_*</c>.</summary>
public static class TypeFlags
{
    public const int Polymorphic = 0x01;
    public const int SharedReference = 0x02;
    public const int ValueType = 0x04;
    public const int KeyType = 0x08;
    public const int DiskBlittable = 0x10;
    public const int NamedType = 0x20;
    public const int HumanReadable = 0x40;
    public const int CopyFlags = 0x80;
}

/// <summary>SerializerFlags (per member / call site). Python: <c>SF_*</c>.</summary>
public static class SerializerFlags
{
    public const int Polymorphic = 0x01;
    public const int NestedPolymorphic = 0x02;
    public const int NestedNestedPolymorphic = 0x04;
    public const int SharedReference = 0x08;
    public const int NestedSharedReference = 0x10;
    public const int NestedNestedSharedReference = 0x20;
    public const int Optional = 0x40;
    public const int CopyFlags = 0x80;
    public const int TransferFlags = 0x100;
    public const int PolyMask = 0x07;
    public const int SharedMask = 0x38;
    public const int CompositeMask = PolyMask | SharedMask;
}

/// <summary>Indices of the predefined types. Python: <c>P_*</c>, <c>ARRAY_BASE</c>, <c>NULLABLE_BASE</c>,
/// <c>FIRST_EXPLICIT</c>.</summary>
public static class Predefined
{
    public const int Object = 1, String = 2, Type = 3, Bool = 4, Char = 5, SByte = 6, Byte = 7;
    public const int Int16 = 8, UInt16 = 9, Int32 = 10, UInt32 = 11, Int64 = 12, UInt64 = 13;
    public const int Single = 15, Double = 16, Decimal = 17, Array = 18, Enum = 19;
    public const int Nullable = 20, List = 21, HashSet = 22, Dictionary = 23, KeyValuePair = 24;
    public const int Guid = 25, DateTime = 26, TimeSpan = 27;
    public const int ArrayBase = 64, NullableBase = 128;
    public const int FirstExplicit = 512;

    internal static readonly string?[] BaseNames =
    [
        null, "System.Object", "System.String", "System.Type", "System.Boolean", "System.Char", "System.SByte",
        "System.Byte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64",
        "System.UInt64", null, "System.Single", "System.Double", "System.Decimal", "System.Array", "System.Enum",
        "System.Nullable`1", "System.Collections.Generic.List`1", "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.KeyValuePair`2", "System.Guid",
        "System.DateTime", "System.TimeSpan",
    ];

    internal static bool IsValueType(int i) => i is >= 4 and <= 13 or 15 or 16 or 17 or 25 or 26 or 27;

    internal static int GenericArity(int i) => i switch { 20 or 21 or 22 => 1, 23 or 24 => 2, _ => 0 };

    /// <summary>Byte size of the fixed-size primitives (Python: <c>PRIMITIVE_SIZES</c>), -1 for the others.</summary>
    public static int PrimitiveSize(int i) => i switch
    {
        Bool or SByte or Byte => 1,
        Char or Int16 or UInt16 => 2,
        Int32 or UInt32 or Single => 4,
        Int64 or UInt64 or Double => 8,
        Decimal or Guid => 16,
        _ => -1,
    };

    internal static TypeName? Name(int i)
    {
        if (i >= 0 && i < BaseNames.Length)
        {
            var n = BaseNames[i];
            return n is null ? null : new SimpleName(n, IsValueType(i) ? 1 : 0, GenericArity(i));
        }
        if (i >= ArrayBase && i < ArrayBase + BaseNames.Length && BaseNames[i - ArrayBase] is not null)
            return new ArrayName(i - ArrayBase, 1);
        int j = i - NullableBase;
        if (j >= 0 && j < BaseNames.Length && IsValueType(j))
            return new GenericName(Nullable, [j]);
        return null;
    }
}

// --- Names ------------------------------------------------------------------------------------

/// <summary>A type name entry: <see cref="SimpleName"/>, <see cref="ArrayName"/> or <see cref="GenericName"/>.</summary>
public abstract record TypeName;

/// <param name="Kind">NamedTypeInfo.SpecialKind: 0 object, 1 value type, 2 interface, 3 delegate.</param>
public sealed record SimpleName(string FullName, int Kind = 0, int Arity = 0) : TypeName;

/// <param name="Element">NameIndex of the element type.</param>
public sealed record ArrayName(int Element, int Rank = 1) : TypeName;

/// <param name="Definition">NameIndex of the generic definition.</param>
/// <param name="Arguments">NameIndex per type argument.</param>
public sealed record GenericName(int Definition, int[] Arguments) : TypeName
{
    public bool Equals(GenericName? other) =>
        other is not null && other.Definition == Definition && other.Arguments.AsSpan().SequenceEqual(Arguments);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Definition);
        foreach (var a in Arguments) h.Add(a);
        return h.ToHashCode();
    }
}

// --- Schemas ----------------------------------------------------------------------------------

/// <summary>A member of a composite schema.</summary>
public sealed class Member(string name, int flags, int offset, int schema)
{
    public string Name { get; } = name;
    /// <summary>SerializerFlags.</summary>
    public int Flags { get; } = flags;
    /// <summary>-1 unless the owning composite is disk blittable.</summary>
    public int Offset { get; } = offset;
    /// <summary>SchemaIndex.</summary>
    public int Schema { get; } = schema;

    public override string ToString() => $"Member {Name} (schema {Schema}, flags {Flags:x})";
}

/// <summary>A schema entry. <see cref="Index"/> is its SchemaIndex, <see cref="Name"/> its NameIndex.</summary>
public abstract class Schema(int index, int name)
{
    public int Index { get; } = index;
    public int Name { get; } = name;
    /// <summary>"atomic", "composite", "list", "set" or "dict".</summary>
    public abstract string Kind { get; }
    /// <summary>SerializableTypeFlags (0 for collections).</summary>
    public virtual int Flags => 0;

    // Per-schema answers the codec needs on every value (Python keeps them in dicts on the model). A schema belongs to
    // one model and is never changed after it is built, so they can live on the schema itself.
    internal int FastKind = -1;
    internal sbyte NullableCache = -1, ValueTypeCache = -1;

    public override string ToString() => $"{Kind} schema {Index} (name {Name})";
}

public sealed class AtomicSchema(int index, int name, int flags = 0, int proxy = 0, int size = -1) : Schema(index, name)
{
    public override string Kind => "atomic";
    public override int Flags { get; } = flags;
    /// <summary>SchemaIndex of the name/proxy type, 0 when none.</summary>
    public int Proxy { get; } = proxy;
    public int Size { get; } = size;
    public bool IsProxy => Proxy != 0 && (Flags & TypeFlags.NamedType) == 0;
}

public sealed class CompositeSchema(int index, int name, int flags = 0, int nameSchema = 0, int size = -1,
    List<Member>? members = null) : Schema(index, name)
{
    public override string Kind => "composite";
    public override int Flags { get; } = flags;
    /// <summary>SchemaIndex used when serialized by name.</summary>
    public int NameSchema { get; } = nameSchema;
    public int Size { get; } = size;
    public List<Member> Members { get; } = members ?? [];

    /// <summary>The member called <paramref name="name"/>, or null (Python: <c>member</c>).</summary>
    public Member? FindMember(string name)
    {
        foreach (var m in Members)
            if (m.Name == name) return m;
        return null;
    }

    // codec caches: member plans per parent flags, member names, the padding mask of a blittable struct
    internal readonly Dictionary<int, MemberPlan[]> Plans = [];
    internal HashSet<string>? MemberNames;
    private string[]? _memberNameArray;
    private bool? _uniqueNames;

    /// <summary>Member names in order; decoded objects share this array as their keys.</summary>
    internal string[] MemberNameArray => _memberNameArray ??= Members.Select(m => m.Name).ToArray();

    /// <summary>No two members share a name (when they do, a Python dict keeps one value for both).</summary>
    internal bool UniqueNames => _uniqueNames ??= MemberNameArray.Distinct(StringComparer.Ordinal).Count() == Members.Count;
    internal bool PaddingDone;
    internal byte[]? PaddingMask;
}

public sealed class ListSchema(int index, int name, int element) : Schema(index, name)
{
    public override string Kind => "list";
    public int Element { get; } = element;
}

public sealed class SetSchema(int index, int name, int element) : Schema(index, name)
{
    public override string Kind => "set";
    public int Element { get; } = element;
}

public sealed class DictSchema(int index, int name, int key, int value) : Schema(index, name)
{
    public override string Kind => "dict";
    public int Key { get; } = key;
    public int Value { get; } = value;
}

/// <summary>A broken type table or a bad schema/name index (Python: <c>TypeModelError</c>).</summary>
public class TypeModelException(string message) : Exception(message);

/// <summary>Names and schemas of one archive, plus helpers to resolve and extend them.</summary>
public sealed class TypeModel
{
    public const int FirstExplicit = Predefined.FirstExplicit;

    public List<TypeName> Names { get; }
    public List<Schema> Schemas { get; }

    private readonly Dictionary<int, Schema> _predefSchemas = [];
    private readonly Dictionary<string, int> _byDisplay = new(StringComparer.Ordinal);

    public TypeModel(List<TypeName>? names = null, List<Schema>? schemas = null)
    {
        Names = names ?? [];
        Schemas = schemas ?? [];
        Reindex();
    }

    // -- flags --

    /// <summary>The serializer flags a type's own flags imply (Python: <c>to_serializer_flags</c>).</summary>
    public static int ToSerializerFlags(int typeFlags)
    {
        int f = 0;
        if ((typeFlags & TypeFlags.Polymorphic) != 0) f |= SerializerFlags.Polymorphic;
        if ((typeFlags & TypeFlags.SharedReference) != 0) f |= SerializerFlags.SharedReference;
        if ((typeFlags & TypeFlags.CopyFlags) != 0) f |= SerializerFlags.CopyFlags;
        return f;
    }

    /// <summary>Shifts the 'nested' polymorphic/shared-reference bits down one level
    /// (SerializerEnumExtensions.Transfer; Python: <c>transfer</c>).</summary>
    public static int Transfer(int flags)
    {
        flags &= ~SerializerFlags.Optional;
        return (flags & ~SerializerFlags.CompositeMask) | ((flags & SerializerFlags.PolyMask) >> 1)
            | (((flags & SerializerFlags.SharedMask) >> 4) << 3);
    }

    // -- parsing / serialization --

    private ref struct Reader(ReadOnlySpan<byte> buf)
    {
        private readonly ReadOnlySpan<byte> _buf = buf;
        public int Pos;
        public readonly int Length => _buf.Length;

        private ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || Pos + (long)n > _buf.Length) throw new TypeModelException($"type table truncated at offset {Pos}");
            var s = _buf.Slice(Pos, n);
            Pos += n;
            return s;
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        public string String()
        {
            int n = I32();
            if (n % 2 != 0) throw new TypeModelException($"odd string byte length {n} at offset {Pos}");
            return Utf16.Decode(Take(n));
        }
    }

    public static TypeModel Parse(ReadOnlySpan<byte> buf)
    {
        var r = new Reader(buf);
        int nameCount = r.I32(), schemaCount = r.I32();
        if (nameCount < 0 || schemaCount < 0) throw new TypeModelException("negative type table counts");
        var names = new List<TypeName>(Math.Min(nameCount, buf.Length));
        for (int i = 0; i < nameCount; i++)
        {
            byte k = r.U8();
            switch ((char)k)
            {
                case 'N':
                {
                    int kind = r.U8(), arity = r.U8();
                    names.Add(new SimpleName(r.String(), kind, arity));
                    break;
                }
                case 'A':
                {
                    int el = r.I32();
                    names.Add(new ArrayName(el, r.U8()));
                    break;
                }
                case 'G':
                {
                    int d = r.I32();
                    var args = new int[r.U8()];
                    for (int a = 0; a < args.Length; a++) args[a] = r.I32();
                    names.Add(new GenericName(d, args));
                    break;
                }
                default:
                    throw new TypeModelException($"unknown name entry kind 0x{k:x}");
            }
        }
        var schemas = new List<Schema>(Math.Min(schemaCount, buf.Length));
        for (int j = 0; j < schemaCount; j++)
        {
            int idx = FirstExplicit + j;
            byte k = r.U8();
            switch ((char)k)
            {
                case 'T':
                {
                    int nm = r.I32(), fl = r.U8(), proxy = r.I32();
                    int size = (fl & TypeFlags.DiskBlittable) != 0 ? r.I32() : -1;
                    schemas.Add(new AtomicSchema(idx, nm, fl, proxy, size));
                    break;
                }
                case 'C':
                {
                    int nm = r.I32(), fl = r.U8();
                    int nsch = (fl & TypeFlags.NamedType) != 0 ? r.I32() : 0;
                    bool blit = (fl & TypeFlags.DiskBlittable) != 0;
                    int size = blit ? r.I32() : -1;
                    int count = r.U16();
                    var members = new List<Member>(count);
                    for (int m = 0; m < count; m++)
                    {
                        string mn = r.String();
                        int mf = r.I32();
                        int mo = blit ? r.I32() : -1;
                        members.Add(new Member(mn, mf, mo, r.I32()));
                    }
                    schemas.Add(new CompositeSchema(idx, nm, fl, nsch, size, members));
                    break;
                }
                case 'D':
                {
                    int nm = r.I32(), key = r.I32(), val = r.I32();
                    schemas.Add(new DictSchema(idx, nm, key, val));
                    break;
                }
                case 'L':
                {
                    int nm = r.I32(), el = r.I32();
                    schemas.Add(new ListSchema(idx, nm, el));
                    break;
                }
                case 'S':
                {
                    int nm = r.I32(), el = r.I32();
                    schemas.Add(new SetSchema(idx, nm, el));
                    break;
                }
                default:
                    throw new TypeModelException($"unknown schema entry kind 0x{k:x}");
            }
        }
        if (r.Pos != r.Length) throw new TypeModelException($"type table has {r.Length - r.Pos} trailing bytes");
        return new TypeModel(names, schemas);
    }

    public byte[] Serialize()
    {
        var w = new ByteWriter(4096);
        w.I32(Names.Count);
        w.I32(Schemas.Count);
        foreach (var n in Names)
        {
            switch (n)
            {
                case SimpleName s:
                    w.U8((byte)'N');
                    w.U8((byte)s.Kind);
                    w.U8((byte)s.Arity);
                    WriteString(w, s.FullName);
                    break;
                case ArrayName a:
                    w.U8((byte)'A');
                    w.I32(a.Element);
                    w.U8((byte)a.Rank);
                    break;
                case GenericName g:
                    w.U8((byte)'G');
                    w.I32(g.Definition);
                    w.U8((byte)g.Arguments.Length);
                    foreach (var a in g.Arguments) w.I32(a);
                    break;
            }
        }
        foreach (var s in Schemas)
        {
            switch (s)
            {
                case AtomicSchema a:
                    w.U8((byte)'T');
                    w.I32(a.Name);
                    w.U8((byte)a.Flags);
                    w.I32(a.Proxy);
                    if ((a.Flags & TypeFlags.DiskBlittable) != 0) w.I32(a.Size);
                    break;
                case CompositeSchema c:
                    w.U8((byte)'C');
                    w.I32(c.Name);
                    w.U8((byte)c.Flags);
                    if ((c.Flags & TypeFlags.NamedType) != 0) w.I32(c.NameSchema);
                    bool blit = (c.Flags & TypeFlags.DiskBlittable) != 0;
                    if (blit) w.I32(c.Size);
                    w.U16((ushort)c.Members.Count);
                    foreach (var m in c.Members)
                    {
                        WriteString(w, m.Name);
                        w.I32(m.Flags);
                        if (blit) w.I32(m.Offset);
                        w.I32(m.Schema);
                    }
                    break;
                case DictSchema d:
                    w.U8((byte)'D');
                    w.I32(d.Name);
                    w.I32(d.Key);
                    w.I32(d.Value);
                    break;
                case ListSchema l:
                    w.U8((byte)'L');
                    w.I32(l.Name);
                    w.I32(l.Element);
                    break;
                case SetSchema st:
                    w.U8((byte)'S');
                    w.I32(st.Name);
                    w.I32(st.Element);
                    break;
            }
        }
        return w.ToArray();
    }

    private static void WriteString(ByteWriter w, string s)
    {
        w.I32(s.Length * 2);
        w.Bytes(Utf16.Encode(s));
    }

    // -- lookup --

    private void Reindex()
    {
        _byDisplay.Clear();
        foreach (var s in Schemas) _byDisplay.TryAdd(DisplayName(s.Name), s.Index);
    }

    /// <summary>The type name at a NameIndex, null for an empty predefined slot (Python: <c>name</c>).</summary>
    public TypeName? GetName(int index)
    {
        if (index < FirstExplicit) return Predefined.Name(index);
        int i = index - FirstExplicit;
        if (i >= Names.Count) throw new TypeModelException($"name index {index} out of range");
        return Names[i];
    }

    /// <summary>Readable type name, e.g. <c>Game2:Keen...ToolbarActionTile</c> or <c>System.Nullable&lt;System.Int32&gt;</c>.</summary>
    public string DisplayName(int index)
    {
        var n = GetName(index);
        switch (n)
        {
            case null:
                return $"<name {index}>";
            case SimpleName s:
                return s.FullName;
            case ArrayName a:
                return DisplayName(a.Element) + (a.Rank == 1 ? "[]" : "[" + new string(',', a.Rank - 1) + "]");
            case GenericName g:
            {
                var sb = new StringBuilder();
                var baseName = DisplayName(g.Definition);
                int tick = baseName.IndexOf('`');
                sb.Append(tick >= 0 ? baseName[..tick] : baseName).Append('<');
                for (int i = 0; i < g.Arguments.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(DisplayName(g.Arguments[i]));
                }
                return sb.Append('>').ToString();
            }
            default:
                throw new InvalidOperationException("unknown type name entry");
        }
    }

    /// <summary>The schema at a SchemaIndex; predefined ones are made on first use.</summary>
    public Schema Schema(int index)
    {
        if (index == 0) throw new TypeModelException("null schema index");
        if (index >= FirstExplicit)
        {
            int i = index - FirstExplicit;
            if (i >= Schemas.Count) throw new TypeModelException($"schema index {index} out of range");
            return Schemas[i];
        }
        if (!_predefSchemas.TryGetValue(index, out var s))
        {
            s = MakePredefinedSchema(index);
            _predefSchemas[index] = s;
        }
        return s;
    }

    private static Schema MakePredefinedSchema(int i)
    {
        if (i == Predefined.Object) return new CompositeSchema(i, i, TypeFlags.Polymorphic, 0, 0, []);
        var n = Predefined.Name(i) ?? throw new TypeModelException($"no predefined type at index {i}");
        if (n is ArrayName a) return new ListSchema(i, Predefined.Array, a.Element);
        int flags = 0;
        int size = Predefined.PrimitiveSize(i);
        if (Predefined.IsValueType(i))
        {
            flags = TypeFlags.ValueType | TypeFlags.KeyType | TypeFlags.HumanReadable;
            if (size >= 0) flags |= TypeFlags.DiskBlittable;
        }
        else if (i == Predefined.String)
        {
            flags = TypeFlags.KeyType | TypeFlags.HumanReadable;
        }
        if (n is GenericName) flags = TypeFlags.ValueType; // Nullable<T>
        return new AtomicSchema(i, i, flags, 0, size);
    }

    public string SchemaDisplay(int index) => DisplayName(Schema(index).Name);

    /// <summary>SchemaIndex of the type with this display name, or null.</summary>
    public int? FindSchema(string displayName)
    {
        if (_byDisplay.TryGetValue(displayName, out int idx)) return idx;
        for (int i = 0; i < Predefined.BaseNames.Length; i++)
            if (Predefined.BaseNames[i] == displayName) return i;
        return null;
    }

    public bool IsNullable(Schema s)
    {
        if (s.NullableCache < 0)
            s.NullableCache = (sbyte)(GetName(s.Name) is GenericName { Definition: Predefined.Nullable } ? 1 : 0);
        return s.NullableCache == 1;
    }

    public Schema FinalProxy(Schema s)
    {
        while (s is AtomicSchema { IsProxy: true } a) s = Schema(a.Proxy);
        return s;
    }

    public Schema? NameOrProxy(Schema s) => s switch
    {
        AtomicSchema { Proxy: not 0 } a => Schema(a.Proxy),
        CompositeSchema { NameSchema: not 0 } c => Schema(c.NameSchema),
        _ => null,
    };

    public bool ParseAsValueType(Schema s)
    {
        if (s.ValueTypeCache < 0)
        {
            bool r;
            if (IsNullable(s) || (s.Flags & TypeFlags.Polymorphic) != 0) r = false;
            else if (s is not AtomicSchema) r = (s.Flags & TypeFlags.ValueType) != 0;
            else r = true;
            s.ValueTypeCache = (sbyte)(r ? 1 : 0);
        }
        return s.ValueTypeCache == 1;
    }

    // -- extension (used when an edit introduces a type that the archive did not contain yet) --

    /// <summary>Copies schema <paramref name="index"/> of <paramref name="other"/> (and everything it references) into
    /// this model, returning the new index. A type this model already has (by display name) is reused.</summary>
    public int ImportSchema(TypeModel other, int index)
    {
        if (index < FirstExplicit) return index;
        string disp = other.DisplayName(other.Schema(index).Name);
        var existing = FindSchema(disp);
        if (existing is not null) return existing.Value;
        var src = other.Schema(index);
        // Reserve the slot first so recursive references resolve to it.
        int newIndex = FirstExplicit + Schemas.Count;
        Schemas.Add(new AtomicSchema(newIndex, 0));
        _byDisplay[disp] = newIndex;
        int name = ImportName(other, src.Name);
        Schema created;
        switch (src)
        {
            case AtomicSchema a:
                created = new AtomicSchema(newIndex, name, a.Flags, a.Proxy != 0 ? ImportSchema(other, a.Proxy) : 0, a.Size);
                break;
            case CompositeSchema c:
            {
                // members before the name schema, as the Python does: the order decides the new indices
                var members = new List<Member>(c.Members.Count);
                foreach (var m in c.Members) members.Add(new Member(m.Name, m.Flags, m.Offset, ImportSchema(other, m.Schema)));
                int nameSchema = c.NameSchema != 0 ? ImportSchema(other, c.NameSchema) : 0;
                created = new CompositeSchema(newIndex, name, c.Flags, nameSchema, c.Size, members);
                break;
            }
            case ListSchema l:
                created = new ListSchema(newIndex, name, ImportSchema(other, l.Element));
                break;
            case SetSchema st:
                created = new SetSchema(newIndex, name, ImportSchema(other, st.Element));
                break;
            case DictSchema d:
            {
                int key = ImportSchema(other, d.Key);
                created = new DictSchema(newIndex, name, key, ImportSchema(other, d.Value));
                break;
            }
            default:
                throw new TypeModelException($"cannot import {src.Kind} schema");
        }
        Schemas[newIndex - FirstExplicit] = created;
        return newIndex;
    }

    public int ImportName(TypeModel other, int index)
    {
        if (index < FirstExplicit) return index;
        var n = other.GetName(index) ?? throw new TypeModelException($"no name at index {index}");
        n = n switch
        {
            ArrayName a => new ArrayName(ImportName(other, a.Element), a.Rank),
            GenericName g => new GenericName(ImportName(other, g.Definition),
                g.Arguments.Select(x => ImportName(other, x)).ToArray()),
            _ => n,
        };
        for (int i = 0; i < Names.Count; i++)
            if (Names[i].Equals(n)) return FirstExplicit + i;
        Names.Add(n);
        return FirstExplicit + Names.Count - 1;
    }
}
