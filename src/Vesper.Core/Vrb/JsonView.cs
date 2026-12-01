using System.Collections;
using System.Globalization;
using System.Numerics;
using Vesper.Core.Json;

namespace Vesper.Core.Vrb;

// Lossless JSON view of a decoded archive, meant for humans and agents to read and edit. Python:
// se2_vesper/vrb/jsonview.py.
//
// Conventions ("$"-prefixed keys are metadata, everything else is a real member name):
//
//   {"$type": "Game2:Keen....ThrusterObjectBuilder", ...members}  composite in a polymorphic slot
//   {"$id": 3, ...}           shared-reference object id (keep it unique; new objects get max+1)
//   {"$name": ...}            value serialized by name (entity index, definition Guid, back reference)
//   {"$type": T, "$value": v} non-composite value in a polymorphic slot
//   {"$bytes": base64}        byte collections;  {"$raw": hex} - opaque blittable value
//   {"$pad": hex}             original bytes of a blittable struct with non-zero padding (optional)
//   {"$float": "nan"|"inf"|"-inf"}  non-finite floats
//   dictionaries are [[key, value], ...]; absent optional members are simply missing keys.
//
// The type model is not repeated here: converting back to binary reuses the type table of a template archive
// (normally the file the JSON came from). New types can be imported from other archives with TypeModel.ImportSchema.
//
// The JSON side is what Python's json module holds (see PyJson): JsonDict, List<object?>, string, long (ulong or
// BigInteger when bigger), double, bool, null. FromJson gives numbers the CLR type of their schema, so its tree looks
// like the decoder's.

/// <summary>JSON that does not fit the archive's types (Python: <c>JsonViewError</c>).</summary>
public sealed class JsonViewException(string message) : CodecException(message);

public static class JsonView
{
    /// <summary>The JSON of a value (Python: <c>to_json</c>).</summary>
    public static object? ToJson(TypeModel model, int schemaIndex, object? value)
    {
        var s = model.Schema(schemaIndex);
        return new ToJsonVisitor(model).Value(s, TypeModel.ToSerializerFlags(s.Flags), value);
    }

    /// <summary>The value of some JSON (Python: <c>from_json</c>).</summary>
    public static object? FromJson(TypeModel model, int schemaIndex, object? j)
    {
        var s = model.Schema(schemaIndex);
        return new FromJsonVisitor(model).Value(s, TypeModel.ToSerializerFlags(s.Flags), j);
    }

    /// <summary>What <c>vesper vrb dump</c> prints: <c>{"$root_type", "$bundles", "value"}</c>.</summary>
    public static JsonDict DumpObject(Document doc)
    {
        var bundles = new JsonDict();
        foreach (var b in doc.Bundles) bundles[b.Name] = b.VersionString;
        return new JsonDict
        {
            ["$root_type"] = doc.RootTypeName,
            ["$bundles"] = bundles,
            ["value"] = ToJson(doc.Model, doc.RootSchema, doc.Root),
        };
    }

    /// <summary>The text of <c>vesper vrb dump</c> (<c>json.dumps(j, indent=1, ensure_ascii=False)</c>, no newline).</summary>
    public static void WriteDump(Document doc, TextWriter w) => PyJson.Dump(DumpObject(doc), w, indent: 1, ensureAscii: false);

    /// <summary>Puts an edited dump back into <paramref name="doc"/> (what <c>vesper vrb pack</c> does): the dump's
    /// "value", or the whole JSON when it has none.</summary>
    public static void Pack(Document doc, object? dump)
    {
        var j = dump is IDictionary<string, object?> d && d.TryGetValue("value", out var v) ? v : dump;
        doc.Root = FromJson(doc.Model, doc.RootSchema, j);
    }

    // a positive quiet NaN like Python's math.nan (.NET's double.NaN has the sign bit set, and it ends up in the file)
    internal static readonly double PyNaN = BitConverter.Int64BitsToDouble(0x7FF8000000000000);

