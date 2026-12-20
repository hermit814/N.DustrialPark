using HipHopFile;
using IndustrialPark.Archives;
using IndustrialPark.RenderData;
using SharpDX;
using SharpDX.Direct3D11;
using System;
using System.Collections.Generic;
using System.Linq;
using RWTextureAddressMode = RenderWareFile.Sections.TextureAddressMode;

namespace IndustrialPark.Assets;

// Crash Bandicoot graphics for the 3D view: a C# port of the evilengine repo's crash/cGfx.cpp (itself after c1's
// gfx.c and the PC port's soft.c/tex.c). World geometry (WGEO), object models (SVTX/CVTX frames with TGEO
// geometry) and sprites become triangles, and the texture regions they use are decoded from their texture pages
// (TPAG) into one atlas per mesh.
//
// Positions follow the engine (zGoolUnitsToMeters): Crash world units (GOOL fixed point >> 8) times
// 256 * WorldScale / UnitsPerMeter, plus Origin. Keep these as the engine and the NSF import have them.
// Entries are read as Import Crash NSF stores them: raw little-endian NSF entries.
public static class CrashGfx
{
    // ---------------------------------------------------------------- settings

    public static float WorldScale = 1.0f;         // GOOL_WORLD_SCALE
    public static float UnitsPerMeter = 204800.0f; // gGoolUnitsPerMeter
    public static Vector3 Origin = Vector3.Zero;   // gGoolWorldOrigin
    public static bool DrawBackdrops = false;      // skies, drawn around the camera

    public static float MetersPerWorldUnit => 256.0f * WorldScale / UnitsPerMeter;

    // ---------------------------------------------------------------- entries

    public const int TypeSVTX = 1, TypeTGEO = 2, TypeWGEO = 3, TypeTPAG = 5, TypeZDAT = 7, TypeGOOL = 11, TypeCVTX = 20;

