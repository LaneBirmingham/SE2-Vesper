using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Vesper.Core.Vrb;

// VRage3 binary archive container ("VR3B", *.vrb). Python: se2_vesper/vrb/archive.py.
//
// Layout (little endian), reverse engineered from Keen.VRage.Library.Serialization.Binary.Archive (VRage.Library.dll):
//
//     ArchiveHeader (192 bytes)
//       0   u32   magic        "VR3B"
//       4   u32   version      1
//       8   u64   checksum     xxh64(header with checksum zeroed, seed=magic)
//       16  Entry bundle table
//       52  Entry type table
//       88  Entry chunk table  (offset 0 when absent)
//       124 i32   bundle count
//       128 i32   chunk count
//       132 ChunkEntry main chunk
//       172 ...   zero padding
//
//     Entry (36 bytes):      i64 offset, u64 checksum, i64 size, i64 uncompressed, u8 compression, 3 pad
//     ChunkEntry (40 bytes): Entry fields (33 bytes) + u8 delta_encoded + 2 pad + i32 root type NameIndex
//
// Entry checksums are xxh64 of the on-disk (possibly compressed) bytes, seeded with the magic.
// Compression: 0 = none, 1 = zlib, 2 = brotli.

/// <summary>A broken or unsupported VR3B container (Python: <c>ArchiveError</c>).</summary>
public class ArchiveException(string message) : Exception(message);

/// <summary>An assembly ("bundle") the archive's types come from, with its four part version.</summary>
public sealed class Bundle(string name, int[] version) : IEquatable<Bundle>
{
    public string Name { get; } = name;
    public int[] Version { get; } = version.Length == 4 ? version : throw new ArgumentException("a bundle version has four parts");

    /// <summary>"2.3.0.2798", how Python prints it (<c>".".join(map(str, b.version))</c>).</summary>
    public string VersionString => string.Join('.', Version);

    public bool Equals(Bundle? other) => other is not null && other.Name == Name && other.Version.AsSpan().SequenceEqual(Version);
    public override bool Equals(object? obj) => Equals(obj as Bundle);
    public override int GetHashCode() => HashCode.Combine(Name, Version[0], Version[1], Version[2], Version[3]);
    public override string ToString() => $"{Name} {VersionString}";
}

/// <summary>One chunk of an archive: its uncompressed payload and how it was stored.</summary>
public sealed class Chunk(string name, byte[] data, int rootType, int compression = Archive.CompressionBrotli,
    bool deltaEncoded = false) : IEquatable<Chunk>
{
    public string Name { get; } = name;
    /// <summary>Uncompressed payload.</summary>
    public byte[] Data { get; } = data;
    /// <summary>NameIndex of the root value's type in the type model.</summary>
    public int RootType { get; } = rootType;
    public int Compression { get; } = compression;
    public bool DeltaEncoded { get; } = deltaEncoded;

    public bool Equals(Chunk? o) => o is not null && o.Name == Name && o.RootType == RootType
        && o.Compression == Compression && o.DeltaEncoded == DeltaEncoded && o.Data.AsSpan().SequenceEqual(Data);
    public override bool Equals(object? obj) => Equals(obj as Chunk);
    public override int GetHashCode() => HashCode.Combine(Name, RootType, Compression, DeltaEncoded, Data.Length);
    public override string ToString() => $"Chunk {Name} ({Data.Length} bytes, root type {RootType})";
}

/// <summary>Decompressed sections of a VR3B archive (no value decoding).</summary>
public sealed class RawArchive
{
    public int Version { get; init; }
    public List<Bundle> Bundles { get; init; } = [];
    public byte[] TypeTable { get; init; } = [];
    public required Chunk Main { get; init; }
    public List<Chunk> Chunks { get; init; } = [];
    public int BundleCompression { get; init; } = Archive.CompressionBrotli;
    public int TypeCompression { get; init; } = Archive.CompressionBrotli;
    public int ChunkTableCompression { get; init; } = Archive.CompressionBrotli;
}

