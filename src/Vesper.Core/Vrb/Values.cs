using System.Collections;
using System.Numerics;

// Vesper.Core.Vrb: the VR3B archive (*.vrb) of Space Engineers 2.
//
//   Archive        the container: header, checksums, compressed sections (Archive.cs)
//   TypeModel      the archive's own type table: names and schemas (TypeModel.cs)
//   Decoder/Encoder  chunk payload <-> value tree, byte exact (Codec.cs)
//   JsonView       value tree <-> the lossless JSON of `vesper vrb dump` (JsonView.cs)
//   Document       load/decode/encode a whole archive (Document.cs)
//
// Value tree: how a decoded value looks, kind (its Python-style name, as in the JSON view) -> C# type (the CLR type
// is exact, so the width of every number
// survives a round trip; the encoder still accepts any number that fits, like struct.pack does):
//
//   composite (Obj, a dict)            -> Obj : IDictionary<string, object?>, in insertion order; .Type,
//                                         .ObjectId, .Pad. Absent optional members are missing keys. The encoder
//                                         also takes any IDictionary<string, object?> where a struct is expected
//                                         (the blueprint model writes plain dicts for value-type members).
//   list / set (list)                  -> List<object?>
//   list with an object id (Lst)       -> Lst : List<object?>; .ObjectId
//   byte collection (bytes)            -> byte[]
//   dictionary (Pairs)                 -> Pairs : List<KeyValuePair<object?, object?>>; .ObjectId
//   null (None)                        -> null
//   serialized by name (Name)          -> Name; .Value (numbers compare by value whatever their CLR type)
//   polymorphic non-composite (Boxed)  -> Boxed; .Type (schema index, may be null), .Value, .ObjectId
//   blittable atomic of unknown type, Decimal (Raw) -> Raw; .Data
//   System.Type (TypeRef)              -> TypeRef; .Name (a NameIndex)
//   Boolean (bool)                     -> bool
//   SByte/Byte/Int16/UInt16/Int32/UInt32/Int64/UInt64 (int) -> sbyte/byte/short/ushort/int/uint/long/ulong
//   TimeSpan (int, ticks)              -> long
//   Single (float)                     -> float  (JsonView widens it to a double)
//   Double (float)                     -> double
//   Char (str of length 1)             -> char
//   String, DateTime (str)             -> string
//   Guid (uuid.UUID)                   -> Guid
//
// The JSON side (JsonView, PyJson) uses what Python's json module gives: JsonDict (an ordered dict), List<object?>,
// string, long (ulong or BigInteger when bigger), double, bool and null.

namespace Vesper.Core.Vrb;

/// <summary>A value that can carry a shared-reference object id.</summary>
public interface IHasObjectId
{
    int? ObjectId { get; set; }
}

/// <summary>
/// A composite value: member name to value, in insertion order (a Python dict: removing a member keeps the order of
/// the others). <see cref="Type"/> is the schema index of its concrete type, <see cref="ObjectId"/> its
/// shared-reference id. Absent optional members are missing keys.
/// </summary>
/// <remarks>Not a <see cref="Dictionary{TKey,TValue}"/>: big saves hold millions of these with two or three members
/// each, so it is two small arrays searched in order, and a decoded one shares its key array with the schema until
/// its set of members changes.</remarks>
public sealed class Obj : IDictionary<string, object?>, IReadOnlyDictionary<string, object?>, IHasObjectId
{
    private string[] _keys;
    private object?[] _values;
    private int _count;
    private bool _sharedKeys;
    private int _version;

    public Obj(int type, int? objectId = null)
    {
        Type = type;
        ObjectId = objectId;
        _keys = [];
        _values = [];
    }

    /// <summary>A decoded struct: <paramref name="keys"/> belongs to the schema and is copied before any change.</summary>
    internal Obj(int type, string[] keys, object?[] values, int count, bool sharedKeys)
    {
        Type = type;
        _keys = keys;
        _values = values;
        _count = count;
        _sharedKeys = sharedKeys;
    }

    public int Type { get; set; }
    public int? ObjectId { get; set; }
    /// <summary>Original bytes of a blittable struct whose padding was not zero.</summary>
    public byte[]? Pad { get; set; }

    public int Count => _count;

