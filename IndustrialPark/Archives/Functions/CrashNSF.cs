using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace IndustrialPark.Archives;

// Crash Bandicoot NSF files as EvilEngine assets (the evilengine repo's docs/crash_gool.md).
//
// Every entry of the NSF becomes an asset of its own, tagged with its format's name (GOOL, ZDAT, WGEO, ...;
// texture pages are TPAG), holding the entry exactly as it was in its page, little-endian: what EvilEngine's
// zCrashAssets reads. Then, from the zones (ZDAT entries):
//   - a CENV (Crash Environment) asset listing every zone, so the level's scenery draws and is solid;
//   - a CENT (Crash Entity) asset for each object a zone places (its entity items): the GOOL executable it runs,
//     its subtype, and its entity data (spawn flags, group, ID, mode flags or rotation, and its path, in meters),
//     and optionally its zone's data (flags, box, water, lighting).
// CENT and CENV assets are big-endian, like every other asset in a GameCube HIP.
public class CrashNSFImportOptions
{
    public bool ImportEntries = true;          // the entries themselves (GOOL, ZDAT, WGEO, TPAG, ...)
    public bool ImportUnusedEntries = false;   // also ADIO, LDAT and LINK entries, which EvilEngine doesn't use
    public bool CreateEnvironment = true;      // a CENV listing the zones
    public bool CreateEntities = true;         // a CENT for each object the zones place
    public bool SpawnOnStart = true;           // CENT_FLAG_SPAWN_ON_START (otherwise they wait for Run)
    public bool IncludeZoneData = true;        // CENT_FLAG_ZONE: the zone's flags, box, water and lighting
    public bool SkipUnspawnable = true;        // entities whose group isn't 3 (c1 never spawns them)
    public float WorldScale = 1.0f;            // GOOL_WORLD_SCALE in zGoolEventBridge.cpp
    public float OriginX, OriginY, OriginZ;    // gGoolWorldOrigin, meters
    public float UnitsPerMeter = 204800.0f;    // gGoolUnitsPerMeter
    public bool PlayerPack = false;            // Crash's player pack (PLC1.HIP): only Crash and what he uses; no
                                               // environment or zone objects (a PLYR asset places him)
}

public class CrashNSFAsset
{
    public string Name;
    public string TypeCode; // four characters
    public byte[] Data;
}

public static class CrashNSF
{
    public const int PageSize = 0x10000;
    public const int SectorSize = 0x800;
    public const ushort MagicPage = 0x1234;
    public const ushort MagicCompressed = 0x1235;
    public const uint MagicEntry = 0x0100FFFF;

    // zCrashEntAsset::flags (crash/zGoolObject.h)
    public const uint CENT_FLAG_SPAWN_ON_START = 0x1;
    public const uint CENT_FLAG_USE_POSITION = 0x2;
    public const uint CENT_FLAG_ENTITY = 0x80;
    public const uint CENT_FLAG_ZONE = 0x100;

    private const ushort BaseFlags = 0x1D; // enabled, valid, visible in cutscenes, receives shadows

    private const string AlphaMap = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_!";

    // Entry type -> asset type (c1 formats/<name>.h)
    private static readonly Dictionary<int, string> EntryTags = new()
    {
        { 1, "SVTX" }, { 2, "TGEO" }, { 3, "WGEO" }, { 4, "SLST" }, { 5, "TPAG" }, { 6, "LDAT" }, { 7, "ZDAT" },
        { 11, "GOOL" }, { 12, "ADIO" }, { 13, "MIDI" }, { 14, "INST" }, { 15, "IMAG" }, { 16, "LINK" },
        { 17, "MDAT" }, { 18, "IPAL" }, { 19, "PBAK" }, { 20, "CVTX" },
    };

    // The ones EvilEngine reads (zCrashAssets.cpp gCrashAssetTags)
    private static readonly HashSet<string> UsedTags = new()
    {
        "CVTX", "GOOL", "IMAG", "INST", "IPAL", "MDAT", "MIDI", "PBAK", "SLST", "SVTX", "TGEO", "WGEO", "ZDAT", "TPAG",
    };

