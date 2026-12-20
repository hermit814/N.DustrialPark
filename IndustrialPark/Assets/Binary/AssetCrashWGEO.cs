using HipHopFile;
using SharpDX;
using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace IndustrialPark.Assets;

// A Crash world geometry entry (WGEO, as Import Crash NSF stores it), drawn in the 3D view with its texture pages
// (TPAG assets in any open archive). The data stays as it is; it's still edited as a generic asset.
public class AssetCrashWGEO : AssetGeneric, IRenderableAsset, IDisposableAsset
{
    public const string TypeCode = "WGEO";

    public static bool dontRender = false;

    private CrashMesh mesh;
    private volatile bool dirty = true;
    private BoundingBox boundingBox;
    private bool backdrop;
    private HashSet<uint> missing = new();
    private long lastTry;

    public AssetCrashWGEO(Section_AHDR AHDR) : base(AHDR) { }

    [Browsable(false)]
    public bool IsBackdrop => backdrop;

    public void CalculateTransformation(SharpRenderer renderer)
    {
        backdrop = CrashGfx.WorldIsBackdrop(Data);
        // the bounds, without decoding textures
        var tris = CrashGfx.EmitWorldPositionsOnly(Data);
        boundingBox = tris.Count > 0 ? BoundingBox.FromPoints(tris.ToArray()) : new BoundingBox();
        dirty = true;
    }

    public float GetDistanceFrom(Vector3 position) => Vector3.Distance(position, boundingBox.Center);

    public bool ShouldDraw(SharpRenderer renderer)
    {
        if (dontRender || isInvisible)
            return false;
        if (backdrop)
            return CrashGfx.DrawBackdrops;
        if (isSelected)
            return true;
        return renderer.frustum.Intersects(ref boundingBox);
    }

    private void EnsureMesh(SharpRenderer renderer)
    {
        long now = Environment.TickCount64;
        // texture pages that weren't loaded yet: look again every few seconds
        bool retry = missing.Count > 0 && now - lastTry > 3000;
        if (!dirty && !retry)
            return;
        if (!dirty)
        {
            lastTry = now;
            bool found = false;
            foreach (uint eid in missing)
                if (CrashGfx.FindEntry(eid) != null)
                {
                    found = true;
                    break;
                }
            if (!found)
                return;
        }
        dirty = false;
        lastTry = now;
        var newMissing = new HashSet<uint>();
        var newMesh = CrashMesh.Build(renderer, CrashGfx.EmitWorld(Data, newMissing));
        mesh?.Dispose();
        mesh = newMesh;
        missing = newMissing;
    }

    private Matrix World(SharpRenderer renderer) => backdrop ? Matrix.Translation(renderer.Camera.Position) : Matrix.Identity;

    public void Draw(SharpRenderer renderer)
    {
        try
        {
            EnsureMesh(renderer);
        }
        catch
        {
            dirty = false; // bad data: don't try every frame
            return;
        }
        mesh?.Draw(renderer, World(renderer), isSelected);
    }

    public float? GetIntersectionPosition(SharpRenderer renderer, Ray ray)
    {
        if (backdrop || !ShouldDraw(renderer) || !ray.Intersects(ref boundingBox))
            return null;
        return mesh?.Intersect(ray, Matrix.Identity);
    }

    [Browsable(false)]
    public bool SpecialBlendMode(SharpRenderer renderer) => false;

    public void Dispose()
    {
        mesh?.Dispose();
        mesh = null;
    }
}