/// <summary>Reads and writes the VR3B container (Python: <c>read_archive</c>, <c>write_archive</c>, <c>is_archive</c>).</summary>
public static class Archive
{
    public static ReadOnlySpan<byte> Magic => "VR3B"u8;
    public const uint Seed = 0x42335256; // the magic read as a little endian u32
    public const int HeaderSize = 192;

    public const int CompressionNone = 0;
    public const int CompressionZlib = 1;
    public const int CompressionBrotli = 2;

    private const int EntrySize = 36;
    private const int ChunkEntrySize = 40;

    public static ulong Checksum(ReadOnlySpan<byte> data) => XxHash64.Hash(data, Seed);

    public static bool IsArchive(ReadOnlySpan<byte> data) => data.Length >= HeaderSize && data[..4].SequenceEqual(Magic);

    public static byte[] Decompress(ReadOnlySpan<byte> data, int kind, long expectedSize, string section)
    {
        if (expectedSize < 0 || expectedSize > Array.MaxLength)
            throw new ArchiveException($"{section}: bad uncompressed size {expectedSize}");
        switch (kind)
        {
            case CompressionNone:
                if (data.Length != expectedSize)
                    throw new ArchiveException($"{section}: size mismatch ({data.Length} != {expectedSize})");
                return data.ToArray();
            case CompressionZlib:
            {
                var outBuf = new byte[expectedSize];
                using var ms = new MemoryStream(data.ToArray(), writable: false);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                int n = 0;
                try
                {
                    while (n < outBuf.Length)
                    {
                        int r = z.Read(outBuf, n, outBuf.Length - n);
                        if (r == 0) break;
                        n += r;
                    }
                    // one more byte means the payload is bigger than the header says
                    if (n == outBuf.Length && z.ReadByte() >= 0) n++;
                }
                catch (InvalidDataException e)
                {
                    throw new ArchiveException($"{section}: bad zlib data ({e.Message})");
                }
                if (n != expectedSize) throw new ArchiveException($"{section}: size mismatch ({n} != {expectedSize})");
                return outBuf;
            }
            case CompressionBrotli:
            {
                var outBuf = new byte[expectedSize];
                using var dec = new BrotliDecoder();
                var status = dec.Decompress(data, outBuf, out int consumed, out int written);
                if (status == System.Buffers.OperationStatus.DestinationTooSmall)
                    throw new ArchiveException($"{section}: size mismatch (more than {expectedSize} bytes)");
                if (status != System.Buffers.OperationStatus.Done)
                    throw new ArchiveException($"{section}: bad brotli data ({status})");
                if (written != expectedSize) throw new ArchiveException($"{section}: size mismatch ({written} != {expectedSize})");
                return outBuf;
            }
            default:
                throw new ArchiveException($"unknown compression type {kind}");
        }
    }

    /// <summary>Same settings as the Python (zlib level 6, brotli quality 9 with the default 22 bit window). The game
    /// reads any valid stream; only the uncompressed payloads have to match byte for byte.</summary>
    public static byte[] Compress(ReadOnlySpan<byte> data, int kind)
    {
        switch (kind)
        {
            case CompressionNone:
                return data.ToArray();
            case CompressionZlib:
            {
                using var ms = new MemoryStream();
                using (var z = new ZLibStream(ms, new ZLibCompressionOptions { CompressionLevel = 6 }, leaveOpen: true))
                    z.Write(data);
                return ms.ToArray();
            }
            case CompressionBrotli:
            {
                var outBuf = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
                if (!BrotliEncoder.TryCompress(data, outBuf, out int written, quality: 9, window: 22))
                    throw new ArchiveException("brotli compression failed");
                return outBuf.AsSpan(0, written).ToArray();
            }
            default:
                throw new ArchiveException($"unknown compression type {kind}");
        }
    }