    private static object? ScalarToJson(TypeModel model, object? v)
    {
        switch (v)
        {
            case null: return null;
            case Guid g: return g.ToString();
            case float f: return FloatToJson(f);
            case double d: return FloatToJson(d);
            case Raw r: return new JsonDict { ["$raw"] = Convert.ToHexStringLower(r.Data) };
            case TypeRef t: return new JsonDict { ["$typeref"] = model.DisplayName(t.Name) };
            case byte[] b: return new JsonDict { ["$bytes"] = Convert.ToBase64String(b) };
            case char c: return c.ToString();
            case string or bool: return v;
            case long or int: return Convert.ToInt64(v, CultureInfo.InvariantCulture);
            case ulong u: return u <= long.MaxValue ? (long)u : u;
        }
        return VrbValues.TryInteger(v, out var i) ? (object)(long)i : v;
    }

    private static object FloatToJson(double d)
    {
        if (double.IsNaN(d)) return new JsonDict { ["$float"] = "nan" };
        if (double.IsInfinity(d)) return new JsonDict { ["$float"] = d > 0 ? "inf" : "-inf" };
        return d;
    }

    private static int? ObjectIdOf(object? v) => (v as IHasObjectId)?.ObjectId;

    // ---------------------------------------------------------------------------------------------
    // tree -> json
    // ---------------------------------------------------------------------------------------------

    private sealed class ToJsonVisitor(TypeModel m)
    {
        public object? Value(Schema schema, int flags, object? v)
        {
            var target = schema is AtomicSchema ? m.FinalProxy(schema) : schema;
            if (target is AtomicSchema
                && (target.Flags & (TypeFlags.Polymorphic | TypeFlags.SharedReference | TypeFlags.NamedType)) == 0)
                return ScalarToJson(m, v);
            if (target is CompositeSchema vs && m.ParseAsValueType(target)) return Struct(vs, flags, v, poly: false);
            if (v is null) return null;
            if (v is Name n) return new JsonDict { ["$name"] = ScalarToJson(m, n.Value) };
            bool poly = (flags & SerializerFlags.Polymorphic) != 0;
            if (poly)
            {
                int t = v switch
                {
                    Obj o => o.Type,
                    Boxed { Type: int bt } => bt,
                    _ => throw new JsonViewException($"polymorphic value without a type: {Codec.TypeNameOf(v)}"),
                };
                schema = target = m.Schema(t);
            }
            flags |= TypeModel.ToSerializerFlags(target.Flags);
            if (v is Boxed bx)
            {
                var o = new JsonDict();
                if (poly) o["$type"] = m.SchemaDisplay(bx.Type!.Value);
                if (bx.ObjectId is not null) o["$id"] = (long)bx.ObjectId.Value;
                var inner = schema is AtomicSchema ? m.FinalProxy(schema) : target;
                o["$value"] = inner is AtomicSchema ? Value(inner, 0, bx.Value) : Collection(inner, flags, bx.Value);
                return o;
            }
            if (target is CompositeSchema cs) return Struct(cs, flags, v, poly);
            if (target is AtomicSchema) return ScalarToJson(m, v);
            return Collection(target, flags, v);
        }

        private JsonDict Struct(CompositeSchema s, int flags, object? v, bool poly)
        {
            if (v is not IDictionary<string, object?> d)
                throw new JsonViewException($"expected an object for {m.SchemaDisplay(s.Index)}, got {Codec.TypeNameOf(v)}");
            var plan = Codec.StructPlan(m, s, flags);
            var o = new JsonDict(plan.Length + 2);
            if (poly) o["$type"] = m.SchemaDisplay(s.Index);
            var obj = v as Obj;
            if (obj?.ObjectId is not null) o["$id"] = (long)obj.ObjectId.Value;
            if (obj?.Pad is not null) o["$pad"] = Convert.ToHexStringLower(obj.Pad);
            var names = s.MemberNameArray;
            for (int i = 0; i < plan.Length; i++)
            {
                ref readonly var mp = ref plan[i];
                object? mv;
                if (obj is not null ? obj.TryGetAt(i, names, mp.Name, out mv) : d.TryGetValue(mp.Name, out mv))
                    o[mp.Name] = Value(mp.Schema, mp.Flags, mv);
            }
            return o;
        }