    public static string EIDToString(uint eid)
    {
        if ((eid & 1) == 0)
            return $"[{eid:X}]";
        char[] c = new char[5];
        eid >>= 1;
        for (int i = 4; i >= 0; i--)
        {
            c[i] = AlphaMap[(int)(eid & 0x3F)];
            eid >>= 6;
        }
        return new string(c);
    }

    // The other way: five characters of the EID alphabet, or [hex]; empty (or anything else) is 0
    public static uint StringToEID(string s)
    {
        s = s?.Trim() ?? "";
        if (s.StartsWith('[') && s.EndsWith(']') &&
            uint.TryParse(s[1..^1], System.Globalization.NumberStyles.HexNumber, null, out uint raw))
            return raw;
        if (s.Length != 5)
            return 0;
        uint eid = 0;
        foreach (char ch in s)
        {
            int i = AlphaMap.IndexOf(ch);
            if (i < 0)
                return 0;
            eid = (eid << 6) | (uint)i;
        }
        return (eid << 1) | 1;
    }

    private static ushort LE16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));
    private static uint LE32(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));

    // ------------------------------------------------------------------------------------------------------------
    // Pages
    // ------------------------------------------------------------------------------------------------------------

    // c1 NSPageDecompress (and CrashEdit's NSF.ReadChunk): a compressed page, from offset; offset moves past it
    private static byte[] Decompress(byte[] src, ref int offset)
    {
        if (offset + 12 > src.Length)
            throw new InvalidDataException("compressed page header past the end of the file");
        int length = (int)LE32(src, offset + 4);
        int skip = (int)LE32(src, offset + 8);
        if (length < 0 || length > PageSize || skip < 0)
            throw new InvalidDataException("compressed page with a bad length");
        offset += 12;

        byte[] dst = new byte[PageSize];
        int d = 0;
        while (d < length)
        {
            if (offset >= src.Length)
                throw new InvalidDataException("compressed page runs past the end of the file");
            int prefix = src[offset++];
            if ((prefix & 0x80) != 0)
            {
                if (offset >= src.Length)
                    throw new InvalidDataException("compressed page runs past the end of the file");
                int data = (prefix << 8) | src[offset++];
                int span = data & 7;
                int seek = (data >> 3) & 0xFFF;
                span = span == 7 ? 0x40 : span + 3;
                if (d < seek || d + span > PageSize)
                    throw new InvalidDataException("compressed page with a bad back reference");
                for (int i = 0; i < span; i++, d++)
                    dst[d] = dst[d - seek];
            }
            else
            {
                if (offset + prefix > src.Length || d + prefix > PageSize)
                    throw new InvalidDataException("compressed page with a bad literal run");
                Array.Copy(src, offset, dst, d, prefix);
                offset += prefix;
                d += prefix;
            }
        }

        offset += skip;
        int remainder = PageSize - length;
        if (offset + remainder > src.Length || d + remainder > PageSize)
            throw new InvalidDataException("compressed page's uncompressed end runs past the end of the file");
        Array.Copy(src, offset, dst, d, remainder);
        offset += remainder;
        return dst;
    }

    // Every page of an NSF, decompressed, in file order (a prelude's copies included)
    public static List<byte[]> ReadPages(byte[] nsf, List<string> log)
    {
        var pages = new List<byte[]>();
        int offset = 0;
        bool skipped = false;

        while (offset + 12 <= nsf.Length)
        {
            ushort magic = LE16(nsf, offset);
            if (magic == MagicPage)
            {
                if (offset + PageSize > nsf.Length)
                {
                    log.Add($"  page at 0x{offset:X} is cut short by the end of the file; left out");
                    break;
                }
                byte[] page = new byte[PageSize];
                Array.Copy(nsf, offset, page, 0, PageSize);
                pages.Add(page);
                offset += PageSize;
            }
            else if (magic == MagicCompressed)
            {
                int start = offset;
                try
                {
                    pages.Add(Decompress(nsf, ref offset));
                }
                catch (InvalidDataException ex)
                {
                    log.Add($"  compressed page at 0x{start:X}: {ex.Message}; stopped reading");
                    break;
                }
            }
            else
            {
                // not a page (a loading image before the pages, padding): on to the next sector
                if (!skipped)
                    log.Add($"  no page at 0x{offset:X}; looking for the next one sector by sector");
                skipped = true;
                offset = (offset / SectorSize + 1) * SectorSize;
            }
        }
        return pages;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Entries
    // ------------------------------------------------------------------------------------------------------------

    public class Entry
    {
        public uint EID;
        public int Type;
        public string Name;
        public string Tag;
        public byte[] Data;

        public int ItemCount => Type == 5 ? 0 : (int)LE32(Data, 12);

        public byte[] Item(int i)
        {
            if (i < 0 || i >= ItemCount)
                return null;
            int start = (int)LE32(Data, 16 + i * 4);
            int end = (int)LE32(Data, 16 + (i + 1) * 4);
            if (start < 0 || end < start || end > Data.Length)
                return null;
            byte[] item = new byte[end - start];
            Array.Copy(Data, start, item, 0, item.Length);
            return item;
        }
    }

    // The entries of the pages: texture pages whole, the others' entries as they were in their pages. The first of
    // several entries with the same EID (an NSF's prelude repeats its first pages) is kept.
    public static List<Entry> ReadEntries(List<byte[]> pages, List<string> log)
    {
        var entries = new List<Entry>();
        var seen = new HashSet<uint>();

        foreach (byte[] page in pages)
        {
            ushort pageType = LE16(page, 2);
            if (pageType == 1)
            {
                uint eid = LE32(page, 4);
                if (seen.Add(eid))
                    entries.Add(new Entry { EID = eid, Type = 5, Name = EIDToString(eid), Tag = "TPAG", Data = page });
                continue;
            }

            int count = (int)LE32(page, 8);
            if (count < 0 || count > 256 || 16 + (count + 1) * 4 > PageSize)
            {
                log.Add($"  page {EIDToString(LE32(page, 4))}: bad entry count {count}; left out");
                continue;
            }
            for (int i = 0; i < count; i++)
            {
                int start = (int)LE32(page, 16 + i * 4);
                int end = (int)LE32(page, 16 + (i + 1) * 4);
                if (start < 0 || end > PageSize || end - start < 16 || LE32(page, start) != MagicEntry)
                {
                    log.Add($"  page {EIDToString(LE32(page, 4))}: entry {i} isn't an entry; left out");
                    continue;
                }
                byte[] data = new byte[end - start];
                Array.Copy(page, start, data, 0, data.Length);
                uint eid = LE32(data, 4);
                int type = (int)LE32(data, 8);
                int items = (int)LE32(data, 12);
                if (items < 0 || items > 128 || 16 + (items + 1) * 4 > data.Length)
                {
                    log.Add($"  entry {EIDToString(eid)}: bad item count {items}; left out");
                    continue;
                }
                if (!seen.Add(eid))
                    continue;
                EntryTags.TryGetValue(type, out string tag);
                entries.Add(new Entry { EID = eid, Type = type, Name = EIDToString(eid), Tag = tag, Data = data });
            }
        }
        return entries;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Big-endian writing
    // ------------------------------------------------------------------------------------------------------------

    private sealed class BEWriter
    {
        private readonly MemoryStream ms = new MemoryStream();
        public void U8(int v) => ms.WriteByte((byte)v);
        public void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        public void U32(uint v) { U16((int)(v >> 16)); U16((int)(v & 0xFFFF)); }
        public void S32(int v) => U32((uint)v);
        public void F32(float v) => U32(BitConverter.SingleToUInt32Bits(v));
        public byte[] ToArray() => ms.ToArray();
    }

    private static void WriteBase(BEWriter w, uint id)
    {
        w.U32(id);     // xBaseAsset::id
        w.U8(0);       // baseType: EvilEngine sets it
        w.U8(0);       // linkCount
        w.U16(BaseFlags);
    }

    // ------------------------------------------------------------------------------------------------------------
    // The whole import
    // ------------------------------------------------------------------------------------------------------------

    // ------------------------------------------------------------------------------------------------------------
    // Crash's player pack (PLC1.HIP, for EvilEngine's ScenePlayerMapping tag PLC1; docs/allgames.md)
    // ------------------------------------------------------------------------------------------------------------

    // The entries an entry refers to, of those in the NSF: GOOL executables (their data's EIDs, animations' vertex
    // animations and texture pages, other executables), vertex animation frames (their geometry) and geometry (its
    // texture pages). Any word of their items that is one of the NSF's EIDs counts.
    private static IEnumerable<uint> References(Entry e, Dictionary<uint, Entry> byEID)
    {
        if (e.Type != 11 && e.Type != 1 && e.Type != 20 && e.Type != 2)
            yield break;
        for (int i = 0; i < e.ItemCount; i++)
        {
            byte[] item = e.Item(i);
            if (item == null)
                continue;
            for (int o = 0; o + 4 <= item.Length; o += 4)
            {
                uint w = LE32(item, o);
                if ((w & 1) != 0 && w != e.EID && byEID.ContainsKey(w))
                    yield return w;
            }
        }
    }

    private static List<CrashNSFAsset> PlayerPack(List<Entry> entries, CrashNSFImportOptions opt, Func<string, uint> hash, List<string> log)
    {
        var result = new List<CrashNSFAsset>();
        var byEID = new Dictionary<uint, Entry>();
        foreach (Entry e in entries)
            byEID.TryAdd(e.EID, e);

        // Crash: the GOOL executable with exec map index 0 (c1 creates the main object, exec 0 subtype 0, from it)
        Entry crash = entries.FirstOrDefault(e => e.Type == 11 && e.Item(0) is byte[] h && h.Length >= 4 && LE32(h, 0) == 0);
        if (crash == null)
        {
            log.Add("  player pack: no GOOL executable with exec map index 0 (Crash) in this NSF; nothing made");
            return result;
        }

        // he and everything he refers to, and so on
        var keep = new List<Entry>();
        var seen = new HashSet<uint> { crash.EID };
        var queue = new Queue<Entry>();
        queue.Enqueue(crash);
        while (queue.Count > 0)
        {
            Entry e = queue.Dequeue();
            keep.Add(e);
            foreach (uint eid in References(e, byEID))
                if (seen.Add(eid))
                    queue.Enqueue(byEID[eid]);
        }

        var counts = new SortedDictionary<string, int>();
        foreach (Entry e in keep)
        {
            if (e.Tag == null || (!UsedTags.Contains(e.Tag) && !opt.ImportUnusedEntries))
                continue;
            result.Add(new CrashNSFAsset { Name = e.Name, TypeCode = e.Tag, Data = e.Data });
            counts[e.Tag] = counts.TryGetValue(e.Tag, out int n) ? n + 1 : 1;
        }
        log.Add($"  player pack: Crash is {crash.Name}; with what he uses: " + string.Join(", ", counts.Select(kv => $"{kv.Value} {kv.Key}")));

        // no CENT: a PLYR asset in each scene places him (EvilEngine makes him there, as its zCrashPlayer), and a CENT
        // that made the main object too would fight it for him
        log.Add("  Save the archive as PLC1.HIP, add PLC1 to a scene's ScenePlayerMapping line, and give the scene a");
        log.Add("  PLYR asset for him (the last one: his comes after the other players').");
        return result;
    }

    // hash: the archive's asset ID of a name (HipHopFile's Functions.BKDRHash)
    public static List<CrashNSFAsset> Import(string nsfPath, CrashNSFImportOptions opt, Func<string, uint> hash, List<string> log)
    {
        var result = new List<CrashNSFAsset>();
        string prefix = Path.GetFileNameWithoutExtension(nsfPath);
        log.Add($"{Path.GetFileName(nsfPath)}:");

        byte[] nsf = File.ReadAllBytes(nsfPath);
        List<byte[]> pages = ReadPages(nsf, log);
        List<Entry> entries = ReadEntries(pages, log);
        log.Add($"  {pages.Count} pages, {entries.Count} entries");

        if (opt.PlayerPack)
            return PlayerPack(entries, opt, hash, log);

        // the entries
        if (opt.ImportEntries)
        {
            var counts = new SortedDictionary<string, int>();
            int skipped = 0;
            foreach (Entry e in entries)
            {
                if (e.Tag == null || (!UsedTags.Contains(e.Tag) && !opt.ImportUnusedEntries))
                {
                    skipped++;
                    continue;
                }
                result.Add(new CrashNSFAsset { Name = e.Name, TypeCode = e.Tag, Data = e.Data });
                counts[e.Tag] = counts.TryGetValue(e.Tag, out int n) ? n + 1 : 1;
            }
            log.Add("  entries: " + (counts.Count == 0 ? "none" : string.Join(", ", counts.Select(kv => $"{kv.Value} {kv.Key}"))) +
                    (skipped > 0 ? $" ({skipped} that EvilEngine doesn't use left out)" : ""));
        }

        List<Entry> zones = entries.Where(e => e.Type == 7 && e.ItemCount >= 2).ToList();

        // the environment: every zone, in file order
        if (opt.CreateEnvironment && zones.Count > 0)
        {
            string name = $"{prefix}_CENV";
            var w = new BEWriter();
            WriteBase(w, hash(name));
            w.U32(0);                  // flags
            w.U32((uint)zones.Count);  // zoneCount
            foreach (Entry z in zones)
                w.U32(hash(z.Name));   // zdatIDs
            result.Add(new CrashNSFAsset { Name = name, TypeCode = "CENV", Data = w.ToArray() });
            log.Add($"  CENV {name}: {zones.Count} zones");
        }

        // the objects the zones place
        if (opt.CreateEntities)
        {
            // GOOL executables by exec map index (a GOOL entry's header starts with its own index)
            var goolByIndex = new Dictionary<uint, Entry>();
            foreach (Entry g in entries.Where(e => e.Type == 11))
            {
                byte[] header = g.Item(0);
                if (header != null && header.Length >= 4 && !goolByIndex.ContainsKey(LE32(header, 0)))
                    goolByIndex[LE32(header, 0)] = g;
            }

            double metersPerWorldUnit = 256.0 * opt.WorldScale / opt.UnitsPerMeter;
            var names = new HashSet<string>();
            int made = 0, noGool = 0, unspawnable = 0, bad = 0;
            var missingTypes = new SortedSet<int>();

            foreach (Entry z in zones)
            {
                byte[] header = z.Item(0);
                byte[] rect = z.Item(1);
                if (header == null || header.Length < 888 || rect == null || rect.Length < 24)
                {
                    log.Add($"  zone {z.Name}: header or box too short; its objects left out");
                    continue;
                }

                int pathsIdx = (int)LE32(header, 0x204);
                int pathCount = (int)LE32(header, 0x208);
                int entityCount = (int)LE32(header, 0x20C);
                if (pathsIdx < 2 || pathsIdx > z.ItemCount)
                    pathsIdx = 2;

                int rx = (int)LE32(rect, 0), ry = (int)LE32(rect, 4), rz = (int)LE32(rect, 8);
                uint rw = LE32(rect, 12), rh = LE32(rect, 16), rd = LE32(rect, 20);
                uint zoneFlags = LE32(header, 0x2FC);
                int waterY = (int)LE32(header, 0x300); // GOOL units (24.8)

                for (int i = 0; i < entityCount; i++)
                {
                    byte[] ent = z.Item(pathsIdx + pathCount + i);
                    if (ent == null || ent.Length < 20)
                    {
                        bad++;
                        continue;
                    }

                    ushort spawnFlags = LE16(ent, 4);
                    ushort group = LE16(ent, 6);
                    ushort spawnID = LE16(ent, 8);
                    int pathLength = LE16(ent, 10);
                    ushort initA = LE16(ent, 12), initB = LE16(ent, 14), initC = LE16(ent, 16);
                    byte type = ent[18];
                    byte subtype = ent[19];

                    if (opt.SkipUnspawnable && (group & 0xFF) != 3 && group != 0)
                    {
                        unspawnable++;
                        continue;
                    }
                    if (20 + pathLength * 6 > ent.Length)
                        pathLength = (ent.Length - 20) / 6;
                    if (pathLength <= 0)
                    {
                        bad++;
                        continue;
                    }
                    if (!goolByIndex.TryGetValue(type, out Entry gool))
                    {
                        noGool++;
                        missingTypes.Add(type);
                        continue;
                    }

                    string name = $"{prefix}_{gool.Name}_{spawnID}";
                    for (int n = 2; !names.Add(name); n++)
                        name = $"{prefix}_{gool.Name}_{spawnID}_{n}";

                    uint flags = CENT_FLAG_ENTITY;
                    if (opt.SpawnOnStart)
                        flags |= CENT_FLAG_SPAWN_ON_START;
                    if (opt.IncludeZoneData)
                        flags |= CENT_FLAG_ZONE;

                    var w = new BEWriter();
                    WriteBase(w, hash(name));
                    w.U32(hash(gool.Name)); // goolID
                    w.U32(0);               // execEID
                    w.S32(subtype);         // subtype
                    w.U32(flags);
                    w.F32(0); w.F32(0); w.F32(0); // position: the path's first point places it
                    w.F32(0);               // yaw: the entity data's rotation
                    w.U32(0);               // creatorID
                    w.U32(0);               // syncEntityID
                    w.U32(0);               // argc
                    for (int k = 0; k < 4; k++)
                        w.S32(0);           // args

                    // entity data (zCrashEntEntity), then the path in meters
                    w.U16(spawnFlags);
                    w.U16(group);
                    w.U16(spawnID);
                    w.U16(pathLength);
                    w.U16(initA);
                    w.U16(initB);
                    w.U16(initC);
                    w.U16(0);
                    for (int p = 0; p < pathLength; p++)
                    {
                        // a zone entity's points are its zone's corner + point << 2, in world units (GOOL >> 8)
                        int px = (short)LE16(ent, 20 + p * 6);
                        int py = (short)LE16(ent, 22 + p * 6);
                        int pz = (short)LE16(ent, 24 + p * 6);
                        w.F32((float)((rx + (px << 2)) * metersPerWorldUnit + opt.OriginX));
                        w.F32((float)((ry + (py << 2)) * metersPerWorldUnit + opt.OriginY));
                        w.F32((float)((rz + (pz << 2)) * metersPerWorldUnit + opt.OriginZ));
                    }

                    // zone data (zCrashEntZone): what the zone gives its objects
                    if (opt.IncludeZoneData)
                    {
                        w.U32(zoneFlags);
                        w.F32((float)(rx * metersPerWorldUnit + opt.OriginX));
                        w.F32((float)(ry * metersPerWorldUnit + opt.OriginY));
                        w.F32((float)(rz * metersPerWorldUnit + opt.OriginZ));
                        w.F32((float)((rx + (long)rw) * metersPerWorldUnit + opt.OriginX));
                        w.F32((float)((ry + (long)rh) * metersPerWorldUnit + opt.OriginY));
                        w.F32((float)((rz + (long)rd) * metersPerWorldUnit + opt.OriginZ));
                        w.F32((float)(waterY / 256.0 * metersPerWorldUnit + opt.OriginY));
                        for (int k = 0; k < 24; k++)
                            w.U16(LE16(header, 0x318 + k * 2)); // object colors
                        for (int k = 0; k < 24; k++)
                            w.U16(LE16(header, 0x348 + k * 2)); // player colors
                    }

                    result.Add(new CrashNSFAsset { Name = name, TypeCode = "CENT", Data = w.ToArray() });
                    made++;
                }
            }

            string line = $"  CENT: {made} objects";
            if (unspawnable > 0)
                line += $"; {unspawnable} unspawnable (group not 3) left out";
            if (noGool > 0)
                line += $"; {noGool} whose GOOL executable isn't in this NSF left out (types {string.Join(", ", missingTypes)})";
            if (bad > 0)
                line += $"; {bad} bad entity items left out";
            log.Add(line);
        }

        return result;
    }
}