    public static uint LE32(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));
    public static ushort LE16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));

    public static int EntryType(byte[] e) => e != null && e.Length >= 16 ? (int)LE32(e, 8) : -1;
    public static int ItemCount(byte[] e) => e != null && e.Length >= 16 && EntryType(e) != TypeTPAG ? (int)Math.Min(LE32(e, 12), 4096u) : 0;

    public static bool Item(byte[] e, int i, out int offset, out int size)
    {
        offset = size = 0;
        if (i < 0 || i >= ItemCount(e) || 16 + (i + 2) * 4 > e.Length)
            return false;
        long start = LE32(e, 16 + i * 4), end = LE32(e, 16 + (i + 1) * 4);
        if (end < start || end > e.Length)
            return false;
        offset = (int)start;
        size = (int)(end - start);
        return true;
    }

    public static uint AssetIDOfEID(uint eid) => HipHopFile.Functions.BKDRHash(CrashNSF.EIDToString(eid));

    // An asset in any open archive
    public static Asset FindAsset(uint assetID)
    {
        try
        {
            foreach (var ae in Program.ArchiveEditors.ToArray())
                if (ae.archive != null && ae.archive.TryGetAsset(assetID, out Asset asset))
                    return asset;
        }
        catch { } // an archive changing while the 3D view draws
        return null;
    }

    public static byte[] FindEntry(uint eid) => (FindAsset(AssetIDOfEID(eid)) as AssetGeneric)?.Data;
    public static byte[] FindEntryByAssetID(uint assetID) => (FindAsset(assetID) as AssetGeneric)?.Data;

    // ---------------------------------------------------------------- texture regions (c1 TextureBlock, TextureCopy)

    public const int BlendAverage = 0, BlendAdd = 1, BlendSubtract = 2, BlendOpaque = 3;

    public static bool Textured(uint colinfo) => (colinfo >> 31) != 0;
    public static int SemiTrans(uint colinfo) => (int)((colinfo >> 29) & 3);

    public struct Region
    {
        public int X, Y, W, H;
        public float[] TexelU, TexelV; // corners a, b, c, d: texel centers in the region
    }

    public static Region GetRegion(uint rgninfo)
    {
        int cm = (int)((rgninfo >> 20) & 3);
        if (cm > 2)
            cm = 2;
        int ppi = 2 << (2 - cm);
        int q = (int)((rgninfo >> 22) & 0x3FF) % 600 * 8;
        var r = new Region
        {
            X = (int)((((rgninfo >> 18) & 3) * 32) + ((rgninfo >> 13) & 0x1F)) * ppi,
            Y = (int)(rgninfo & 0x1F) * 4,
            W = Math.Max(UvMap[q], Math.Max(UvMap[q + 2], UvMap[q + 4])) + 1,
            H = Math.Max(UvMap[q + 1], Math.Max(UvMap[q + 3], UvMap[q + 5])) + 1,
            TexelU = new float[4],
            TexelV = new float[4],
        };
        for (int i = 0; i < 4; i++)
        {
            r.TexelU[i] = Math.Min((int)UvMap[q + i * 2], r.W - 1) + 0.5f;
            r.TexelV[i] = Math.Min((int)UvMap[q + i * 2 + 1], r.H - 1) + 0.5f;
        }
        return r;
    }

    private static byte PageByte(byte[] page, int off)
    {
        off &= 0xFFFF;
        return off < page.Length ? page[off] : (byte)0;
    }

    private static ushort PageHalf(byte[] page, int idx) => (ushort)(PageByte(page, idx * 2) | (PageByte(page, idx * 2 + 1) << 8));

    // c1 pixel_5551_8888, written as B, G, R, A
    private static void Pixel5551(ushort p, int mode, byte[] o, int oi)
    {
        int r = p & 0x1F, g = (p >> 5) & 0x1F, b = (p >> 10) & 0x1F, a = p >> 15;
        r = (r * 510 + 31) / 62;
        g = (g * 510 + 31) / 62;
        b = (b * 510 + 31) / 62;
        if (mode == BlendOpaque)
            a = a != 0 ? 0xFF : ((r | g | b) == 0 ? 0 : 0xFF);
        else
            a = a != 0 ? 0x7F : ((r | g | b) == 0 ? 0 : 0xFF);
        o[oi + 0] = (byte)b;
        o[oi + 1] = (byte)g;
        o[oi + 2] = (byte)r;
        o[oi + 3] = (byte)a;
    }

    // A region of a texture page as w * h BGRA pixels (c1 alpha: 0 transparent black, 0x7F semi-transparent)
    public static byte[] DecodeRegion(byte[] page, uint colinfo, uint rgninfo, out int w, out int h)
    {
        Region rg = GetRegion(rgninfo);
        w = rg.W;
        h = rg.H;
        int cm = Math.Min((int)((rgninfo >> 20) & 3), 2);
        int mode = SemiTrans(colinfo);
        int clut = (int)((colinfo >> 24) & 0xF) * 16 + (int)((rgninfo >> 6) & 0x7F) * 256;
        int n = cm == 0 ? 16 : (cm == 1 ? 256 : 0);
        var palette = new byte[256 * 4];
        for (int i = 0; i < n; i++)
            Pixel5551(PageHalf(page, clut + i), mode, palette, i * 4);

        var o = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int row = (rg.Y + y) & 127;
            for (int x = 0; x < w; x++)
            {
                int px = rg.X + x, d = (y * w + x) * 4;
                switch (cm)
                {
                    case 0:
                    {
                        int si = (px & 1023) + row * 1024;
                        byte v = PageByte(page, si >> 1);
                        Array.Copy(palette, ((si & 1) != 0 ? (v >> 4) : (v & 0xF)) * 4, o, d, 4);
                        break;
                    }
                    case 1:
                        Array.Copy(palette, PageByte(page, (px & 511) + row * 512) * 4, o, d, 4);
                        break;
                    default:
                        Pixel5551(PageHalf(page, (px & 255) + row * 256), mode, o, d);
                        break;
                }
            }
        }
        return o;
    }

    // ---------------------------------------------------------------- triangles

    public class Tri
    {
        public Vector3[] P = new Vector3[3];   // meters
        public Color[] C = new Color[3];       // the PS1's vertex colors
        public Vector2[] T = new Vector2[3];   // texel coordinates in the region
        public byte[] Page;                    // null: untextured
        public uint Colinfo, Rgninfo;
        public int Blend;
    }

    // World units to meters; with origin false, without the world origin (models, backdrops)
    private static Vector3 Meters(float x, float y, float z, bool origin) =>
        new Vector3(x, y, z) * MetersPerWorldUnit + (origin ? Origin : Vector3.Zero);

    // ---------------------------------------------------------------- worlds (c1 GfxLoadWorlds, SwTransformAndShadeWorlds)

    private const int WgeoHeaderSize = 64; // trans xyz, poly/vert/texinfo/tpag counts, is_backdrop, tpags[8]

    public static bool WorldIsBackdrop(byte[] wgeo) =>
        EntryType(wgeo) == TypeWGEO && Item(wgeo, 0, out int o, out int s) && s >= WgeoHeaderSize && LE32(wgeo, o + 28) != 0;

    // The world's triangles. Texture pages it can't find (not loaded) are added to missing, and their polygons
    // drawn untextured.
    public static List<Tri> EmitWorld(byte[] w, HashSet<uint> missing)
    {
        var tris = new List<Tri>();
        if (EntryType(w) != TypeWGEO || ItemCount(w) < 3 ||
            !Item(w, 0, out int h, out int hs) || hs < WgeoHeaderSize ||
            !Item(w, 1, out int po, out int ps) || !Item(w, 2, out int vo, out int vs))
            return tris;

        int tx = (int)LE32(w, h), ty = (int)LE32(w, h + 4), tz = (int)LE32(w, h + 8);
        long polyCount = Math.Min(LE32(w, h + 12), (uint)(ps / 8));
        long vertCount = Math.Min(LE32(w, h + 16), (uint)(vs / 8));
        bool backdrop = LE32(w, h + 28) != 0;
        int texBase = h + WgeoHeaderSize;
        long texWords = (hs - WgeoHeaderSize) / 4;
        var pages = new byte[8][];
        var looked = new bool[8];

        for (int i = 0; i < polyCount; i++)
        {
            uint w0 = LE32(w, po + i * 8), w1 = LE32(w, po + i * 8 + 4);
            // word 0: anim_phase:5, tpag_idx:3, tinf_idx:12, c_idx:12; word 1: :1, anim_mask:4, anim_period:3, b_idx:12, a_idx:12
            uint animPhase = w0 & 0x1F, tpag = (w0 >> 5) & 7, tinf = (w0 >> 8) & 0xFFF;
            uint animMask = (w1 >> 1) & 0xF;
            uint[] idx = { w1 >> 20, (w1 >> 8) & 0xFFF, w0 >> 20 };
            if (idx[0] >= vertCount || idx[1] >= vertCount || idx[2] >= vertCount || tinf >= texWords)
                continue;

            var tri = new Tri();
            for (int k = 0; k < 3; k++)
            {
                int v = vo + (int)idx[k] * 8;
                ushort hx = LE16(w, v + 4), hy = LE16(w, v + 6); // fx:1, z2:2, x:13 / z3:3, y:13
                int x = (short)hx >> 3, y = (short)hy >> 3;
                int z2 = (hx >> 1) & 3;
                int z3 = ((int)((uint)hy << 29)) >> 29;
                int z = w[v + 3] + (z2 << 8) + (z3 << 10);
                tri.P[k] = Meters((short)(x * 8) + (backdrop ? 0 : tx), (short)(y * 8) + (backdrop ? 0 : ty),
                                  (short)(z * 8) + (backdrop ? 0 : tz), !backdrop);
                tri.C[k] = new Color(w[v], w[v + 1], w[v + 2], (byte)0xFF);
            }
            tri.Colinfo = LE32(w, texBase + (int)tinf * 4);
            tri.Blend = SemiTrans(tri.Colinfo);
            if (Textured(tri.Colinfo) && tinf + 1 < texWords)
            {
                uint r = animMask != 0 ? (animPhase & ((animMask << 1) | 1)) + 1 : 1; // the animation's first frame
                if (tinf + r < texWords)
                {
                    if (!looked[tpag])
                    {
                        uint eid = LE32(w, h + 32 + (int)tpag * 4);
                        pages[tpag] = FindEntry(eid);
                        looked[tpag] = true;
                        if (pages[tpag] == null)
                            missing?.Add(eid);
                    }
                    if (pages[tpag] != null)
                    {
                        tri.Page = pages[tpag];
                        tri.Rgninfo = LE32(w, texBase + (int)(tinf + r) * 4);
                        Region rg = GetRegion(tri.Rgninfo);
                        for (int k = 0; k < 3; k++)
                            tri.T[k] = new Vector2(rg.TexelU[k], rg.TexelV[k]);
                    }
                }
            }
            tris.Add(tri);
        }
        return tris;
    }

    // Just the world's vertex positions (meters), every polygon's three: for its bounds
    public static List<Vector3> EmitWorldPositionsOnly(byte[] w)
    {
        var points = new List<Vector3>();
        if (EntryType(w) != TypeWGEO || ItemCount(w) < 3 || !Item(w, 0, out int h, out int hs) || hs < WgeoHeaderSize ||
            !Item(w, 2, out int vo, out int vs))
            return points;
        int tx = (int)LE32(w, h), ty = (int)LE32(w, h + 4), tz = (int)LE32(w, h + 8);
        bool backdrop = LE32(w, h + 28) != 0;
        long vertCount = Math.Min(LE32(w, h + 16), (uint)(vs / 8));
        for (int i = 0; i < vertCount; i++)
        {
            int v = vo + i * 8;
            ushort hx = LE16(w, v + 4), hy = LE16(w, v + 6);
            int x = (short)hx >> 3, y = (short)hy >> 3;
            int z = w[v + 3] + (((hx >> 1) & 3) << 8) + ((((int)((uint)hy << 29)) >> 29) << 10);
            points.Add(Meters((short)(x * 8) + (backdrop ? 0 : tx), (short)(y * 8) + (backdrop ? 0 : ty),
                              (short)(z * 8) + (backdrop ? 0 : tz), !backdrop));
        }
        return points;
    }

    // ---------------------------------------------------------------- object models (c1 SwTransformSvtx/Cvtx)

    // A model frame's triangles in the object's own space (meters, unrotated, scale 1.0). colors: c1 gool_colors
    // (24 values) to light SVTX models with, or null for a plain light from above.
    public static List<Tri> EmitModel(byte[] vtx, int frameIdx, short[] colors, HashSet<uint> missing)
    {
        var tris = new List<Tri>();
        int type = EntryType(vtx);
        if ((type != TypeSVTX && type != TypeCVTX) || !Item(vtx, frameIdx, out int fo, out int fs) || fs < 56)
            return tris;
        uint tgeoEID = LE32(vtx, fo + 4);
        byte[] tgeo = FindEntry(tgeoEID);
        if (tgeo == null)
        {
            missing?.Add(tgeoEID);
            return tris;
        }
        if (EntryType(tgeo) != TypeTGEO || !Item(tgeo, 0, out int th, out int ths) || ths < 20 || !Item(tgeo, 1, out int tp, out int tps))
            return tris;

        bool isCvtx = type == TypeCVTX;
        int fx = (int)LE32(vtx, fo + 8), fy = (int)LE32(vtx, fo + 12), fz = (int)LE32(vtx, fo + 16);
        int verts = fo + 56, vertBytes = fs - 56;
        long polyCount = Math.Min(LE32(tgeo, th), (uint)(tps / 8));
        float sx = (int)LE32(tgeo, th + 4) / 4096f, sy = (int)LE32(tgeo, th + 8) / 4096f, sz = (int)LE32(tgeo, th + 12) / 4096f;
        int texBase = th + 20;
        long texWords = (ths - 20) / 4;

        for (int i = 0; i < polyCount; i++)
        {
            int p = tp + i * 8;
            int[] pv = { LE16(tgeo, p), LE16(tgeo, p + 2), LE16(tgeo, p + 4) };
            uint ti = LE16(tgeo, p + 6) & 0x7FFFu;
            bool flat = (LE16(tgeo, p + 6) >> 15) != 0;
            if (pv[0] + 6 > vertBytes || pv[1] + 6 > vertBytes || pv[2] + 6 > vertBytes || ti >= texWords)
                continue;
            uint colinfo = LE32(tgeo, texBase + (int)ti * 4);
            var tri = new Tri { Colinfo = colinfo, Blend = SemiTrans(colinfo) };
            for (int k = 0; k < 3; k++)
            {
                int v = verts + pv[k];
                int lx = ((fx - 128) + vtx[v]) * 4, ly = ((fy - 128) + vtx[v + 1]) * 4, lz = ((fz - 128) + vtx[v + 2]) * 4;
                tri.P[k] = Meters(lx * sx, ly * sy, lz * sz, false);
                if (isCvtx)
                    tri.C[k] = new Color(CvtxColor((sbyte)colinfo, vtx[v + 3]), CvtxColor((sbyte)(colinfo >> 8), vtx[v + 4]),
                                         CvtxColor((sbyte)(colinfo >> 16), vtx[v + 5]), (byte)0xFF);
                else if (flat)
                    tri.C[k] = new Color((byte)colinfo, (byte)(colinfo >> 8), (byte)(colinfo >> 16), (byte)0xFF);
                else
                    tri.C[k] = Shade(colors, (sbyte)vtx[v + 3], (sbyte)vtx[v + 4], (sbyte)vtx[v + 5], colinfo);
            }
            if (Textured(colinfo) && ti + 2 < texWords) // colinfo, tpage, rgninfo
            {
                uint pageEID = LE32(tgeo, texBase + (int)(ti + 1) * 4);
                byte[] page = FindEntry(pageEID);
                if (page == null)
                    missing?.Add(pageEID);
                else
                {
                    tri.Page = page;
                    tri.Rgninfo = LE32(tgeo, texBase + (int)(ti + 2) * 4);
                    Region rg = GetRegion(tri.Rgninfo);
                    for (int k = 0; k < 3; k++)
                        tri.T[k] = new Vector2(rg.TexelU[k], rg.TexelV[k]);
                }
            }
            tris.Add(tri);
        }
        return tris;
    }

    private static int Clamp(long v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : (int)v);

    private static byte CvtxColor(int t, int u)
    {
        int a = Math.Abs(t);
        int v = t >= 0 ? a * u : (128 - a) * 255 + (a - 1) * u;
        return (byte)Clamp((v * 32) >> 12, 0, 255);
    }

    // c1 SwTransformSvtx gouraud shading (the object unrotated)
    private static Color Shade(short[] col, sbyte nx, sbyte ny, sbyte nz, uint colinfo)
    {
        int[] bas = { (int)(colinfo & 0xFF), (int)((colinfo >> 8) & 0xFF), (int)((colinfo >> 16) & 0xFF) };
        var c = new byte[3];
        if (col == null || col.Length < 24)
        {
            // no zone lighting: half ambient, half light from above
            float lit = 0.6f + 0.4f * Math.Max(0f, ny / 127f);
            for (int i = 0; i < 3; i++)
                c[i] = (byte)Clamp((long)(bas[i] * lit), 0, 255);
            return new Color(c[0], c[1], c[2], (byte)0xFF);
        }
        long[] n = { nx * 256, ny * 256, nz * 256 };
        var ld = new long[3];
        for (int i = 0; i < 3; i++)
            ld[i] = Clamp((col[i * 3] * n[0] + col[i * 3 + 1] * n[1] + col[i * 3 + 2] * n[2]) >> 12, 0, 0x7FFF);
        for (int i = 0; i < 3; i++)
        {
            long back = (col[9 + i] * col[21 + i]) >> 8;
            // the color matrix, transposed
            long sum = (back << 12) + col[12 + i] * ld[0] + col[12 + 3 + i] * ld[1] + col[12 + 6 + i] * ld[2];
            int v16 = Clamp(sum >> 12, -0x8000, 0x7FFF);
            v16 = Clamp(((long)(short)(bas[i] << 4) * v16) >> 12, -0x8000, 0x7FFF);
            c[i] = (byte)Clamp(v16 >> 4, 0, 255);
        }
        return new Color(c[0], c[1], c[2], (byte)0xFF);
    }

    // c1 GfxTransformSprite: a square 400 world units across, in the object's XY plane (it's turned to face the camera)
    public static List<Tri> EmitSprite(byte[] page, uint colinfo, uint rgninfo)
    {
        var tris = new List<Tri>();
        if (page == null)
            return tris;
        Region rg = GetRegion(rgninfo);
        float size = 200f * MetersPerWorldUnit;
        var corners = new Vector3[4];
        for (int i = 0; i < 4; i++)
            corners[i] = new Vector3((i & 1) != 0 ? size : -size, (i & 2) != 0 ? -size : size, 0f);
        int[][] order = { new[] { 0, 1, 3 }, new[] { 3, 2, 0 } };
        foreach (var o in order)
        {
            var tri = new Tri { Page = page, Colinfo = colinfo | 0x80000000u, Rgninfo = rgninfo, Blend = SemiTrans(colinfo) };
            for (int k = 0; k < 3; k++)
            {
                tri.P[k] = corners[o[k]];
                tri.C[k] = new Color((byte)colinfo, (byte)(colinfo >> 8), (byte)(colinfo >> 16), (byte)0xFF);
                tri.T[k] = new Vector2(rg.TexelU[o[k]], rg.TexelV[o[k]]);
            }
            tris.Add(tri);
        }
        return tris;
    }

    // ---------------------------------------------------------------- what a GOOL executable looks like

    // A GOOL executable's look, without running it: its first vertex animation's first frame, else its first sprite's.
    // An object's code picks its animations as it runs, so this is what it most often starts as, not always.
    public static List<Tri> EmitGoolLook(byte[] gool, short[] colors, HashSet<uint> missing, out bool sprite)
    {
        sprite = false;
        if (EntryType(gool) != TypeGOOL || !Item(gool, 5, out int ao, out int asz))
            return new List<Tri>();
        int end = ao + asz;
        byte[] spritePage = null;
        uint spriteCol = 0, spriteRgn = 0;
        for (int o = ao; o + 8 <= end;)
        {
            int type = gool[o], length = gool[o + 2];
            uint eid = LE32(gool, o + 4);
            if (type == 1) // vertex animation
            {
                byte[] vtx = FindEntry(eid);
                if (vtx == null)
                {
                    missing?.Add(eid);
                    return new List<Tri>();
                }
                return EmitModel(vtx, 0, colors, missing);
            }
            if (type != 2) // fonts, text and fragments: the records' sizes differ; stop
                break;
            if (spritePage == null && length > 0 && o + 16 <= end)
            {
                spritePage = FindEntry(eid);
                if (spritePage == null)
                    missing?.Add(eid);
                spriteCol = LE32(gool, o + 8);
                spriteRgn = LE32(gool, o + 12);
            }
            o += 8 + length * 8;
        }
        if (spritePage != null)
        {
            sprite = true;
            return EmitSprite(spritePage, spriteCol, spriteRgn);
        }
        return new List<Tri>();
    }

    // ---------------------------------------------------------------- texel coordinate table (c1 gfx.c uv_map)

    // For each uv_idx, the texel coordinates of a region's corners (x, y for a, b, c, d): uv_idx % 5 picks the width
    // (4 << n), uv_idx / 5 % 5 the height and uv_idx / 25 the orientation
    private static readonly byte[] UvMap =
    {
        0, 0, 3, 0, 0, 3, 3, 3, 0, 0, 7, 0, 0, 3, 7, 3, 0, 0, 15, 0, 0, 3, 15, 3, 0, 0, 31, 0, 0, 3, 31, 3,
        0, 0, 63, 0, 0, 3, 63, 3, 0, 0, 3, 0, 0, 7, 3, 7, 0, 0, 7, 0, 0, 7, 7, 7, 0, 0, 15, 0, 0, 7, 15, 7,
        0, 0, 31, 0, 0, 7, 31, 7, 0, 0, 63, 0, 0, 7, 63, 7, 0, 0, 3, 0, 0, 15, 3, 15, 0, 0, 7, 0, 0, 15, 7, 15,
        0, 0, 15, 0, 0, 15, 15, 15, 0, 0, 31, 0, 0, 15, 31, 15, 0, 0, 63, 0, 0, 15, 63, 15, 0, 0, 3, 0, 0, 31, 3, 31,
        0, 0, 7, 0, 0, 31, 7, 31, 0, 0, 15, 0, 0, 31, 15, 31, 0, 0, 31, 0, 0, 31, 31, 31, 0, 0, 63, 0, 0, 31, 63, 31,
        0, 0, 3, 0, 0, 63, 3, 63, 0, 0, 7, 0, 0, 63, 7, 63, 0, 0, 15, 0, 0, 63, 15, 63, 0, 0, 31, 0, 0, 63, 31, 63,
        0, 0, 63, 0, 0, 63, 63, 63, 0, 0, 0, 3, 3, 0, 3, 3, 0, 0, 0, 3, 7, 0, 7, 3, 0, 0, 0, 3, 15, 0, 15, 3,
        0, 0, 0, 3, 31, 0, 31, 3, 0, 0, 0, 3, 63, 0, 63, 3, 0, 0, 0, 7, 3, 0, 3, 7, 0, 0, 0, 7, 7, 0, 7, 7,
        0, 0, 0, 7, 15, 0, 15, 7, 0, 0, 0, 7, 31, 0, 31, 7, 0, 0, 0, 7, 63, 0, 63, 7, 0, 0, 0, 15, 3, 0, 3, 15,
        0, 0, 0, 15, 7, 0, 7, 15, 0, 0, 0, 15, 15, 0, 15, 15, 0, 0, 0, 15, 31, 0, 31, 15, 0, 0, 0, 15, 63, 0, 63, 15,
        0, 0, 0, 31, 3, 0, 3, 31, 0, 0, 0, 31, 7, 0, 7, 31, 0, 0, 0, 31, 15, 0, 15, 31, 0, 0, 0, 31, 31, 0, 31, 31,
        0, 0, 0, 31, 63, 0, 63, 31, 0, 0, 0, 63, 3, 0, 3, 63, 0, 0, 0, 63, 7, 0, 7, 63, 0, 0, 0, 63, 15, 0, 15, 63,
        0, 0, 0, 63, 31, 0, 31, 63, 0, 0, 0, 63, 63, 0, 63, 63, 3, 0, 0, 3, 0, 0, 99, 99, 7, 0, 0, 3, 0, 0, 99, 99,
        15, 0, 0, 3, 0, 0, 99, 99, 31, 0, 0, 3, 0, 0, 99, 99, 63, 0, 0, 3, 0, 0, 99, 99, 3, 0, 0, 7, 0, 0, 99, 99,
        7, 0, 0, 7, 0, 0, 99, 99, 15, 0, 0, 7, 0, 0, 99, 99, 31, 0, 0, 7, 0, 0, 99, 99, 63, 0, 0, 7, 0, 0, 99, 99,
        3, 0, 0, 15, 0, 0, 99, 99, 7, 0, 0, 15, 0, 0, 99, 99, 15, 0, 0, 15, 0, 0, 99, 99, 31, 0, 0, 15, 0, 0, 99, 99,
        63, 0, 0, 15, 0, 0, 99, 99, 3, 0, 0, 31, 0, 0, 99, 99, 7, 0, 0, 31, 0, 0, 99, 99, 15, 0, 0, 31, 0, 0, 99, 99,
        31, 0, 0, 31, 0, 0, 99, 99, 63, 0, 0, 31, 0, 0, 99, 99, 3, 0, 0, 63, 0, 0, 99, 99, 7, 0, 0, 63, 0, 0, 99, 99,
        15, 0, 0, 63, 0, 0, 99, 99, 31, 0, 0, 63, 0, 0, 99, 99, 63, 0, 0, 63, 0, 0, 99, 99, 3, 0, 0, 0, 0, 3, 99, 99,
        7, 0, 0, 0, 0, 3, 99, 99, 15, 0, 0, 0, 0, 3, 99, 99, 31, 0, 0, 0, 0, 3, 99, 99, 63, 0, 0, 0, 0, 3, 99, 99,
        3, 0, 0, 0, 0, 7, 99, 99, 7, 0, 0, 0, 0, 7, 99, 99, 15, 0, 0, 0, 0, 7, 99, 99, 31, 0, 0, 0, 0, 7, 99, 99,
        63, 0, 0, 0, 0, 7, 99, 99, 3, 0, 0, 0, 0, 15, 99, 99, 7, 0, 0, 0, 0, 15, 99, 99, 15, 0, 0, 0, 0, 15, 99, 99,
        31, 0, 0, 0, 0, 15, 99, 99, 63, 0, 0, 0, 0, 15, 99, 99, 3, 0, 0, 0, 0, 31, 99, 99, 7, 0, 0, 0, 0, 31, 99, 99,
        15, 0, 0, 0, 0, 31, 99, 99, 31, 0, 0, 0, 0, 31, 99, 99, 63, 0, 0, 0, 0, 31, 99, 99, 3, 0, 0, 0, 0, 63, 99, 99,
        7, 0, 0, 0, 0, 63, 99, 99, 15, 0, 0, 0, 0, 63, 99, 99, 31, 0, 0, 0, 0, 63, 99, 99, 63, 0, 0, 0, 0, 63, 99, 99,
        0, 3, 0, 0, 3, 0, 99, 99, 0, 3, 0, 0, 7, 0, 99, 99, 0, 3, 0, 0, 15, 0, 99, 99, 0, 3, 0, 0, 31, 0, 99, 99,
        0, 3, 0, 0, 63, 0, 99, 99, 0, 7, 0, 0, 3, 0, 99, 99, 0, 7, 0, 0, 7, 0, 99, 99, 0, 7, 0, 0, 15, 0, 99, 99,
        0, 7, 0, 0, 31, 0, 99, 99, 0, 7, 0, 0, 63, 0, 99, 99, 0, 15, 0, 0, 3, 0, 99, 99, 0, 15, 0, 0, 7, 0, 99, 99,
        0, 15, 0, 0, 15, 0, 99, 99, 0, 15, 0, 0, 31, 0, 99, 99, 0, 15, 0, 0, 63, 0, 99, 99, 0, 31, 0, 0, 3, 0, 99, 99,
        0, 31, 0, 0, 7, 0, 99, 99, 0, 31, 0, 0, 15, 0, 99, 99, 0, 31, 0, 0, 31, 0, 99, 99, 0, 31, 0, 0, 63, 0, 99, 99,
        0, 63, 0, 0, 3, 0, 99, 99, 0, 63, 0, 0, 7, 0, 99, 99, 0, 63, 0, 0, 15, 0, 99, 99, 0, 63, 0, 0, 31, 0, 99, 99,
        0, 63, 0, 0, 63, 0, 99, 99, 0, 3, 3, 0, 0, 0, 99, 99, 0, 3, 7, 0, 0, 0, 99, 99, 0, 3, 15, 0, 0, 0, 99, 99,
        0, 3, 31, 0, 0, 0, 99, 99, 0, 3, 63, 0, 0, 0, 99, 99, 0, 7, 3, 0, 0, 0, 99, 99, 0, 7, 7, 0, 0, 0, 99, 99,
        0, 7, 15, 0, 0, 0, 99, 99, 0, 7, 31, 0, 0, 0, 99, 99, 0, 7, 63, 0, 0, 0, 99, 99, 0, 15, 3, 0, 0, 0, 99, 99,
        0, 15, 7, 0, 0, 0, 99, 99, 0, 15, 15, 0, 0, 0, 99, 99, 0, 15, 31, 0, 0, 0, 99, 99, 0, 15, 63, 0, 0, 0, 99, 99,
        0, 31, 3, 0, 0, 0, 99, 99, 0, 31, 7, 0, 0, 0, 99, 99, 0, 31, 15, 0, 0, 0, 99, 99, 0, 31, 31, 0, 0, 0, 99, 99,
        0, 31, 63, 0, 0, 0, 99, 99, 0, 63, 3, 0, 0, 0, 99, 99, 0, 63, 7, 0, 0, 0, 99, 99, 0, 63, 15, 0, 0, 0, 99, 99,
        0, 63, 31, 0, 0, 0, 99, 99, 0, 63, 63, 0, 0, 0, 99, 99, 0, 0, 3, 0, 3, 3, 99, 99, 0, 0, 7, 0, 7, 3, 99, 99,
        0, 0, 15, 0, 15, 3, 99, 99, 0, 0, 31, 0, 31, 3, 99, 99, 0, 0, 63, 0, 63, 3, 99, 99, 0, 0, 3, 0, 3, 7, 99, 99,
        0, 0, 7, 0, 7, 7, 99, 99, 0, 0, 15, 0, 15, 7, 99, 99, 0, 0, 31, 0, 31, 7, 99, 99, 0, 0, 63, 0, 63, 7, 99, 99,
        0, 0, 3, 0, 3, 15, 99, 99, 0, 0, 7, 0, 7, 15, 99, 99, 0, 0, 15, 0, 15, 15, 99, 99, 0, 0, 31, 0, 31, 15, 99, 99,
        0, 0, 63, 0, 63, 15, 99, 99, 0, 0, 3, 0, 3, 31, 99, 99, 0, 0, 7, 0, 7, 31, 99, 99, 0, 0, 15, 0, 15, 31, 99, 99,
        0, 0, 31, 0, 31, 31, 99, 99, 0, 0, 63, 0, 63, 31, 99, 99, 0, 0, 3, 0, 3, 63, 99, 99, 0, 0, 7, 0, 7, 63, 99, 99,
        0, 0, 15, 0, 15, 63, 99, 99, 0, 0, 31, 0, 31, 63, 99, 99, 0, 0, 63, 0, 63, 63, 99, 99, 0, 0, 3, 3, 3, 0, 99, 99,
        0, 0, 7, 3, 7, 0, 99, 99, 0, 0, 15, 3, 15, 0, 99, 99, 0, 0, 31, 3, 31, 0, 99, 99, 0, 0, 63, 3, 63, 0, 99, 99,
        0, 0, 3, 7, 3, 0, 99, 99, 0, 0, 7, 7, 7, 0, 99, 99, 0, 0, 15, 7, 15, 0, 99, 99, 0, 0, 31, 7, 31, 0, 99, 99,
        0, 0, 63, 7, 63, 0, 99, 99, 0, 0, 3, 15, 3, 0, 99, 99, 0, 0, 7, 15, 7, 0, 99, 99, 0, 0, 15, 15, 15, 0, 99, 99,
        0, 0, 31, 15, 31, 0, 99, 99, 0, 0, 63, 15, 63, 0, 99, 99, 0, 0, 3, 31, 3, 0, 99, 99, 0, 0, 7, 31, 7, 0, 99, 99,
        0, 0, 15, 31, 15, 0, 99, 99, 0, 0, 31, 31, 31, 0, 99, 99, 0, 0, 63, 31, 63, 0, 99, 99, 0, 0, 3, 63, 3, 0, 99, 99,
        0, 0, 7, 63, 7, 0, 99, 99, 0, 0, 15, 63, 15, 0, 99, 99, 0, 0, 31, 63, 31, 0, 99, 99, 0, 0, 63, 63, 63, 0, 99, 99,
        3, 0, 3, 3, 0, 0, 0, 3, 7, 0, 7, 3, 0, 0, 0, 3, 15, 0, 15, 3, 0, 0, 0, 3, 31, 0, 31, 3, 0, 0, 0, 3,
        63, 0, 63, 3, 0, 0, 0, 3, 3, 0, 3, 7, 0, 0, 0, 7, 7, 0, 7, 7, 0, 0, 0, 7, 15, 0, 15, 7, 0, 0, 0, 7,
        31, 0, 31, 7, 0, 0, 0, 7, 63, 0, 63, 7, 0, 0, 0, 7, 3, 0, 3, 15, 0, 0, 0, 15, 7, 0, 7, 15, 0, 0, 0, 15,
        15, 0, 15, 15, 0, 0, 0, 15, 31, 0, 31, 15, 0, 0, 0, 15, 63, 0, 63, 15, 0, 0, 0, 15, 3, 0, 3, 31, 0, 0, 0, 31,
        7, 0, 7, 31, 0, 0, 0, 31, 15, 0, 15, 31, 0, 0, 0, 31, 31, 0, 31, 31, 0, 0, 0, 31, 63, 0, 63, 31, 0, 0, 0, 31,
        3, 0, 3, 63, 0, 0, 0, 63, 7, 0, 7, 63, 0, 0, 0, 63, 15, 0, 15, 63, 0, 0, 0, 63, 31, 0, 31, 63, 0, 0, 0, 63,
        63, 0, 63, 63, 0, 0, 0, 63, 3, 0, 0, 0, 3, 3, 0, 3, 7, 0, 0, 0, 7, 3, 0, 3, 15, 0, 0, 0, 15, 3, 0, 3,
        31, 0, 0, 0, 31, 3, 0, 3, 63, 0, 0, 0, 63, 3, 0, 3, 3, 0, 0, 0, 3, 7, 0, 7, 7, 0, 0, 0, 7, 7, 0, 7,
        15, 0, 0, 0, 15, 7, 0, 7, 31, 0, 0, 0, 31, 7, 0, 7, 63, 0, 0, 0, 63, 7, 0, 7, 3, 0, 0, 0, 3, 15, 0, 15,
        7, 0, 0, 0, 7, 15, 0, 15, 15, 0, 0, 0, 15, 15, 0, 15, 31, 0, 0, 0, 31, 15, 0, 15, 63, 0, 0, 0, 63, 15, 0, 15,
        3, 0, 0, 0, 3, 31, 0, 31, 7, 0, 0, 0, 7, 31, 0, 31, 15, 0, 0, 0, 15, 31, 0, 31, 31, 0, 0, 0, 31, 31, 0, 31,
        63, 0, 0, 0, 63, 31, 0, 31, 3, 0, 0, 0, 3, 63, 0, 63, 7, 0, 0, 0, 7, 63, 0, 63, 15, 0, 0, 0, 15, 63, 0, 63,
        31, 0, 0, 0, 31, 63, 0, 63, 63, 0, 0, 0, 63, 63, 0, 63, 3, 3, 0, 0, 3, 0, 99, 99, 7, 3, 0, 0, 7, 0, 99, 99,
        15, 3, 0, 0, 15, 0, 99, 99, 31, 3, 0, 0, 31, 0, 99, 99, 63, 3, 0, 0, 63, 0, 99, 99, 3, 7, 0, 0, 3, 0, 99, 99,
        7, 7, 0, 0, 7, 0, 99, 99, 15, 7, 0, 0, 15, 0, 99, 99, 31, 7, 0, 0, 31, 0, 99, 99, 63, 7, 0, 0, 63, 0, 99, 99,
        3, 15, 0, 0, 3, 0, 99, 99, 7, 15, 0, 0, 7, 0, 99, 99, 15, 15, 0, 0, 15, 0, 99, 99, 31, 15, 0, 0, 31, 0, 99, 99,
        63, 15, 0, 0, 63, 0, 99, 99, 3, 31, 0, 0, 3, 0, 99, 99, 7, 31, 0, 0, 7, 0, 99, 99, 15, 31, 0, 0, 15, 0, 99, 99,
        31, 31, 0, 0, 31, 0, 99, 99, 63, 31, 0, 0, 63, 0, 99, 99, 3, 63, 0, 0, 3, 0, 99, 99, 7, 63, 0, 0, 7, 0, 99, 99,
        15, 63, 0, 0, 15, 0, 99, 99, 31, 63, 0, 0, 31, 0, 99, 99, 63, 63, 0, 0, 63, 0, 99, 99, 3, 3, 3, 0, 0, 0, 99, 99,
        7, 3, 7, 0, 0, 0, 99, 99, 15, 3, 15, 0, 0, 0, 99, 99, 31, 3, 31, 0, 0, 0, 99, 99, 63, 3, 63, 0, 0, 0, 99, 99,
        3, 7, 3, 0, 0, 0, 99, 99, 7, 7, 7, 0, 0, 0, 99, 99, 15, 7, 15, 0, 0, 0, 99, 99, 31, 7, 31, 0, 0, 0, 99, 99,
        63, 7, 63, 0, 0, 0, 99, 99, 3, 15, 3, 0, 0, 0, 99, 99, 7, 15, 7, 0, 0, 0, 99, 99, 15, 15, 15, 0, 0, 0, 99, 99,
        31, 15, 31, 0, 0, 0, 99, 99, 63, 15, 63, 0, 0, 0, 99, 99, 3, 31, 3, 0, 0, 0, 99, 99, 7, 31, 7, 0, 0, 0, 99, 99,
        15, 31, 15, 0, 0, 0, 99, 99, 31, 31, 31, 0, 0, 0, 99, 99, 63, 31, 63, 0, 0, 0, 99, 99, 3, 63, 3, 0, 0, 0, 99, 99,
        7, 63, 7, 0, 0, 0, 99, 99, 15, 63, 15, 0, 0, 0, 99, 99, 31, 63, 31, 0, 0, 0, 99, 99, 63, 63, 63, 0, 0, 0, 99, 99,
        3, 0, 3, 3, 0, 3, 99, 99, 7, 0, 7, 3, 0, 3, 99, 99, 15, 0, 15, 3, 0, 3, 99, 99, 31, 0, 31, 3, 0, 3, 99, 99,
        63, 0, 63, 3, 0, 3, 99, 99, 3, 0, 3, 7, 0, 7, 99, 99, 7, 0, 7, 7, 0, 7, 99, 99, 15, 0, 15, 7, 0, 7, 99, 99,
        31, 0, 31, 7, 0, 7, 99, 99, 63, 0, 63, 7, 0, 7, 99, 99, 3, 0, 3, 15, 0, 15, 99, 99, 7, 0, 7, 15, 0, 15, 99, 99,
        15, 0, 15, 15, 0, 15, 99, 99, 31, 0, 31, 15, 0, 15, 99, 99, 63, 0, 63, 15, 0, 15, 99, 99, 3, 0, 3, 31, 0, 31, 99, 99,
        7, 0, 7, 31, 0, 31, 99, 99, 15, 0, 15, 31, 0, 31, 99, 99, 31, 0, 31, 31, 0, 31, 99, 99, 63, 0, 63, 31, 0, 31, 99, 99,
        3, 0, 3, 63, 0, 63, 99, 99, 7, 0, 7, 63, 0, 63, 99, 99, 15, 0, 15, 63, 0, 63, 99, 99, 31, 0, 31, 63, 0, 63, 99, 99,
        63, 0, 63, 63, 0, 63, 99, 99, 3, 0, 0, 3, 3, 3, 99, 99, 7, 0, 0, 3, 7, 3, 99, 99, 15, 0, 0, 3, 15, 3, 99, 99,
        31, 0, 0, 3, 31, 3, 99, 99, 63, 0, 0, 3, 63, 3, 99, 99, 3, 0, 0, 7, 3, 7, 99, 99, 7, 0, 0, 7, 7, 7, 99, 99,
        15, 0, 0, 7, 15, 7, 99, 99, 31, 0, 0, 7, 31, 7, 99, 99, 63, 0, 0, 7, 63, 7, 99, 99, 3, 0, 0, 15, 3, 15, 99, 99,
        7, 0, 0, 15, 7, 15, 99, 99, 15, 0, 0, 15, 15, 15, 99, 99, 31, 0, 0, 15, 31, 15, 99, 99, 63, 0, 0, 15, 63, 15, 99, 99,
        3, 0, 0, 31, 3, 31, 99, 99, 7, 0, 0, 31, 7, 31, 99, 99, 15, 0, 0, 31, 15, 31, 99, 99, 31, 0, 0, 31, 31, 31, 99, 99,
        63, 0, 0, 31, 63, 31, 99, 99, 3, 0, 0, 63, 3, 63, 99, 99, 7, 0, 0, 63, 7, 63, 99, 99, 15, 0, 0, 63, 15, 63, 99, 99,
        31, 0, 0, 63, 31, 63, 99, 99, 63, 0, 0, 63, 63, 63, 99, 99, 3, 3, 0, 3, 3, 0, 0, 0, 7, 3, 0, 3, 7, 0, 0, 0,
        15, 3, 0, 3, 15, 0, 0, 0, 31, 3, 0, 3, 31, 0, 0, 0, 63, 3, 0, 3, 63, 0, 0, 0, 3, 7, 0, 7, 3, 0, 0, 0,
        7, 7, 0, 7, 7, 0, 0, 0, 15, 7, 0, 7, 15, 0, 0, 0, 31, 7, 0, 7, 31, 0, 0, 0, 63, 7, 0, 7, 63, 0, 0, 0,
        3, 15, 0, 15, 3, 0, 0, 0, 7, 15, 0, 15, 7, 0, 0, 0, 15, 15, 0, 15, 15, 0, 0, 0, 31, 15, 0, 15, 31, 0, 0, 0,
        63, 15, 0, 15, 63, 0, 0, 0, 3, 31, 0, 31, 3, 0, 0, 0, 7, 31, 0, 31, 7, 0, 0, 0, 15, 31, 0, 31, 15, 0, 0, 0,
        31, 31, 0, 31, 31, 0, 0, 0, 63, 31, 0, 31, 63, 0, 0, 0, 3, 63, 0, 63, 3, 0, 0, 0, 7, 63, 0, 63, 7, 0, 0, 0,
        15, 63, 0, 63, 0, 0, 0, 0, 31, 63, 0, 63, 31, 0, 0, 0, 63, 63, 0, 63, 63, 0, 0, 0, 3, 3, 3, 0, 0, 3, 0, 0,
        7, 3, 7, 0, 0, 3, 0, 0, 15, 3, 15, 0, 0, 3, 0, 0, 31, 3, 31, 0, 0, 3, 0, 0, 63, 3, 63, 0, 0, 3, 0, 0,
        3, 7, 3, 0, 0, 7, 0, 0, 7, 7, 7, 0, 0, 7, 0, 0, 15, 7, 15, 0, 0, 7, 0, 0, 31, 7, 31, 0, 0, 7, 0, 0,
        63, 7, 63, 0, 0, 7, 0, 0, 3, 15, 3, 0, 0, 15, 0, 0, 7, 15, 7, 0, 0, 15, 0, 0, 15, 15, 15, 0, 0, 15, 0, 0,
        31, 15, 31, 0, 0, 15, 0, 0, 63, 15, 63, 0, 0, 15, 0, 0, 3, 31, 3, 0, 0, 31, 0, 0, 7, 31, 7, 0, 0, 31, 0, 0,
        15, 31, 15, 0, 0, 31, 0, 0, 31, 31, 31, 0, 0, 31, 0, 0, 63, 31, 63, 0, 0, 31, 0, 0, 3, 63, 3, 0, 0, 63, 0, 0,
        7, 63, 7, 0, 0, 63, 0, 0, 15, 63, 15, 0, 0, 63, 0, 0, 31, 63, 31, 0, 0, 63, 0, 0, 63, 63, 63, 0, 0, 63, 0, 0,
        0, 3, 3, 0, 3, 3, 99, 99, 0, 3, 7, 0, 7, 3, 99, 99, 0, 3, 15, 0, 15, 3, 99, 99, 0, 3, 31, 0, 31, 3, 99, 99,
        0, 3, 63, 0, 63, 3, 99, 99, 0, 7, 3, 0, 3, 7, 99, 99, 0, 7, 7, 0, 7, 7, 99, 99, 0, 7, 15, 0, 15, 7, 99, 99,
        0, 7, 31, 0, 31, 7, 99, 99, 0, 7, 63, 0, 63, 7, 99, 99, 0, 15, 3, 0, 3, 15, 99, 99, 0, 15, 7, 0, 7, 15, 99, 99,
        0, 15, 15, 0, 15, 15, 99, 99, 0, 15, 31, 0, 31, 15, 99, 99, 0, 15, 63, 0, 63, 15, 99, 99, 0, 31, 3, 0, 3, 31, 99, 99,
        0, 31, 7, 0, 7, 31, 99, 99, 0, 31, 15, 0, 15, 31, 99, 99, 0, 31, 31, 0, 31, 31, 99, 99, 0, 31, 63, 0, 63, 31, 99, 99,
        0, 63, 3, 0, 3, 63, 99, 99, 0, 63, 7, 0, 7, 63, 99, 99, 0, 63, 15, 0, 15, 63, 99, 99, 0, 63, 31, 0, 31, 63, 99, 99,
        0, 63, 63, 0, 63, 63, 99, 99, 0, 3, 3, 3, 3, 0, 99, 99, 0, 3, 7, 3, 7, 0, 99, 99, 0, 3, 15, 3, 15, 0, 99, 99,
        0, 3, 31, 3, 31, 0, 99, 99, 0, 3, 63, 3, 63, 0, 99, 99, 0, 7, 3, 7, 3, 0, 99, 99, 0, 7, 7, 7, 7, 0, 99, 99,
        0, 7, 15, 7, 15, 0, 99, 99, 0, 7, 31, 7, 31, 0, 99, 99, 0, 7, 63, 7, 63, 0, 99, 99, 0, 15, 3, 15, 3, 0, 99, 99,
        0, 15, 7, 15, 7, 0, 99, 99, 0, 15, 15, 15, 15, 0, 99, 99, 0, 15, 31, 15, 31, 0, 99, 99, 0, 15, 63, 15, 63, 0, 99, 99,
        0, 31, 3, 31, 3, 0, 99, 99, 0, 31, 7, 31, 7, 0, 99, 99, 0, 31, 15, 31, 15, 0, 99, 99, 0, 31, 31, 31, 31, 0, 99, 99,
        0, 31, 63, 31, 63, 0, 99, 99, 0, 63, 3, 63, 3, 0, 99, 99, 0, 63, 7, 63, 7, 0, 99, 99, 0, 63, 15, 63, 15, 0, 99, 99,
        0, 63, 31, 63, 31, 0, 99, 99, 0, 63, 63, 63, 63, 0, 99, 99, 0, 0, 3, 3, 0, 3, 99, 99, 0, 0, 7, 3, 0, 3, 99, 99,
        0, 0, 15, 3, 0, 3, 99, 99, 0, 0, 31, 3, 0, 3, 99, 99, 0, 0, 63, 3, 0, 3, 99, 99, 0, 0, 3, 7, 0, 7, 99, 99,
        0, 0, 7, 7, 0, 7, 99, 99, 0, 0, 15, 7, 0, 7, 99, 99, 0, 0, 31, 7, 0, 7, 99, 99, 0, 0, 63, 7, 0, 7, 99, 99,
        0, 0, 3, 15, 0, 15, 99, 99, 0, 0, 7, 15, 0, 15, 99, 99, 0, 0, 15, 15, 0, 15, 99, 99, 0, 0, 31, 15, 0, 15, 99, 99,
        0, 0, 63, 15, 0, 15, 99, 99, 0, 0, 3, 31, 0, 31, 99, 99, 0, 0, 7, 31, 0, 31, 99, 99, 0, 0, 15, 31, 0, 31, 99, 99,
        0, 0, 31, 31, 0, 31, 99, 99, 0, 0, 63, 31, 0, 31, 99, 99, 0, 0, 3, 63, 0, 63, 99, 99, 0, 0, 7, 63, 0, 63, 99, 99,
        0, 0, 15, 63, 0, 63, 99, 99, 0, 0, 31, 63, 0, 63, 99, 99, 0, 0, 63, 63, 0, 63, 99, 99, 0, 0, 0, 3, 3, 3, 99, 99,
        0, 0, 0, 3, 7, 3, 99, 99, 0, 0, 0, 3, 15, 3, 99, 99, 0, 0, 0, 3, 31, 3, 99, 99, 0, 0, 0, 3, 63, 3, 99, 99,
        0, 0, 0, 7, 3, 7, 99, 99, 0, 0, 0, 7, 7, 7, 99, 99, 0, 0, 0, 7, 15, 7, 99, 99, 0, 0, 0, 7, 31, 7, 99, 99,
        0, 0, 0, 7, 63, 7, 99, 99, 0, 0, 0, 15, 3, 15, 99, 99, 0, 0, 0, 15, 7, 15, 99, 99, 0, 0, 0, 15, 15, 15, 99, 99,
        0, 0, 0, 15, 31, 15, 99, 99, 0, 0, 0, 15, 63, 15, 99, 99, 0, 0, 0, 31, 3, 31, 99, 99, 0, 0, 0, 31, 7, 31, 99, 99,
        0, 0, 0, 31, 15, 31, 99, 99, 0, 0, 0, 31, 31, 31, 99, 99, 0, 0, 0, 31, 63, 31, 99, 99, 0, 0, 0, 63, 3, 63, 99, 99,
        0, 0, 0, 63, 7, 63, 99, 99, 0, 0, 0, 63, 15, 63, 99, 99, 0, 0, 0, 63, 31, 63, 99, 99, 0, 0, 0, 63, 63, 63, 99, 99,
        3, 3, 0, 3, 0, 0, 99, 99, 7, 3, 0, 3, 0, 0, 99, 99, 15, 3, 0, 3, 0, 0, 99, 99, 31, 3, 0, 3, 0, 0, 99, 99,
        63, 3, 0, 3, 0, 0, 99, 99, 3, 7, 0, 7, 0, 0, 99, 99, 7, 7, 0, 7, 0, 0, 99, 99, 15, 7, 0, 7, 0, 0, 99, 99,
        31, 7, 0, 7, 0, 0, 99, 99, 63, 7, 0, 7, 0, 0, 99, 99, 3, 15, 0, 15, 0, 0, 99, 99, 7, 15, 0, 15, 0, 0, 99, 99,
        15, 15, 0, 15, 0, 0, 99, 99, 31, 15, 0, 15, 0, 0, 99, 99, 63, 15, 0, 15, 0, 0, 99, 99, 3, 31, 0, 31, 0, 0, 99, 99,
        7, 31, 0, 31, 0, 0, 99, 99, 15, 31, 0, 31, 0, 0, 99, 99, 31, 31, 0, 31, 0, 0, 99, 99, 63, 31, 0, 31, 0, 0, 99, 99,
        3, 63, 0, 63, 0, 0, 99, 99, 7, 63, 0, 63, 0, 0, 99, 99, 15, 63, 0, 63, 0, 0, 99, 99, 31, 63, 0, 63, 0, 0, 99, 99,
        63, 63, 0, 63, 0, 0, 99, 99, 3, 3, 0, 0, 0, 3, 99, 99, 7, 3, 0, 0, 0, 3, 99, 99, 15, 3, 0, 0, 0, 3, 99, 99,
        31, 3, 0, 0, 0, 3, 99, 99, 63, 3, 0, 0, 0, 3, 99, 99, 3, 7, 0, 0, 0, 7, 99, 99, 7, 7, 0, 0, 0, 7, 99, 99,
        15, 7, 0, 0, 0, 7, 99, 99, 31, 7, 0, 0, 0, 7, 99, 99, 63, 7, 0, 0, 0, 7, 99, 99, 3, 15, 0, 0, 0, 15, 99, 99,
        7, 15, 0, 0, 0, 15, 99, 99, 15, 15, 0, 0, 0, 15, 99, 99, 31, 15, 0, 0, 0, 15, 99, 99, 63, 15, 0, 0, 0, 15, 99, 99,
        3, 31, 0, 0, 0, 31, 99, 99, 7, 31, 0, 0, 0, 31, 99, 99, 15, 31, 0, 0, 0, 31, 99, 99, 31, 31, 0, 0, 0, 31, 99, 99,
        63, 31, 0, 0, 0, 31, 99, 99, 3, 63, 0, 0, 0, 63, 99, 99, 7, 63, 0, 0, 0, 63, 99, 99, 15, 63, 0, 0, 0, 63, 99, 99,
        31, 63, 0, 0, 0, 63, 99, 99, 63, 63, 0, 0, 0, 63, 99, 99, 0, 3, 0, 0, 3, 3, 3, 0, 0, 3, 0, 0, 7, 3, 7, 0,
        0, 3, 0, 0, 15, 3, 15, 0, 0, 3, 0, 0, 31, 3, 31, 0, 0, 3, 0, 0, 63, 3, 63, 0, 0, 7, 0, 0, 3, 7, 3, 0,
        0, 7, 0, 0, 7, 7, 7, 0, 0, 7, 0, 0, 15, 7, 15, 0, 0, 7, 0, 0, 31, 7, 31, 0, 0, 7, 0, 0, 63, 7, 63, 0,
        0, 15, 0, 0, 3, 15, 3, 0, 0, 15, 0, 0, 7, 15, 7, 0, 0, 15, 0, 0, 15, 15, 15, 0, 0, 15, 0, 0, 31, 15, 31, 0,
        0, 15, 0, 0, 63, 15, 63, 0, 0, 31, 0, 0, 3, 31, 3, 0, 0, 31, 0, 0, 7, 31, 7, 0, 0, 31, 0, 0, 15, 31, 15, 0,
        0, 31, 0, 0, 31, 31, 31, 0, 0, 31, 0, 0, 63, 31, 63, 0, 0, 63, 0, 0, 3, 63, 3, 0, 0, 63, 0, 0, 7, 63, 7, 0,
        0, 63, 0, 0, 15, 63, 15, 0, 0, 63, 0, 0, 31, 63, 31, 0, 0, 63, 0, 0, 63, 63, 63, 0, 0, 3, 3, 3, 0, 0, 3, 0,
        0, 3, 7, 3, 0, 0, 7, 0, 0, 3, 15, 3, 0, 0, 15, 0, 0, 3, 31, 3, 0, 0, 31, 0, 0, 3, 63, 3, 0, 0, 63, 0,
        0, 7, 3, 7, 0, 0, 3, 0, 0, 7, 7, 7, 0, 0, 7, 0, 0, 7, 15, 7, 0, 0, 15, 0, 0, 7, 31, 7, 0, 0, 31, 0,
        0, 7, 63, 7, 0, 0, 63, 0, 0, 15, 3, 15, 0, 0, 3, 0, 0, 15, 7, 15, 0, 0, 7, 0, 0, 15, 15, 15, 0, 0, 15, 0,
        0, 15, 31, 15, 0, 0, 31, 0, 0, 15, 63, 15, 0, 0, 63, 0, 0, 31, 3, 31, 0, 0, 3, 0, 0, 31, 7, 31, 0, 0, 7, 0,
        0, 31, 15, 31, 0, 0, 15, 0, 0, 31, 31, 31, 0, 0, 31, 0, 0, 31, 63, 31, 0, 0, 63, 0, 0, 63, 3, 63, 0, 0, 3, 0,
        0, 63, 7, 63, 0, 0, 7, 0, 0, 63, 15, 63, 0, 0, 15, 0, 0, 63, 31, 63, 0, 0, 31, 0, 0, 63, 63, 63, 0, 0, 63, 0,
    };
}