        private object Collection(Schema s, int flags, object? v)
        {
            var oid = ObjectIdOf(v);
            object items;
            if (s is DictSchema ds)
            {
                var ks = m.Schema(ds.Key);
                var vs = m.Schema(ds.Value);
                int vflags = Codec.SchemaFlags(vs, flags);
                var list = new List<object?>();
                foreach (var (k, x) in (IEnumerable<KeyValuePair<object?, object?>>)v!)
                    list.Add(new List<object?> { Value(ks, 0, k), Value(vs, vflags, x) });
                items = list;
            }
            else if (v is byte[] b)
            {
                items = new JsonDict { ["$bytes"] = Convert.ToBase64String(b) };
            }
            else
            {
                int element = s switch
                {
                    ListSchema l => l.Element,
                    SetSchema st => st.Element,
                    _ => throw new JsonViewException($"unexpected schema kind {s.Kind}"),
                };
                var es = m.Schema(element);
                int eflags = Codec.SchemaFlags(es, flags);
                var src = (IList)v!;
                var list = new List<object?>(src.Count);
                foreach (var x in src) list.Add(Value(es, eflags, x));
                items = list;
            }
            if (oid is not null) return new JsonDict { ["$id"] = (long)oid.Value, ["$items"] = items };
            return items;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // json -> tree
    // ---------------------------------------------------------------------------------------------

    private sealed class FromJsonVisitor(TypeModel m)
    {
        private readonly List<string> _path = [];

        private JsonViewException Error(string msg) =>
            new($"{msg} (path {(_path.Count > 0 ? string.Join('.', _path) : "$")})");

        private int ResolveType(object? name)
        {
            var idx = name is string sname ? m.FindSchema(sname) : null;
            return idx ?? throw Error($"type '{name}' is not in this archive's type model (import it first)");
        }

        /// <summary>Atomic value of schema <paramref name="s"/> (proxies resolved).</summary>
        private object? Scalar(Schema s, object? j)
        {
            while (s is AtomicSchema { IsProxy: true } a) s = m.Schema(a.Proxy);
            int i = s.Index;
            if (j is null) return null;
            if (j is IDictionary<string, object?> d)
            {
                if (d.TryGetValue("$float", out var f))
                {
                    double x = f switch
                    {
                        "nan" => PyNaN,
                        "inf" => double.PositiveInfinity,
                        "-inf" => double.NegativeInfinity,
                        _ => throw Error($"bad $float {Codec.Describe(f)}"),
                    };
                    return i == Predefined.Single ? (object)(float)x : x;
                }
                if (d.TryGetValue("$raw", out var raw)) return new Raw(FromHex(raw));
                if (d.TryGetValue("$typeref", out var tr))
                {
                    for (int k = 0; k < m.Names.Count; k++)
                        if (m.DisplayName(TypeModel.FirstExplicit + k) == tr as string)
                            return new TypeRef(TypeModel.FirstExplicit + k);
                    throw Error($"unknown type name {tr}");
                }
                throw Error($"unexpected object for atomic {m.SchemaDisplay(i)}: {Codec.ReprList(d.Keys)}");
            }
            if (i == Predefined.Guid)
            {
                try
                {
                    return j is Guid g ? g : PyUuid.Parse(j as string ?? Convert.ToString(j, CultureInfo.InvariantCulture) ?? "");
                }
                catch (FormatException e)
                {
                    throw Error($"bad Guid {Codec.Describe(j)}: {e.Message}");
                }
            }
            if (i is Predefined.Single or Predefined.Double)
            {
                double x = PyFloat(j);
                if (i == Predefined.Double) return x;
                float f = (float)x;
                // out of float range: keep the double so the encoder reports it, as Python's struct.pack does
                return float.IsInfinity(f) && !double.IsInfinity(x) ? (object)x : f;
            }
            if (i >= Predefined.NullableBase && i < Predefined.NullableBase + 64)
                return Scalar(m.Schema(i - Predefined.NullableBase), j);
            if (i is Predefined.Decimal or Predefined.Type)
                throw Error($"unsupported json for {m.SchemaDisplay(i)}");
            return ExactType(i, j);
        }

