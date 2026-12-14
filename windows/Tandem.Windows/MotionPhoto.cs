using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Tandem;

/// <summary>
/// Live Photo z iPhone'a ↔ Motion Photo (format Samsunga/Google, który odtwarza Galeria Windows i Android).
/// Port konwersji z aplikacji Flick: zdjęcie i film zostają bit w bit, dochodzi tylko XMP i doklejony film.
/// <list type="bullet">
/// <item>HEIC: element XMP w <c>meta</c> (dane na początku <c>mdat</c>) + boks <c>mpvd</c> z filmem i trailerem SEF.</item>
/// <item>JPEG: segment APP1 z XMP zaraz po SOI + film doklejony na końcu (format Google).</item>
/// </list>
/// </summary>
public static class MotionPhoto
{
    public const long MaxStillBytes = 100L * 1024 * 1024;
    public const long MaxVideoBytes = 300L * 1024 * 1024;
    private const int DefaultTimestampUs = 1_500_000;

    public enum StillFormat { Jpeg, Heic }

    public sealed record Info(StillFormat Format, int StillEnd, int VideoOffset, int VideoEnd, string VideoMime, long? TimestampUs);

    // ================================================================ składanie

    /// <summary>
    /// Skleja zdjęcie (HEIC albo JPEG) i film w Motion Photo zapisane w <paramref name="output"/>.
    /// Wynik jest sprawdzany (parser musi go rozpoznać, a wyciągnięty film musi być identyczny). Rzuca przy błędzie.
    /// </summary>
    public static void Compose(string stillPath, string videoPath, string output, double stillTimeSeconds = 0)
    {
        if (new FileInfo(stillPath).Length > MaxStillBytes) throw new MotionPhotoException("Zdjęcie jest zbyt duże");
        if (new FileInfo(videoPath).Length > MaxVideoBytes) throw new MotionPhotoException("Film jest zbyt duży");
        var still = File.ReadAllBytes(stillPath);
        var mov = File.ReadAllBytes(videoPath);
        if (mov.Length < 12 || !TagAt(mov, 4, "ftyp")) throw new MotionPhotoException("Film nie jest plikiem MOV/MP4");
        if (IsValidMotionPhoto(still)) throw new MotionPhotoException("Zdjęcie już jest Motion Photo");

        int timestampUs = stillTimeSeconds > 0 ? (int)Math.Round(stillTimeSeconds * 1_000_000) : DefaultTimestampUs;
        byte[] built = DetectStill(still) switch
        {
            StillFormat.Heic => BuildHeic(still, mov, timestampUs),
            StillFormat.Jpeg => BuildJpeg(still, mov, timestampUs),
            _ => throw new MotionPhotoException("Zdjęcie nie jest w formacie HEIC ani JPEG"),
        };

        var info = Parse(built) ?? throw new MotionPhotoException("Wynik nie jest rozpoznawany jako Motion Photo");
        if (!built.AsSpan(info.VideoOffset, info.VideoEnd - info.VideoOffset).SequenceEqual(mov))
            throw new MotionPhotoException("Film w wyniku różni się od oryginału");

        var temp = output + ".tmp";
        File.WriteAllBytes(temp, built);
        File.Move(temp, output, overwrite: true);
    }