    private readonly record struct Entry(long Offset, ulong Checksum, long Size, long UncompressedSize, int Compression,
        bool DeltaEncoded = false, int RootType = 0)
    {
        public static Entry Unpack(ReadOnlySpan<byte> b, int pos) => new(
            BinaryPrimitives.ReadInt64LittleEndian(b[pos..]), BinaryPrimitives.ReadUInt64LittleEndian(b[(pos + 8)..]),
            BinaryPrimitives.ReadInt64LittleEndian(b[(pos + 16)..]), BinaryPrimitives.ReadInt64LittleEndian(b[(pos + 24)..]),
            b[pos + 32]);

        public static Entry UnpackChunk(ReadOnlySpan<byte> b, int pos) => Unpack(b, pos) with
        {
            DeltaEncoded = b[pos + 33] != 0,
            RootType = BinaryPrimitives.ReadInt32LittleEndian(b[(pos + 36)..]),
        };

        public void Pack(Span<byte> b)
        {
            BinaryPrimitives.WriteInt64LittleEndian(b, Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(b[8..], Checksum);
            BinaryPrimitives.WriteInt64LittleEndian(b[16..], Size);
            BinaryPrimitives.WriteInt64LittleEndian(b[24..], UncompressedSize);
            b[32] = (byte)Compression;
            b[33..EntrySize].Clear();
        }

        public void PackChunk(Span<byte> b)
        {
            Pack(b);
            b[33] = DeltaEncoded ? (byte)1 : (byte)0;
            b[34] = b[35] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(b[36..], RootType);
        }
    }

    private static (string, int) ReadUtf16(ReadOnlySpan<byte> buf, int pos)
    {
        Need(buf, pos, 4, "string length");
        int n = BinaryPrimitives.ReadInt32LittleEndian(buf[pos..]);
        pos += 4;
        if (n < 0 || n % 2 != 0) throw new ArchiveException($"bad string length {n}");
        Need(buf, pos, n, "string");
        return (Utf16.Decode(buf.Slice(pos, n)), pos + n);
    }

    private static void WriteUtf16(List<byte> outBuf, string s)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(n, s.Length * 2);
        outBuf.AddRange(n);
        outBuf.AddRange(Utf16.Encode(s));
    }

    private static void Need(ReadOnlySpan<byte> buf, int pos, int n, string what)
    {
        if (pos < 0 || n < 0 || (long)pos + n > buf.Length) throw new ArchiveException($"truncated {what}");
    }