        /// <summary>The CLR type the decoder gives this schema, when the JSON value fits it; otherwise the value as
        /// is, so the encoder raises the error the Python raises.</summary>
        private static object? ExactType(int i, object? j)
        {
            if (i == Predefined.Char) return j is string { Length: 1 } cs ? cs[0] : j;
            if (!VrbValues.TryInteger(j, out var n)) return j;
            return i switch
            {
                Predefined.SByte when n >= sbyte.MinValue && n <= sbyte.MaxValue => (sbyte)n,
                Predefined.Byte when n >= byte.MinValue && n <= byte.MaxValue => (byte)n,
                Predefined.Int16 when n >= short.MinValue && n <= short.MaxValue => (short)n,
                Predefined.UInt16 when n >= ushort.MinValue && n <= ushort.MaxValue => (ushort)n,
                Predefined.Int32 when n >= int.MinValue && n <= int.MaxValue => (int)n,
                Predefined.UInt32 when n >= uint.MinValue && n <= uint.MaxValue => (uint)n,
                Predefined.Int64 or Predefined.TimeSpan when n >= long.MinValue && n <= long.MaxValue => (long)n,
                Predefined.UInt64 when n >= ulong.MinValue && n <= ulong.MaxValue => (ulong)n,
                _ => j,
            };
        }

        /// <summary>Python's <c>float(j)</c> for what JSON can hold.</summary>
        private double PyFloat(object? j)
        {
            switch (j)
            {
                case double d: return d;
                case float f: return f;
                case bool b: return b ? 1 : 0;
                case string s:
                {
                    var t = s.Trim().Replace("_", "").ToLowerInvariant();
                    if (t is "nan" or "+nan" or "-nan") return PyNaN;
                    if (t is "inf" or "+inf" or "infinity" or "+infinity") return double.PositiveInfinity;
                    if (t is "-inf" or "-infinity") return double.NegativeInfinity;
                    if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var r)) return r;
                    break;
                }
            }
            if (VrbValues.TryInteger(j, out var n)) return (double)n;
            throw Error($"could not convert {Codec.Describe(j)} to float");
        }

        private byte[] FromHex(object? hex)
        {
            try
            {
                return Convert.FromHexString(hex as string ?? throw new FormatException("not a string"));
            }
            catch (FormatException)
            {
                throw Error($"bad hex {Codec.Describe(hex)}");
            }
        }

        public object? Value(Schema schema, int flags, object? j)
        {
            var target = schema is AtomicSchema ? m.FinalProxy(schema) : schema;
            if (target is AtomicSchema
                && (target.Flags & (TypeFlags.Polymorphic | TypeFlags.SharedReference | TypeFlags.NamedType)) == 0)
                return Scalar(schema, j);
            if (target is CompositeSchema vs && m.ParseAsValueType(target)) return Struct(vs, flags, j);
            if (j is null) return null;
            var d = j as IDictionary<string, object?>;
            if (d is not null && d.TryGetValue("$name", out var nameJ))
            {
                var nop = m.NameOrProxy(target);
                return new Name(nop is not null ? Scalar(nop, nameJ) : PyInt(nameJ));
            }
            int? polyType = null;
            if ((flags & SerializerFlags.Polymorphic) != 0)
            {
                if (d is null || !d.TryGetValue("$type", out var typeName)) throw Error("polymorphic value needs a \"$type\"");
                polyType = ResolveType(typeName);
                schema = target = m.Schema(polyType.Value);
            }
            flags |= TypeModel.ToSerializerFlags(target.Flags);
            int? objectId = d is not null && d.TryGetValue("$id", out var idJ) ? ObjectId(idJ) : null;
            if (d is not null && d.TryGetValue("$value", out var valueJ))
            {
                var inner = schema is AtomicSchema ? m.FinalProxy(schema) : target;
                if (inner is AtomicSchema) return new Boxed(polyType, Scalar(inner, valueJ), objectId);
                return new Boxed(polyType, Collection(inner, flags, valueJ, null), objectId);
            }
            if (target is CompositeSchema cs)
            {
                var obj = Struct(cs, flags, j);
                obj.ObjectId = objectId;
                return obj;
            }
            if (target is AtomicSchema)
            {
                var v = Scalar(schema, j);
                return objectId is not null ? new Boxed(null, v, objectId) : v;
            }
            if (d is not null && d.TryGetValue("$items", out var itemsJ)) return Collection(target, flags, itemsJ, objectId);
            return Collection(target, flags, j, null);
        }