    /// <summary>The value at position <paramref name="index"/> when its key is <paramref name="key"/>: the encoder's
    /// fast path for a decoded struct whose members are all there, in schema order.</summary>
    internal bool TryGetAt(int index, string[] keys, string key, out object? value)
    {
        if (_sharedKeys && ReferenceEquals(_keys, keys) && index < _count)
        {
            value = _values[index];
            return true;
        }
        return TryGetValue(key, out value);
    }

    internal ReadOnlySpan<string> KeySpan => _keys.AsSpan(0, _count);

    private int IndexOf(string key)
    {
        var keys = _keys;
        for (int i = 0; i < _count; i++)
            if (ReferenceEquals(keys[i], key)) return i;
        for (int i = 0; i < _count; i++)
            if (string.Equals(keys[i], key, StringComparison.Ordinal)) return i;
        return -1;
    }

    private void OwnKeys(int capacity)
    {
        if (!_sharedKeys && _keys.Length >= capacity) return;
        int size = Math.Max(capacity, Math.Max(4, _keys.Length * 2));
        var keys = new string[size];
        _keys.AsSpan(0, _count).CopyTo(keys);
        _keys = keys;
        _sharedKeys = false;
        if (_values.Length < size) Array.Resize(ref _values, size);
    }

    public object? this[string key]
    {
        get
        {
            int i = IndexOf(key);
            return i >= 0 ? _values[i] : throw new KeyNotFoundException($"no member '{key}' (Obj<{Type}>)");
        }
        set
        {
            ArgumentNullException.ThrowIfNull(key);
            int i = IndexOf(key);
            if (i >= 0)
            {
                _values[i] = value;
                _version++;
                return;
            }
            Append(key, value);
        }
    }

    private void Append(string key, object? value)
    {
        OwnKeys(_count + 1);
        _keys[_count] = key;
        _values[_count] = value;
        _count++;
        _version++;
    }

    public void Add(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (IndexOf(key) >= 0) throw new ArgumentException($"member '{key}' is already there", nameof(key));
        Append(key, value);
    }

    public bool Remove(string key)
    {
        int i = IndexOf(key);
        if (i < 0) return false;
        OwnKeys(_count);
        Array.Copy(_keys, i + 1, _keys, i, _count - i - 1);
        Array.Copy(_values, i + 1, _values, i, _count - i - 1);
        _count--;
        _keys[_count] = null!;
        _values[_count] = null;
        _version++;
        return true;
    }

    public bool ContainsKey(string key) => IndexOf(key) >= 0;

    public bool TryGetValue(string key, out object? value)
    {
        int i = IndexOf(key);
        value = i >= 0 ? _values[i] : null;
        return i >= 0;
    }

    public void Clear()
    {
        _keys = [];
        _values = [];
        _count = 0;
        _sharedKeys = false;
        _version++;
    }

    public ICollection<string> Keys => _keys.AsSpan(0, _count).ToArray();
    public ICollection<object?> Values => _values.AsSpan(0, _count).ToArray();
    IEnumerable<string> IReadOnlyDictionary<string, object?>.Keys => Keys;
    IEnumerable<object?> IReadOnlyDictionary<string, object?>.Values => Values;

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        int version = _version;
        for (int i = 0; i < _count; i++)
        {
            if (version != _version) throw new InvalidOperationException("the object changed while it was enumerated");
            yield return new KeyValuePair<string, object?>(_keys[i], _values[i]);
        }
        if (version != _version) throw new InvalidOperationException("the object changed while it was enumerated");
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    bool ICollection<KeyValuePair<string, object?>>.IsReadOnly => false;

    void ICollection<KeyValuePair<string, object?>>.Add(KeyValuePair<string, object?> item) => Add(item.Key, item.Value);

    bool ICollection<KeyValuePair<string, object?>>.Contains(KeyValuePair<string, object?> item) =>
        TryGetValue(item.Key, out var v) && Equals(v, item.Value);

    bool ICollection<KeyValuePair<string, object?>>.Remove(KeyValuePair<string, object?> item) =>
        TryGetValue(item.Key, out var v) && Equals(v, item.Value) && Remove(item.Key);

    void ICollection<KeyValuePair<string, object?>>.CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex)
    {
        for (int i = 0; i < _count; i++) array[arrayIndex + i] = new KeyValuePair<string, object?>(_keys[i], _values[i]);
    }

    public override string ToString() => $"Obj<{Type}>({_count} members)";
}