    /// <summary>Rozdziela Motion Photo na zdjęcie i film (bez zmiany bajtów). Null, gdy to nie Motion Photo.</summary>
    public static (string Still, string Video, double StillTimeSeconds)? Split(string path, string folder)
    {
        if (new FileInfo(path).Length > MaxStillBytes + MaxVideoBytes) return null;
        if (!LooksLikeMotionPhoto(path)) return null;
        var data = File.ReadAllBytes(path);
        Info? info;
        try { info = Parse(data); }
        catch (MotionPhotoException) { return null; }
        if (info is null) return null;

        var baseName = Path.GetFileNameWithoutExtension(path);
        var stillExt = info.Format == StillFormat.Heic ? ".heic" : ".jpg";
        var videoExt = info.VideoMime == "video/quicktime" ? ".mov" : ".mp4";
        Directory.CreateDirectory(folder);
        var still = FileNames.UniquePath(folder, baseName + stillExt);
        var video = FileNames.UniquePath(folder, baseName + videoExt);
        File.WriteAllBytes(still, data.AsSpan(0, info.StillEnd).ToArray());
        File.WriteAllBytes(video, data.AsSpan(info.VideoOffset, info.VideoEnd - info.VideoOffset).ToArray());
        double ts = info.TimestampUs is > 0 ? info.TimestampUs.Value / 1_000_000.0 : 0;
        return (still, video, ts);
    }

    /// <summary>Prawdziwe Motion Photo (sama deklaracja w XMP bez filmu – np. zdjęcie wycięte z Motion Photo – się nie liczy).</summary>
    private static bool IsValidMotionPhoto(byte[] data)
    {
        try { return Parse(data) is not null; }
        catch (MotionPhotoException) { return false; }
    }