    public static RawArchive Read(byte[] data, bool verify = true)
    {
        if (data.Length < HeaderSize) throw new ArchiveException("file too small for a VR3B header");
        if (data.AsSpan(0, 4).SequenceEqual("B3RV"u8)) throw new ArchiveException("big endian archives are not supported");
        if (!data.AsSpan(0, 4).SequenceEqual(Magic)) throw new ArchiveException("not a VR3B archive (bad magic)");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        ulong hdrCk = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
        if (version > 1) throw new ArchiveException($"unsupported archive version {version}");
        if (verify)
        {
            Span<byte> hdr = stackalloc byte[HeaderSize];
            data.AsSpan(0, HeaderSize).CopyTo(hdr);
            hdr[8..16].Clear();
            if (Checksum(hdr) != hdrCk) throw new ArchiveException("header checksum mismatch");
        }
        var bundleE = Entry.Unpack(data, 16);
        var typeE = Entry.Unpack(data, 52);
        var chunkE = Entry.Unpack(data, 88);
        int bundleCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(124));
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(128));
        var mainE = Entry.UnpackChunk(data, 132);

        byte[] Section(Entry e, string name)
        {
            if (e.UncompressedSize == 0) return [];
            if (e.Offset < 0 || e.Size < 0 || e.Offset + e.Size > data.Length) throw new ArchiveException($"{name}: truncated");
            var raw = data.AsSpan((int)e.Offset, (int)e.Size);
            if (verify && Checksum(raw) != e.Checksum) throw new ArchiveException($"{name}: checksum mismatch");
            return Decompress(raw, e.Compression, e.UncompressedSize, name);
        }

        var bundles = new List<Bundle>();
        var btab = Section(bundleE, "[Bundle Table]");
        int pos = 0;
        for (int i = 0; i < bundleCount; i++)
        {
            (string name, pos) = ReadUtf16(btab, pos);
            Need(btab, pos, 16, "bundle version");
            var ver = new int[4];
            for (int k = 0; k < 4; k++) ver[k] = BinaryPrimitives.ReadInt32LittleEndian(btab.AsSpan(pos + 4 * k));
            pos += 16;
            bundles.Add(new Bundle(name, ver));
        }

        var chunks = new List<Chunk>();
        if (chunkE.Offset > 0)
        {
            var ctab = Section(chunkE, "[Chunk Table]");
            pos = 0;
            for (int i = 0; i < chunkCount; i++)
            {
                Need(ctab, pos, ChunkEntrySize, "chunk entry");
                var ce = Entry.UnpackChunk(ctab, pos);
                pos += ChunkEntrySize;
                (string name, pos) = ReadUtf16(ctab, pos);
                chunks.Add(new Chunk(name, Section(ce, name), ce.RootType, ce.Compression, ce.DeltaEncoded));
            }
        }

        return new RawArchive
        {
            Version = (int)version,
            Bundles = bundles,
            TypeTable = Section(typeE, "[Type Table]"),
            Main = new Chunk("[Main]", Section(mainE, "[Main]"), mainE.RootType, mainE.Compression, mainE.DeltaEncoded),
            Chunks = chunks,
            BundleCompression = bundleE.Compression,
            TypeCompression = typeE.Compression,
            ChunkTableCompression = chunkE.Compression,
        };
    }

    /// <summary>Serializes sections in the same order the game does: main, bundles, types, [chunks...], chunk table.</summary>
    public static byte[] Write(RawArchive arc)
    {
        using var outStream = new MemoryStream();
        outStream.Write(new byte[HeaderSize]);

        Entry Put(byte[] payload, int kind, bool delta = false, int rootType = 0)
        {
            if (payload.Length == 0) return new Entry(0, 0, 0, 0, 0, delta, rootType);
            var disk = Compress(payload, kind);
            var e = new Entry(outStream.Length, Checksum(disk), disk.Length, payload.Length, kind, delta, rootType);
            outStream.Write(disk);
            return e;
        }

        var mainE = Put(arc.Main.Data, arc.Main.Compression, arc.Main.DeltaEncoded, arc.Main.RootType);
        var btab = new List<byte>();
        Span<byte> ver = stackalloc byte[16];
        foreach (var b in arc.Bundles)
        {
            WriteUtf16(btab, b.Name);
            for (int k = 0; k < 4; k++) BinaryPrimitives.WriteInt32LittleEndian(ver[(4 * k)..], b.Version[k]);
            btab.AddRange(ver);
        }
        var bundleE = Put(btab.ToArray(), arc.BundleCompression);
        var typeE = Put(arc.TypeTable, arc.TypeCompression);
        var chunkE = new Entry(0, 0, 0, 0, 0);
        if (arc.Chunks.Count > 0)
        {
            var ctab = new List<byte>();
            var ceBuf = new byte[ChunkEntrySize];
            foreach (var c in arc.Chunks)
            {
                Put(c.Data, c.Compression, c.DeltaEncoded, c.RootType).PackChunk(ceBuf);
                ctab.AddRange(ceBuf);
                WriteUtf16(ctab, c.Name);
            }
            chunkE = Put(ctab.ToArray(), arc.ChunkTableCompression);
        }

        var result = outStream.ToArray();
        var hdr = result.AsSpan(0, HeaderSize);
        hdr.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(hdr, Seed);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..], (uint)arc.Version);
        bundleE.Pack(hdr[16..52]);
        typeE.Pack(hdr[52..88]);
        chunkE.Pack(hdr[88..124]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[124..], arc.Bundles.Count);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[128..], arc.Chunks.Count);
        mainE.PackChunk(hdr[132..172]);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[8..], Checksum(hdr));
        return result;
    }
}

/// <summary>
/// UTF-16LE strings as the archives store them, kept unit for unit: an unpaired surrogate survives the round trip
/// (Python's codec refuses such a file instead; the game never writes one as far as we know).
/// </summary>
internal static class Utf16
{
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (BitConverter.IsLittleEndian)
            return new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(bytes));
        var chars = new char[bytes.Length / 2];
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes[(2 * i)..]);
        return new string(chars);
    }

    public static ReadOnlySpan<byte> Encode(string s)
    {
        if (BitConverter.IsLittleEndian)
            return System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan());
        var b = new byte[s.Length * 2];
        for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2 * i), s[i]);
        return b;
    }
}