/// <summary>A list that carries a shared-reference object id.</summary>
public sealed class Lst : List<object?>, IHasObjectId
{
    public Lst(int? objectId = null) => ObjectId = objectId;
    public Lst(IEnumerable<object?> items, int? objectId = null) : base(items) => ObjectId = objectId;
    public int? ObjectId { get; set; }
}

/// <summary>Dictionary contents as an ordered list of (key, value) pairs: keeps order and non-string keys.</summary>
public sealed class Pairs : List<KeyValuePair<object?, object?>>, IHasObjectId
{
    public Pairs(int? objectId = null) => ObjectId = objectId;
    public Pairs(IEnumerable<KeyValuePair<object?, object?>> items, int? objectId = null) : base(items) => ObjectId = objectId;
    public int? ObjectId { get; set; }

    public void Add(object? key, object? value) => Add(new KeyValuePair<object?, object?>(key, value));
}

/// <summary>A value serialized by name: entity index, definition Guid, or a back reference to a shared object.
/// Equal when the values are (integers of different CLR types compare by value, as in Python).</summary>
public sealed class Name(object? value) : IEquatable<Name>
{
    public object? Value { get; } = value;

    public bool Equals(Name? other) => other is not null && VrbValues.ValueEquals(Value, other.Value);
    public override bool Equals(object? obj) => Equals(obj as Name);
    public override int GetHashCode() => VrbValues.ValueHash(Value);
    public override string ToString() => $"Name({Value})";
}

/// <summary>A non-composite value stored in a polymorphic slot (or a shared atomic); <see cref="Type"/> is its
/// schema index.</summary>
public sealed class Boxed(int? type, object? value, int? objectId = null) : IHasObjectId
{
    public int? Type { get; set; } = type;
    public object? Value { get; set; } = value;
    public int? ObjectId { get; set; } = objectId;
    public override string ToString() => $"Boxed<{Type}>({Value})";
}

/// <summary>Opaque bytes of a blittable value the codec has no type for (and System.Decimal).</summary>
public sealed class Raw(byte[] data) : IEquatable<Raw>
{
    public byte[] Data { get; } = data;
    public bool Equals(Raw? other) => other is not null && other.Data.AsSpan().SequenceEqual(Data);
    public override bool Equals(object? obj) => Equals(obj as Raw);
    public override int GetHashCode()
    {
        var h = new HashCode();
        h.AddBytes(Data);
        return h.ToHashCode();
    }
    public override string ToString() => $"Raw({Convert.ToHexStringLower(Data)})";
}

/// <summary>A System.Type value, stored as a NameIndex.</summary>
public sealed record TypeRef(int Name);

/// <summary>Helpers for value trees.</summary>
public static class VrbValues
{
    /// <summary>Python's <c>==</c> for tree scalars: integers of any CLR type compare by value.</summary>
    public static bool ValueEquals(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (TryInteger(a, out var x) && TryInteger(b, out var y)) return x == y;
        return a.Equals(b);
    }

    public static int ValueHash(object? v) =>
        v is null ? 0 : TryInteger(v, out var i) ? i.GetHashCode() : v.GetHashCode();

    /// <summary>The value of any CLR integer (bool is not one here).</summary>
    public static bool TryInteger(object? v, out BigInteger value)
    {
        switch (v)
        {
            case int i: value = i; return true;
            case long l: value = l; return true;
            case byte b: value = b; return true;
            case sbyte sb: value = sb; return true;
            case short s: value = s; return true;
            case ushort us: value = us; return true;
            case uint ui: value = ui; return true;
            case ulong ul: value = ul; return true;
            case BigInteger bi: value = bi; return true;
            default: value = default; return false;
        }
    }

    /// <summary><c>dict.get</c>: the member's value, or null when it is missing.</summary>
    public static object? Get(this IDictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) ? v : null;

    /// <summary>Python truthiness, as <c>1 if v else 0</c> sees it.</summary>
    internal static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        float f => f != 0,
        double d => d != 0,
        ICollection c => c.Count > 0,
        Obj o => o.Count > 0,
        _ => TryInteger(v, out var i) ? !i.IsZero : true,
    };
}