    /// <summary>Tanie sprawdzenie: XMP z deklaracją Motion Photo leży na początku pliku.</summary>
    public static bool LooksLikeMotionPhoto(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var head = new byte[(int)Math.Min(f.Length, 768 * 1024)];
            f.ReadExactly(head);
            var text = Encoding.Latin1.GetString(head);
            return text.Contains("GCamera:MotionPhoto") || text.Contains("GCamera:MicroVideo");
        }
        catch (IOException) { return false; }
    }

    // ---------------------------------------------------------------- HEIC (Samsung)

    private static byte[] BuildHeic(byte[] heic, byte[] mov, int timestampUs)
    {
        // Długość trailera nie zależy od wartości offsetu – liczymy ją na próbce.
        int sefdLength = BuildSefd(0, mov.Length).Length;
        int payloadLength = mov.Length + sefdLength;
        var xmp = Encoding.UTF8.GetBytes(BuildXmp("image/heic", "video/quicktime", payloadLength, timestampUs, 8));
        var still = HeifAddXmpItem(heic, xmp);
        const int mpvdHeader = 8;
        var sefd = BuildSefd(still.Length + mpvdHeader, mov.Length);

        using var ms = new MemoryStream(still.Length + mpvdHeader + payloadLength);
        ms.Write(still);
        WriteU32(ms, (uint)(mpvdHeader + payloadLength));
        ms.Write("mpvd"u8);
        ms.Write(mov);
        ms.Write(sefd);
        return ms.ToArray();
    }

    /// <summary>Trailer Samsung SEF w boksie <c>sefd</c>: MotionPhoto_Data ("mpv2" + offset + długość, BE) i MotionPhoto_Version.</summary>
    private static byte[] BuildSefd(int videoOffset, int videoLength)
    {
        static byte[] Block(int type, string name, byte[] data)
        {
            var n = Encoding.Latin1.GetBytes(name);
            using var b = new MemoryStream();
            b.Write([0, 0, (byte)(type & 255), (byte)(type >> 8)]);
            WriteU32Le(b, (uint)n.Length);
            b.Write(n);
            b.Write(data);
            return b.ToArray();
        }

        using var d1 = new MemoryStream();
        d1.Write("mpv2"u8);
        WriteU32(d1, (uint)videoOffset);
        WriteU32(d1, (uint)videoLength);
        var b1 = Block(0x0a30, "MotionPhoto_Data", d1.ToArray());
        var b2 = Block(0x0a31, "MotionPhoto_Version", "mpv3"u8.ToArray());

        using var sefh = new MemoryStream();
        sefh.Write("SEFH"u8);
        WriteU32Le(sefh, 107);
        WriteU32Le(sefh, 2);
        sefh.Write([0, 0, 0x30, 0x0a]);
        WriteU32Le(sefh, (uint)(b1.Length + b2.Length)); // offset wstecz od SEFH do bloku 1
        WriteU32Le(sefh, (uint)b1.Length);
        sefh.Write([0, 0, 0x31, 0x0a]);
        WriteU32Le(sefh, (uint)b2.Length);
        WriteU32Le(sefh, (uint)b2.Length);
        var sefhBytes = sefh.ToArray();

        using var sef = new MemoryStream();
        sef.Write(b1);
        sef.Write(b2);
        sef.Write(sefhBytes);
        WriteU32Le(sef, (uint)sefhBytes.Length);
        sef.Write("SEFT"u8);
        var sefBytes = sef.ToArray();

        using var box = new MemoryStream();
        WriteU32(box, (uint)(8 + sefBytes.Length));
        box.Write("sefd"u8);
        box.Write(sefBytes);
        return box.ToArray();
    }

    private static string BuildXmp(string stillMime, string videoMime, int videoPayloadLength, int timestampUs, int stillPadding) =>
        "<?xpacket begin='\uFEFF' id='W5M0MpCehiHzreSzNTczkc9d'?>\n" +
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"Adobe XMP Core 5.1.0-jc003\">\n" +
        "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
        "    <rdf:Description xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" " +
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" rdf:about=\"\" " +
        "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" " +
        $"GCamera:MotionPhotoPresentationTimestampUs=\"{timestampUs}\">\n" +
        "      <Container:Directory>\n" +
        "        <rdf:Seq>\n" +
        "          <rdf:li rdf:parseType=\"Resource\">\n" +
        $"            <Container:Item Item:Mime=\"{stillMime}\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"{stillPadding}\"/>\n" +
        "          </rdf:li>\n" +
        "          <rdf:li rdf:parseType=\"Resource\">\n" +
        $"            <Container:Item Item:Mime=\"{videoMime}\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{videoPayloadLength}\" Item:Padding=\"0\"/>\n" +
        "          </rdf:li>\n" +
        "        </rdf:Seq>\n" +
        "      </Container:Directory>\n" +
        "    </rdf:Description>\n" +
        "  </rdf:RDF>\n" +
        "</x:xmpmeta>\n" +
        "<?xpacket end='w'?>";

    // ---------------------------------------------------------------- JPEG (Google)

    private static byte[] BuildJpeg(byte[] jpeg, byte[] mov, int timestampUs)
    {
        var xmp = Encoding.UTF8.GetBytes(BuildXmp("image/jpeg", "video/quicktime", mov.Length, timestampUs, 0));
        var header = "http://ns.adobe.com/xap/1.0/\0"u8;
        int segmentLength = 2 + header.Length + xmp.Length;
        if (segmentLength > 0xFFFF) throw new MotionPhotoException("XMP jest zbyt duże");
        // Koniec samego zdjęcia (za FFD9) – na wypadek śmieci na końcu pliku.
        int end = JpegEnd(jpeg);

        using var ms = new MemoryStream(jpeg.Length + segmentLength + mov.Length + 4);
        ms.Write(jpeg, 0, 2); // SOI
        ms.Write([0xFF, 0xE1, (byte)(segmentLength >> 8), (byte)(segmentLength & 255)]);
        ms.Write(header);
        ms.Write(xmp);
        ms.Write(jpeg, 2, end - 2);
        ms.Write(mov);
        return ms.ToArray();
    }

    private static int JpegEnd(byte[] d)
    {
        for (int i = d.Length - 2; i >= 2; i--)
            if (d[i] == 0xFF && d[i + 1] == 0xD9) return i + 2;
        throw new MotionPhotoException("Uszkodzony JPEG (brak FFD9)");
    }

    // ================================================================ HEIF

    private readonly record struct Box(string Type, int Start, int Size, int HeaderSize)
    {
        public int End => Start + Size;
        public int PayloadStart => Start + HeaderSize;
    }

    private static List<Box> ReadBoxes(byte[] d, int start, int end)
    {
        var list = new List<Box>();
        int p = start;
        while (p + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p));
            var type = Encoding.Latin1.GetString(d, p + 4, 4);
            int header = 8;
            if (size == 1)
            {
                if (p + 16 > end) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(p + 8));
                header = 16;
            }
            else if (size == 0) size = end - p;
            if (size < header || p + size > end) break;
            list.Add(new Box(type, p, (int)size, header));
            p += (int)size;
        }
        return list;
    }

    private sealed record Extent(long Offset, long Length, int OffsetPos, int OffsetSize);
    private sealed record IlocItem(int ItemId, int ConstructionMethod, long BaseOffset, int BaseOffsetPos, int BaseOffsetSize, List<Extent> Extents);
    private sealed record Iloc(int Version, int OffsetSize, int LengthSize, int BaseOffsetSize, int IndexSize, int ItemCountPos, List<IlocItem> Items);

    private static long ReadUInt(byte[] d, int pos, int size)
    {
        long v = 0;
        for (int i = 0; i < size; i++) v = (v << 8) | d[pos + i];
        return v;
    }

    private static void WriteUInt(byte[] d, int pos, int size, long value)
    {
        for (int i = size - 1; i >= 0; i--)
        {
            d[pos + i] = (byte)(value & 0xFF);
            value >>= 8;
        }
    }

    private static Iloc ParseIloc(byte[] d, Box iloc)
    {
        int p = iloc.PayloadStart;
        int version = d[p];
        if (version > 1) throw new MotionPhotoException($"iloc w wersji {version} nie jest obsługiwany");
        p += 4;
        int offsetSize = d[p] >> 4, lengthSize = d[p] & 15, baseOffsetSize = d[p + 1] >> 4;
        int indexSize = version == 1 ? d[p + 1] & 15 : 0;
        p += 2;
        int countPos = p;
        int count = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p));
        p += 2;
        var items = new List<IlocItem>();
        for (int i = 0; i < count; i++)
        {
            int id = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p));
            p += 2;
            int cm = 0;
            if (version == 1)
            {
                cm = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p)) & 15;
                p += 2;
            }
            p += 2; // data_reference_index
            int basePos = p;
            long baseOffset = ReadUInt(d, p, baseOffsetSize);
            p += baseOffsetSize;
            int extentCount = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p));
            p += 2;
            var extents = new List<Extent>();
            for (int e = 0; e < extentCount; e++)
            {
                p += indexSize;
                int offPos = p;
                long off = ReadUInt(d, p, offsetSize);
                p += offsetSize;
                long len = ReadUInt(d, p, lengthSize);
                p += lengthSize;
                extents.Add(new Extent(off, len, offPos, offsetSize));
            }
            items.Add(new IlocItem(id, cm, baseOffset, basePos, baseOffsetSize, extents));
        }
        return new Iloc(version, offsetSize, lengthSize, baseOffsetSize, indexSize, countPos, items);
    }

    private static List<int> ReadItemIds(byte[] d, Box iinf)
    {
        int ver = d[iinf.PayloadStart];
        int first = iinf.PayloadStart + 4 + (ver == 0 ? 2 : 4);
        var ids = new List<int>();
        foreach (var infe in ReadBoxes(d, first, iinf.End))
        {
            int p = infe.PayloadStart;
            if (d[p] < 2) continue;
            ids.Add(d[p] == 2 ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p + 4)) : (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 4)));
        }
        return ids;
    }

    /// <summary>
    /// Dokłada do HEIC element <c>mime</c> (application/rdf+xml) z XMP. Dane trafiają na początek <c>mdat</c>
    /// (jak u Samsunga), a dotychczasowe rozmieszczenia w <c>iloc</c> są przesunięte. Piksele zostają bit w bit.
    /// </summary>
    private static byte[] HeifAddXmpItem(byte[] heic, byte[] xmp)
    {
        var top = ReadBoxes(heic, 0, heic.Length);
        var meta = top.FirstOrDefault(b => b.Type == "meta");
        var mdat = top.FirstOrDefault(b => b.Type == "mdat");
        if (meta.Type is null || mdat.Type is null) throw new MotionPhotoException("HEIC bez boksu meta lub mdat");
        if (mdat.Start < meta.End) throw new MotionPhotoException("mdat przed meta nie jest obsługiwany");

        var children = ReadBoxes(heic, meta.PayloadStart + 4, meta.End);
        var iinf = children.FirstOrDefault(b => b.Type == "iinf");
        var ilocBox = children.FirstOrDefault(b => b.Type == "iloc");
        if (iinf.Type is null || ilocBox.Type is null) throw new MotionPhotoException("Brak iinf/iloc w meta");

        var work = (byte[])heic.Clone();
        var info = ParseIloc(work, ilocBox);
        if (info.Version == 1 && info.IndexSize != 0) throw new MotionPhotoException("iloc z index_size nie jest obsługiwany");

        int iinfVer = work[iinf.PayloadStart];
        int iinfCountPos = iinf.PayloadStart + 4;
        var ids = ReadItemIds(heic, iinf);
        int newId = (ids.Count == 0 ? 0 : ids.Max()) + 1;
        if (newId > 0xFFFF) throw new MotionPhotoException("Brak wolnego item_ID");

        // nowy infe (v2): ver/flags, item_ID, protection=0, 'mime', name "", content_type
        using var infeBody = new MemoryStream();
        infeBody.Write([2, 0, 0, 0, (byte)(newId >> 8), (byte)(newId & 255), 0, 0]);
        infeBody.Write("mime"u8);
        infeBody.WriteByte(0);
        infeBody.Write("application/rdf+xml"u8);
        infeBody.WriteByte(0);
        using var infe = new MemoryStream();
        WriteU32(infe, (uint)(8 + infeBody.Length));
        infe.Write("infe"u8);
        infe.Write(infeBody.ToArray());
        var infeBytes = infe.ToArray();

        // nowy wpis iloc (cm=0, base=0, 1 extent)
        using var entry = new MemoryStream();
        entry.Write([(byte)(newId >> 8), (byte)(newId & 255)]);
        if (info.Version == 1) entry.Write([0, 0]);
        entry.Write([0, 0]);
        entry.Write(new byte[info.BaseOffsetSize]);
        entry.Write([0, 1]);
        int entryOffsetPos = (int)entry.Length;
        entry.Write(new byte[info.OffsetSize]);
        var lenBytes = new byte[info.LengthSize];
        WriteUInt(lenBytes, 0, info.LengthSize, xmp.Length);
        entry.Write(lenBytes);
        var entryBytes = entry.ToArray();

        int delta = infeBytes.Length + entryBytes.Length; // o tyle rośnie meta
        int shift = delta + xmp.Length;                   // o tyle przesuwają się dane w mdat

        foreach (var item in info.Items)
        {
            if (item.ConstructionMethod != 0) continue;
            if (item.BaseOffsetSize > 0 && item.BaseOffset != 0)
                WriteUInt(work, item.BaseOffsetPos, item.BaseOffsetSize, item.BaseOffset + shift);
            else
                foreach (var e in item.Extents) WriteUInt(work, e.OffsetPos, e.OffsetSize, e.Offset + shift);
        }

        WriteUInt(entryBytes, entryOffsetPos, info.OffsetSize, mdat.PayloadStart + delta);

        if (iinfVer == 0)
            BinaryPrimitives.WriteUInt16BigEndian(work.AsSpan(iinfCountPos), (ushort)(BinaryPrimitives.ReadUInt16BigEndian(work.AsSpan(iinfCountPos)) + 1));
        else
            BinaryPrimitives.WriteUInt32BigEndian(work.AsSpan(iinfCountPos), BinaryPrimitives.ReadUInt32BigEndian(work.AsSpan(iinfCountPos)) + 1);
        BinaryPrimitives.WriteUInt16BigEndian(work.AsSpan(info.ItemCountPos), (ushort)(BinaryPrimitives.ReadUInt16BigEndian(work.AsSpan(info.ItemCountPos)) + 1));

        byte[] WithExtra(Box b, byte[] extra)
        {
            var bytes = new byte[b.Size + extra.Length];
            Array.Copy(work, b.Start, bytes, 0, b.Size);
            Array.Copy(extra, 0, bytes, b.Size, extra.Length);
            BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
            return bytes;
        }

        using var newMeta = new MemoryStream();
        newMeta.Write(work, meta.PayloadStart, 4);
        int cursor = meta.PayloadStart + 4;
        foreach (var c in children)
        {
            if (c.Start > cursor) newMeta.Write(work, cursor, c.Start - cursor);
            if (c.Type == "iinf") newMeta.Write(WithExtra(c, infeBytes));
            else if (c.Type == "iloc") newMeta.Write(WithExtra(c, entryBytes));
            else newMeta.Write(work, c.Start, c.Size);
            cursor = c.End;
        }
        if (cursor < meta.End) newMeta.Write(work, cursor, meta.End - cursor);
        var metaBody = newMeta.ToArray();

        using var output = new MemoryStream(heic.Length + shift + 16);
        output.Write(work, 0, meta.Start);
        WriteU32(output, (uint)(8 + metaBody.Length));
        output.Write("meta"u8);
        output.Write(metaBody);
        if (mdat.Start > meta.End) output.Write(work, meta.End, mdat.Start - meta.End);
        long newMdatSize = (long)mdat.Size + xmp.Length;
        if (mdat.HeaderSize == 16)
        {
            WriteU32(output, 1);
            output.Write("mdat"u8);
            var big = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(big, (ulong)newMdatSize);
            output.Write(big);
        }
        else
        {
            WriteU32(output, (uint)newMdatSize);
            output.Write("mdat"u8);
        }
        output.Write(xmp);
        output.Write(work, mdat.PayloadStart, work.Length - mdat.PayloadStart);
        return output.ToArray();
    }

    // ================================================================ odczyt

    private static readonly HashSet<string> HeicBrands = ["heic", "heix", "mif1", "msf1", "hevc"];

    private static StillFormat? DetectStill(byte[] d)
    {
        if (d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return StillFormat.Jpeg;
        if (d.Length > 12 && TagAt(d, 4, "ftyp") && HeicBrands.Contains(Encoding.Latin1.GetString(d, 8, 4))) return StillFormat.Heic;
        return null;
    }

    /// <summary>Null = to nie Motion Photo. Rzuca, gdy XMP deklaruje Motion Photo, a struktura się nie zgadza.</summary>
    public static Info? Parse(byte[] d)
    {
        if (DetectStill(d) is not { } format) return null;
        if (FindMotionXmp(d) is not { } xmp) return null;

        var ts = Regex.Match(xmp, "GCamera:MotionPhotoPresentationTimestampUs=\"(-?\\d+)\"");
        long? timestamp = ts.Success ? long.Parse(ts.Groups[1].Value) : null;

        string mime = "video/mp4";
        long declared = 0;
        foreach (Match m in Regex.Matches(xmp, "<Container:Item\\b([^>]*?)/?>", RegexOptions.Singleline))
        {
            var attrs = Regex.Matches(m.Groups[1].Value, "([\\w:]+)\\s*=\\s*\"([^\"]*)\"")
                .ToDictionary(a => a.Groups[1].Value, a => a.Groups[2].Value);
            var semantic = attrs.GetValueOrDefault("Item:Semantic");
            var itemMime = attrs.GetValueOrDefault("Item:Mime") ?? "";
            if (semantic == "MotionPhoto" || itemMime.StartsWith("video/"))
            {
                if (itemMime.Length > 0) mime = itemMime;
                long.TryParse(attrs.GetValueOrDefault("Item:Length"), out declared);
                break;
            }
        }
        if (declared <= 0)
        {
            var mv = Regex.Match(xmp, "GCamera:MicroVideoOffset=\"(\\d+)\"");
            if (mv.Success) declared = long.Parse(mv.Groups[1].Value);
        }
        if (declared <= 0 || declared >= d.Length)
            throw new MotionPhotoException("XMP deklaruje Motion Photo bez poprawnej długości filmu");

        int videoOffset = (int)(d.Length - declared);
        if (!TagAt(d, videoOffset + 4, "ftyp"))
        {
            int lo = Math.Max(0, videoOffset - 4096), hi = Math.Min(d.Length - 8, videoOffset + 4096);
            int found = -1;
            for (int i = lo; i <= hi; i++)
                if (TagAt(d, i + 4, "ftyp")) { found = i; break; }
            if (found < 0) throw new MotionPhotoException("Brak boksu ftyp w miejscu wskazanym przez XMP");
            videoOffset = found;
        }

        int videoEnd = WalkBoxes(d, videoOffset, d.Length);
        if (videoEnd <= videoOffset + 8) throw new MotionPhotoException("Nie udało się odczytać boksów filmu");

        int stillEnd;
        if (format == StillFormat.Heic)
        {
            int box = videoOffset - 8;
            if (box < 0 || !TagAt(d, box + 4, "mpvd")) throw new MotionPhotoException("HEIC Motion Photo bez boksu mpvd");
            if (BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(box)) != d.Length - box)
                throw new MotionPhotoException("Boks mpvd ma zły rozmiar");
            stillEnd = box;
        }
        else
        {
            stillEnd = -1;
            for (int i = videoOffset - 2; i >= Math.Max(2, videoOffset - 8192); i--)
                if (d[i] == 0xFF && d[i + 1] == 0xD9) { stillEnd = i + 2; break; }
            if (stillEnd < 0) throw new MotionPhotoException("Nie znaleziono końca JPEG przed filmem");
        }
        return new Info(format, stillEnd, videoOffset, videoEnd, mime, timestamp);
    }

    private static string? FindMotionXmp(byte[] d)
    {
        var text = Encoding.Latin1.GetString(d, 0, Math.Min(d.Length, 2 << 20));
        int from = 0;
        while (true)
        {
            int start = text.IndexOf("<x:xmpmeta", from, StringComparison.Ordinal);
            if (start < 0) return null;
            int end = text.IndexOf("</x:xmpmeta>", start, StringComparison.Ordinal);
            if (end < 0) return null;
            var block = text.Substring(start, end + 12 - start);
            if (block.Contains("GCamera:MotionPhoto=") || block.Contains("GCamera:MicroVideo=")) return block;
            from = end + 12;
        }
    }

    /// <summary>Idzie po boksach od start; zwraca koniec ostatniego poprawnego (zatrzymuje się na <c>sefd</c>).</summary>
    private static int WalkBoxes(byte[] d, int start, int end)
    {
        int p = start;
        while (p + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p));
            bool printable = true;
            for (int i = 4; i < 8; i++)
            {
                byte c = d[p + i];
                if (!(c is >= 0x20 and <= 0x7e || c == 0xA9)) { printable = false; break; }
            }
            if (!printable || TagAt(d, p + 4, "sefd")) break;
            if (size == 1)
            {
                if (p + 16 > end) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(p + 8));
            }
            else if (size == 0) size = end - p;
            if (size < 8 || p + size > end) break;
            p += (int)size;
        }
        return p;
    }

    private static bool TagAt(byte[] d, int offset, string tag)
    {
        if (offset < 0 || offset + tag.Length > d.Length) return false;
        for (int i = 0; i < tag.Length; i++)
            if (d[offset + i] != tag[i]) return false;
        return true;
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32Le(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }
}

public sealed class MotionPhotoException(string message) : Exception(message);
