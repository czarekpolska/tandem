using System.IO;
using System.Buffers.Binary;
using System.Text;

namespace Tandem.AirPlay;

/// <summary>
/// Binarne plist (bplist00) – w nich iPhone wysyła i odbiera dane AirPlay (/info, SETUP, TEARDOWN…).
/// Odczyt: słownik → Dictionary&lt;string, object?&gt;, tablica → List&lt;object?&gt;, liczba → long/ulong/double,
/// tekst → string, dane → byte[], bool → bool, data → DateTime. Zapis: te same typy.
/// </summary>
public static class BinaryPlist
{
    // ---------------------------------------------------------------- odczyt

    public static object? Read(byte[] data)
    {
        if (data.Length < 40 || Encoding.ASCII.GetString(data, 0, 8) != "bplist00") throw new FormatException("To nie jest bplist00");
        var trailer = data.AsSpan(data.Length - 32);
        int offsetSize = trailer[6];
        int refSize = trailer[7];
        long count = (long)BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]);
        long top = (long)BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]);
        long tableOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]);
        var offsets = new long[count];
        for (long i = 0; i < count; i++) offsets[i] = ReadUInt(data, (int)(tableOffset + i * offsetSize), offsetSize);
        return new Reader(data, offsets, refSize).Object(top, 0);
    }

    public static Dictionary<string, object?> ReadDict(byte[] data) =>
        Read(data) as Dictionary<string, object?> ?? throw new FormatException("Plist nie jest słownikiem");

    private static long ReadUInt(byte[] data, int pos, int size)
    {
        long v = 0;
        for (int i = 0; i < size; i++) v = (v << 8) | data[pos + i];
        return v;
    }

    private sealed class Reader(byte[] data, long[] offsets, int refSize)
    {
        public object? Object(long index, int depth)
        {
            if (depth > 64 || index < 0 || index >= offsets.Length) throw new FormatException("Zły plist");
            int pos = (int)offsets[index];
            byte marker = data[pos];
            int type = marker >> 4, info = marker & 0x0F;
            switch (type)
            {
                case 0x0:
                    return info switch { 0x8 => false, 0x9 => true, _ => null };
                case 0x1:
                {
                    int size = 1 << info;
                    if (size == 16) return (long)ReadUInt(data, pos + 9, 8); // 128-bit: młodsza połowa
                    ulong v = 0;
                    for (int i = 0; i < size; i++) v = (v << 8) | data[pos + 1 + i];
                    return size == 8 ? (object)(long)v : (long)v;
                }
                case 0x2:
                    return info == 2
                        ? BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(pos + 1))
                        : BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos + 1));
                case 0x3:
                    return new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos + 1)));
                case 0x4:
                {
                    var (len, start) = Length(pos, info);
                    return data.AsSpan(start, (int)len).ToArray();
                }
                case 0x5:
                {
                    var (len, start) = Length(pos, info);
                    return Encoding.ASCII.GetString(data, start, (int)len);
                }
                case 0x6:
                {
                    var (len, start) = Length(pos, info);
                    return Encoding.BigEndianUnicode.GetString(data, start, (int)len * 2);
                }
                case 0x8:
                    return (long)ReadUInt(data, pos + 1, info + 1);
                case 0xA:
                {
                    var (len, start) = Length(pos, info);
                    var list = new List<object?>((int)len);
                    for (int i = 0; i < len; i++) list.Add(Object(ReadUInt(data, start + i * refSize, refSize), depth + 1));
                    return list;
                }
                case 0xD:
                {
                    var (len, start) = Length(pos, info);
                    var dict = new Dictionary<string, object?>((int)len);
                    for (int i = 0; i < len; i++)
                    {
                        var key = Object(ReadUInt(data, start + i * refSize, refSize), depth + 1) as string ?? "";
                        dict[key] = Object(ReadUInt(data, start + (int)(len + i) * refSize, refSize), depth + 1);
                    }
                    return dict;
                }
                default:
                    return null;
            }
        }

        /// <summary>Długość obiektu: w młodszych 4 bitach albo (0xF) w następnej liczbie całkowitej.</summary>
        private (long Length, int Start) Length(int pos, int info)
        {
            if (info != 0xF) return (info, pos + 1);
            int size = 1 << (data[pos + 1] & 0x0F);
            return (ReadUInt(data, pos + 2, size), pos + 2 + size);
        }
    }

    // ---------------------------------------------------------------- zapis

    public static byte[] Write(object root)
    {
        var objects = new List<object?>();
        Flatten(root, objects);
        int refSize = objects.Count < 256 ? 1 : 2;

        var body = new MemoryStream();
        body.Write("bplist00"u8);
        var offsets = new long[objects.Count];
        int index = 0;
        var refs = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < objects.Count; i++) if (objects[i] is { } o) refs[o] = i;

        foreach (var obj in objects)
        {
            offsets[index++] = body.Position;
            WriteObject(body, obj, refs, refSize, objects);
        }

        long tableOffset = body.Position;
        int offsetSize = tableOffset < 256 ? 1 : tableOffset < 65536 ? 2 : 4;
        foreach (var off in offsets) WriteSized(body, off, offsetSize);

        Span<byte> trailer = stackalloc byte[32];
        trailer[6] = (byte)offsetSize;
        trailer[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(trailer[8..], (ulong)objects.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[16..], 0);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[24..], (ulong)tableOffset);
        body.Write(trailer);
        return body.ToArray();
    }

    /// <summary>Kolejność obiektów: korzeń pierwszy, potem w głąb (klucze słownika też są obiektami).</summary>
    private static void Flatten(object? obj, List<object?> list)
    {
        // Wartości proste opakowujemy, żeby każda pozycja była osobnym obiektem (Box), także powtórzone liczby.
        list.Add(obj is string or byte[] or System.Collections.IList or System.Collections.IDictionary ? obj : new Box(obj));
        switch (obj)
        {
            case Dictionary<string, object?> dict:
                foreach (var key in dict.Keys) list.Add(new Box(key));
                foreach (var value in dict.Values) Flatten(value, list);
                break;
            case System.Collections.IList items when obj is not byte[]:
                foreach (var item in items) Flatten(item, list);
                break;
        }
    }

    private sealed class Box(object? value)
    {
        public object? Value { get; } = value;
    }

    private static void WriteObject(Stream s, object? obj, Dictionary<object, int> refs, int refSize, List<object?> all)
    {
        var value = obj is Box box ? box.Value : obj;
        switch (value)
        {
            case null:
                s.WriteByte(0x00);
                break;
            case bool b:
                s.WriteByte(b ? (byte)0x09 : (byte)0x08);
                break;
            case int or long or uint or ulong or ushort or short or byte:
            {
                long v = Convert.ToInt64(value);
                if (value is ulong ul && ul > long.MaxValue) v = unchecked((long)ul);
                if (v >= 0 && v <= byte.MaxValue) { s.WriteByte(0x10); s.WriteByte((byte)v); }
                else if (v >= 0 && v <= ushort.MaxValue) { s.WriteByte(0x11); WriteSized(s, v, 2); }
                else if (v >= 0 && v <= uint.MaxValue) { s.WriteByte(0x12); WriteSized(s, v, 4); }
                else { s.WriteByte(0x13); WriteSized(s, v, 8); }
                break;
            }
            case float or double:
            {
                s.WriteByte(0x23);
                Span<byte> b8 = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(b8, Convert.ToDouble(value));
                s.Write(b8);
                break;
            }
            case byte[] bytes:
                WriteHeader(s, 0x4, bytes.Length);
                s.Write(bytes);
                break;
            case string str:
            {
                bool ascii = str.All(c => c < 128);
                if (ascii)
                {
                    WriteHeader(s, 0x5, str.Length);
                    s.Write(Encoding.ASCII.GetBytes(str));
                }
                else
                {
                    WriteHeader(s, 0x6, str.Length);
                    s.Write(Encoding.BigEndianUnicode.GetBytes(str));
                }
                break;
            }
            case Dictionary<string, object?> dict:
            {
                WriteHeader(s, 0xD, dict.Count);
                int self = refs[obj!];
                // Klucze i wartości leżą zaraz po słowniku w kolejności Flatten.
                var (keys, values) = ChildIndexes(dict, self, all);
                foreach (var k in keys) WriteSized(s, k, refSize);
                foreach (var v in values) WriteSized(s, v, refSize);
                break;
            }
            case System.Collections.IList list:
            {
                WriteHeader(s, 0xA, list.Count);
                int self = refs[obj!];
                foreach (var child in ListChildIndexes(list, self, all)) WriteSized(s, child, refSize);
                break;
            }
            default:
                throw new NotSupportedException("Plist: nieobsługiwany typ " + value.GetType().Name);
        }
    }

    /// <summary>Indeksy kluczy i wartości słownika (Flatten: najpierw wszystkie klucze, potem każda wartość z poddrzewem).</summary>
    private static (List<int> Keys, List<int> Values) ChildIndexes(Dictionary<string, object?> dict, int self, List<object?> all)
    {
        var keys = new List<int>();
        int pos = self + 1;
        for (int i = 0; i < dict.Count; i++) keys.Add(pos++);
        var values = new List<int>();
        foreach (var value in dict.Values)
        {
            values.Add(pos);
            pos += Size(value);
        }
        return (keys, values);
    }

    private static List<int> ListChildIndexes(System.Collections.IList list, int self, List<object?> all)
    {
        var result = new List<int>();
        int pos = self + 1;
        foreach (var item in list)
        {
            result.Add(pos);
            pos += Size(item);
        }
        return result;
    }

    /// <summary>Ile pozycji zajmuje obiekt z poddrzewem po spłaszczeniu.</summary>
    private static int Size(object? obj) => obj switch
    {
        Dictionary<string, object?> d => 1 + d.Count + d.Values.Sum(Size),
        byte[] => 1,
        System.Collections.IList l => 1 + l.Cast<object?>().Sum(Size),
        _ => 1,
    };

    private static void WriteHeader(Stream s, int type, int length)
    {
        if (length < 15)
        {
            s.WriteByte((byte)((type << 4) | length));
            return;
        }
        s.WriteByte((byte)((type << 4) | 0xF));
        if (length <= byte.MaxValue) { s.WriteByte(0x10); s.WriteByte((byte)length); }
        else if (length <= ushort.MaxValue) { s.WriteByte(0x11); WriteSized(s, length, 2); }
        else { s.WriteByte(0x12); WriteSized(s, length, 4); }
    }

    private static void WriteSized(Stream s, long value, int size)
    {
        for (int i = size - 1; i >= 0; i--) s.WriteByte((byte)(value >> (8 * i)));
    }

    // ---------------------------------------------------------------- pomocnicze

    public static long? Int(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v switch
    {
        long l => l,
        bool b => b ? 1 : 0,
        double x => (long)x,
        _ => null,
    } : null;

    public static byte[]? Data(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v as byte[] : null;
    public static string? Str(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v as string : null;
    public static bool Bool(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) && v is true;
}