// Triangles from CrashGfx made into a mesh for the 3D view: the texture regions they use packed into one atlas
// (with a texel of edge around each, so filtering doesn't bleed), drawn with the JSP shader so selection, fog and
// vertex colors work as for EvilEngine geometry. Build and draw on the render thread.
public sealed class CrashMesh : IDisposable
{
    private SharpMesh mesh;
    private ShaderResourceView atlas;
    private Vector3[] triangles = Array.Empty<Vector3>(); // for picking
    private JspRenderData renderData;

    public BoundingBox Bounds { get; private set; }
    public bool IsEmpty => mesh == null;

    private const int AtlasWidth = 1024;

    public static CrashMesh Build(SharpRenderer renderer, List<CrashGfx.Tri> tris)
    {
        var result = new CrashMesh();
        if (tris == null || tris.Count == 0)
            return result;

        // the regions, each decoded once
        var regions = new Dictionary<(byte[] page, uint mode, uint rgninfo), (int x, int y, int w, int h, bool semi)>();
        var pixels = new List<(byte[] bgra, int w, int h, int x, int y)>();
        int cx = 0, cy = 0, shelf = 0;

        (int x, int y) Place(int w, int h)
        {
            int cw = w + 2, ch = h + 2;
            if (cx + cw > AtlasWidth)
            {
                cx = 0;
                cy += shelf;
                shelf = 0;
            }
            var at = (cx, cy);
            cx += cw;
            shelf = Math.Max(shelf, ch);
            return at;
        }

        // a white block for untextured polygons
        var white = new byte[4 * 4 * 4];
        Array.Fill(white, (byte)0xFF);
        var whiteAt = Place(4, 4);
        pixels.Add((white, 4, 4, whiteAt.x, whiteAt.y));

        foreach (var t in tris)
        {
            if (t.Page == null)
                continue;
            var key = (t.Page, (t.Colinfo >> 24) & 0x6Fu, t.Rgninfo);
            if (regions.ContainsKey(key))
                continue;
            byte[] bgra = CrashGfx.DecodeRegion(t.Page, t.Colinfo, t.Rgninfo, out int w, out int h);
            bool semi = false;
            for (int i = 3; i < bgra.Length; i += 4)
                if (bgra[i] == 0x7F)
                {
                    semi = true;
                    break;
                }
            var at = Place(w, h);
            regions[key] = (at.x, at.y, w, h, semi);
            pixels.Add((bgra, w, h, at.x, at.y));
        }

        int atlasHeight = Math.Max(cy + shelf, 1);
        var atlasData = new byte[AtlasWidth * atlasHeight * 4];
        foreach (var (bgra, w, h, x0, y0) in pixels)
            for (int y = -1; y <= h; y++)
                for (int x = -1; x <= w; x++)
                {
                    int sx = Math.Clamp(x, 0, w - 1), sy = Math.Clamp(y, 0, h - 1);
                    Array.Copy(bgra, (sy * w + sx) * 4, atlasData, ((y0 + 1 + y) * AtlasWidth + (x0 + 1 + x)) * 4, 4);
                }

        // the vertices: opaque polygons first, then the see-through ones
        var opaque = new List<VertexColoredTexturedNormalized>();
        var see = new List<VertexColoredTexturedNormalized>();
        var picking = new List<Vector3>();
        var whiteUV = new Vector2((whiteAt.x + 3f) / AtlasWidth, (whiteAt.y + 3f) / atlasHeight);
        Vector3 lo = new Vector3(float.MaxValue), hi = new Vector3(float.MinValue);

        foreach (var t in tris)
        {
            bool textured = t.Page != null;
            (int x, int y, int w, int h, bool semi) rg = default;
            if (textured)
                rg = regions[(t.Page, (t.Colinfo >> 24) & 0x6Fu, t.Rgninfo)];
            bool seeThrough = textured ? rg.semi && t.Blend != CrashGfx.BlendOpaque : t.Blend == CrashGfx.BlendAverage;
            var list = seeThrough ? see : opaque;
            for (int k = 0; k < 3; k++)
            {
                Color c = t.C[k];
                Vector2 uv;
                if (textured)
                {
                    // the PS1 shows texel * color / 128
                    c = new Color((byte)Math.Min(c.R * 2, 255), (byte)Math.Min(c.G * 2, 255), (byte)Math.Min(c.B * 2, 255), (byte)0xFF);
                    uv = new Vector2((rg.x + 1 + t.T[k].X) / AtlasWidth, (rg.y + 1 + t.T[k].Y) / atlasHeight);
                }
                else
                {
                    c.A = t.Blend == CrashGfx.BlendAverage ? (byte)0x80 : (byte)0xFF;
                    uv = whiteUV;
                }
                list.Add(new VertexColoredTexturedNormalized(t.P[k], uv, c, Vector3.UnitY));
                picking.Add(t.P[k]);
                lo = Vector3.Min(lo, t.P[k]);
                hi = Vector3.Max(hi, t.P[k]);
            }
        }

        var vertices = opaque.Concat(see).ToArray();
        var indices = Enumerable.Range(0, vertices.Length).ToArray();
        result.atlas = renderer.device.CreateTextureFromBgraMipmaps(AtlasWidth, atlasHeight, new[] { atlasData },
            RWTextureAddressMode.TEXTUREADDRESSCLAMP, RWTextureAddressMode.TEXTUREADDRESSCLAMP);
        var subsets = new List<SharpSubSet>
        {
            new SharpSubSet(0, opaque.Count, result.atlas),
            new SharpSubSet(opaque.Count, see.Count, result.atlas),
        };
        result.mesh = SharpMesh.Create(renderer.device, vertices, indices, subsets);
        result.triangles = picking.ToArray();
        result.Bounds = new BoundingBox(lo, hi);
        return result;
    }