        private object? PyInt(object? j)
        {
            // Python: int(j["$name"]); the decoder reads these as an i32
            if (VrbValues.TryInteger(j, out var n)) return n >= int.MinValue && n <= int.MaxValue ? (int)n : j;
            if (j is double dd && double.IsFinite(dd)) return PyInt(new BigInteger(Math.Truncate(dd)));
            if (j is string s && BigInteger.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var p))
                return PyInt(p);
            if (j is bool b) return b ? 1 : 0;
            throw Error($"invalid literal for int(): {Codec.Describe(j)}");
        }

        private int? ObjectId(object? j)
        {
            if (j is null) return null;
            // Python masks it to 32 bits when it writes the compact int; so does this cast
            if (VrbValues.TryInteger(j, out var n)) return unchecked((int)(uint)(n & uint.MaxValue));
            throw Error($"bad $id {Codec.Describe(j)}");
        }

        private Obj Struct(CompositeSchema s, int flags, object? j)
        {
            if (j is not IDictionary<string, object?> d) throw Error($"expected an object for {m.SchemaDisplay(s.Index)}");
            var obj = new Obj(s.Index);
            if (d.TryGetValue("$pad", out var pad)) obj.Pad = FromHex(pad);
            var plan = Codec.StructPlan(m, s, flags);
            var names = s.MemberNames ??= new HashSet<string>(s.MemberNameArray, StringComparer.Ordinal);
            List<string>? extra = null;
            foreach (var k in d.Keys)
                if (!k.StartsWith('$') && !names.Contains(k)) (extra ??= []).Add(k);
            if (extra is not null)
            {
                var valid = names.Order(StringComparer.Ordinal);
                throw Error($"unknown member(s) {Codec.ReprList(extra)} for {m.SchemaDisplay(s.Index)}; valid: {Codec.ReprList(valid)}");
            }
            foreach (var mp in plan)
            {
                if (!d.TryGetValue(mp.Name, out var mj)) continue;
                _path.Add(mp.Name);
                obj[mp.Name] = Value(mp.Schema, mp.Flags, mj);
                _path.RemoveAt(_path.Count - 1);
            }
            return obj;
        }

        private object Collection(Schema s, int flags, object? j, int? objectId)
        {
            if (s is DictSchema ds)
            {
                var ks = m.Schema(ds.Key);
                var vs = m.Schema(ds.Value);
                int vflags = Codec.SchemaFlags(vs, flags);
                var outPairs = new Pairs(objectId);
                int i = 0;
                foreach (var pair in AsList(j))
                {
                    _path.Add($"[{i++}]");
                    if (pair is not IList { Count: 2 } kv) throw Error("a dictionary entry is a [key, value] pair");
                    var k = Value(ks, 0, kv[0]);
                    outPairs.Add(k, Value(vs, vflags, kv[1]));
                    _path.RemoveAt(_path.Count - 1);
                }
                return outPairs;
            }
            int element = s switch
            {
                ListSchema l => l.Element,
                SetSchema st => st.Element,
                _ => throw Error($"unexpected schema kind {s.Kind}"),
            };
            if (j is IDictionary<string, object?> bd && bd.TryGetValue("$bytes", out var b64))
            {
                byte[] data;
                try
                {
                    data = Convert.FromBase64String(b64 as string ?? throw new FormatException("not a string"));
                }
                catch (FormatException)
                {
                    throw Error($"bad base64 {Codec.Describe(b64)}");
                }
                return objectId is not null ? new Lst(data.Select(x => (object?)x), objectId) : data;
            }
            var es = m.Schema(element);
            int eflags = Codec.SchemaFlags(es, flags);
            var src = AsList(j);
            var items = new List<object?>(src.Count);
            int idx = 0;
            foreach (var x in src)
            {
                _path.Add($"[{idx++}]");
                items.Add(Value(es, eflags, x));
                _path.RemoveAt(_path.Count - 1);
            }
            if (es.Index == Predefined.Byte && objectId is null)
            {
                var bytes = new byte[items.Count];
                for (int k = 0; k < bytes.Length; k++)
                {
                    if (!VrbValues.TryInteger(items[k], out var n) || n < 0 || n > 255)
                        throw Error("bytes must be in range(0, 256)");
                    bytes[k] = (byte)n;
                }
                return bytes;
            }
            return objectId is not null ? new Lst(items, objectId) : items;
        }

        private IList AsList(object? j) =>
            j as IList ?? throw Error($"expected a list, got {Codec.TypeNameOf(j)}");
    }
}