    public void Draw(SharpRenderer renderer, Matrix world, bool isSelected)
    {
        if (mesh == null)
            return;
        renderData.worldViewProjection = world * renderer.viewProjection;
        renderData.FogColor = renderer.Fog?.FogColor.ToVector4() ?? Vector4.Zero;
        renderData.FogStart = renderer.Fog?.StartDistance ?? 0f;
        renderData.FogEnd = renderer.Fog?.EndDistance ?? 0f;
        renderData.FogEnable = renderer.Fog != null && !AssetFOG.DontRender;
        renderData.SelectedObjectColor = isSelected ? renderer.selectedObjectColor : Vector4.Zero;
        renderData.VertexColorEnable = renderer.RenderVertexColors;
        renderData.LightmapEnable = false;
        renderData.MaterialColor = Vector4.One;

        renderer.device.SetBlendStateAlphaBlend();
        renderer.device.DeviceContext.VertexShader.SetConstantBuffer(0, renderer.jspBuffer.Buffer);
        renderer.device.DeviceContext.PixelShader.SetConstantBuffer(0, renderer.jspBuffer.Buffer);
        mesh.Begin(renderer.device);

        for (int j = 0; j < mesh.SubSets.Count; j++)
        {
            if (mesh.SubSets[j].IndexCount == 0)
                continue;
            renderer.device.SetDefaultDepthState();
            if (j == 1)
                renderer.device.DisableDepthBufferWrite(); // see-through polygons don't hide what's behind them
            renderer.device.SetCullModeNone();
            renderer.device.ApplyRasterState();
            renderData.AlphaDiscard = j == 0 ? 0.5f : 0.01f; // transparent black texels aren't drawn
            renderer.jspBuffer.UpdateValue(renderData);
            renderer.jspShader.Apply();
            if (atlas.Tag is SharpDevice.SamplerSettings sampler)
                renderer.device.SetSamplerState(sampler);
            renderer.device.UpdateAllStates();
            mesh.Draw(renderer.device, j);
        }
        renderer.device.SetDefaultDepthState();
        renderer.device.UpdateAllStates();
    }

    // The nearest triangle a ray meets, as a distance along it
    public float? Intersect(Ray ray, Matrix world)
    {
        if (mesh == null)
            return null;
        Matrix.Invert(ref world, out Matrix inv);
        var local = new Ray(Vector3.TransformCoordinate(ray.Position, inv), Vector3.Normalize(Vector3.TransformNormal(ray.Direction, inv)));
        var bounds = Bounds;
        if (!local.Intersects(ref bounds))
            return null;
        float? best = null;
        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            Vector3 a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            if (local.Intersects(ref a, ref b, ref c, out float d) && (best == null || d < best))
                best = d;
        }
        if (best == null)
            return null;
        // back to a distance along the original ray
        Vector3 hit = Vector3.TransformCoordinate(local.Position + local.Direction * best.Value, world);
        return Vector3.Distance(ray.Position, hit);
    }

    public void Dispose()
    {
        mesh?.Dispose();
        mesh = null;
        atlas?.Dispose();
        atlas = null;
    }
}
