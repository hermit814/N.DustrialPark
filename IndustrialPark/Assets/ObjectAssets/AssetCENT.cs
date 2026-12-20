using HipHopFile;
using IndustrialPark.ArchiveEditors;
using IndustrialPark.Archives;
using System;
using System.ComponentModel;
using System.Drawing.Design;
using System.Linq;
using SharpDX;
using System.Collections.Generic;

namespace IndustrialPark.Assets;

// The CENT (Crash Entity) asset of the evilengine repo's Crash support (src/Engine/Game/crash/zGoolObject.h,
// docs/crash_gool.md): one GOOL object in an EvilEngine scene. It's a custom asset type, so it's kept as an
// AssetType.Custom asset with the type code "CENT".
//
// Layout (the archive's endianness; big-endian on GameCube):
//   xBaseAsset (8)
//   goolID, execEID, subtype, flags, position (3 floats), yaw, creatorID, syncEntityID, argc, args[4]
//   with CENT_FLAG_ENTITY (0x80): zCrashEntEntity (16) + pathLength xVec3 points (meters)
//   with CENT_FLAG_ZONE (0x100): zCrashEntZone (128)
//   links
public class AssetCENT : BaseAsset, IRenderableAsset, IClickableAsset, IAssetCopyPasteTransformation, IDisposableAsset
{
    public const string TypeCode = "CENT";

    public const uint FlagEntity = 0x80;
    public const uint FlagZone = 0x100;

    private const string categoryName = "Crash Entity";
    private const string categoryEntity = "Crash Entity: Spawn Data";
    private const string categoryZone = "Crash Entity: Zone Data";

    public override string AssetInfo
    {
        get
        {
            string what = GoolExecutable != 0 ? "" : ExecEID.Length > 0 ? $"{ExecEID}, " : "no GOOL, ";
            string path = HasEntityData ? $", {Path.Length} path point{(Path.Length == 1 ? "" : "s")}" : "";
            return $"{TypeCode}: {what}subtype {Subtype}{path}";
        }
    }

    // ---------------------------------------------------------------- the object

    [Category(categoryName), DisplayName("GOOL Executable"),
     Description("The GOOL asset (an NSF GOOL entry) the object runs.")]
    public AssetID GoolExecutable { get; set; }

    private uint _execEID;
    [Category(categoryName), DisplayName("GOOL Executable EID"),
     Description("With no GOOL Executable asset: a GOOL executable picked by its NSF entry name (EID), as Crash names " +
                 "them (five characters, e.g. \"WillC\"), or [hex] for a raw value. Empty for none.")]
    public string ExecEID
    {
        get => _execEID == 0 ? "" : CrashNSF.EIDToString(_execEID);
        set => _execEID = CrashNSF.StringToEID(value);
    }

    [Category(categoryName), Description("GOOL subtype: picks the object's initial state.")]
    public int Subtype { get; set; }

    [Category(categoryName), Description("CENT_FLAG_* (zGoolObject.h).")]
    public FlagBitmask Flags { get; set; } = IntFlagsDescriptor(
        "Spawn On Start",
        "Use Position",
        "Only Accepted Events Fire Links",
        "Children Send Events As This",
        "Spawn Zone's Objects",
        "Require Crash (c1 behavior)",
        "Sync Rotation",
        "Has Spawn Data",
        "Has Zone Data");

    [Category(categoryName), DisplayName("Has Spawn Data"),
     Description("The object has Crash entity data (spawn flags, group, ID, mode flags and a path), as a zone's " +
                 "entities have. Same as flag 7 (0x80).")]
    public bool HasEntityData
    {
        get => (Flags.FlagValueInt & FlagEntity) != 0;
        set => Flags.FlagValueInt = value ? Flags.FlagValueInt | FlagEntity : Flags.FlagValueInt & ~FlagEntity;
    }

    [Category(categoryName), DisplayName("Has Zone Data"),
     Description("The object gets a zone of its own (flags, box, water and lighting) instead of the level zone it's " +
                 "in. Same as flag 8 (0x100).")]
    public bool HasZoneData
    {
        get => (Flags.FlagValueInt & FlagZone) != 0;
        set => Flags.FlagValueInt = value ? Flags.FlagValueInt | FlagZone : Flags.FlagValueInt & ~FlagZone;
    }

    // The asset's own position field; where the object is (Placement) can be its path's first point instead
    private Vector3 _position;

    // Where the object appears: its position with Use Position, else (with spawn data) its path's first point
    private bool PathPlaces => HasEntityData && _path.Length > 0 && (Flags.FlagValueInt & 0x2) == 0;

    [Browsable(false)]
    public Vector3 Placement => PathPlaces ? new Vector3(_path[0].X, _path[0].Y, _path[0].Z) : _position;

    // Moves the object: its position and its whole path, by the same amount
    private void MoveBy(Vector3 delta)
    {
        if (delta == Vector3.Zero)
            return;
        _position += delta;
        if (HasEntityData)
            foreach (var p in _path)
            {
                p.X = (float)p.X + delta.X;
                p.Y = (float)p.Y + delta.Y;
                p.Z = (float)p.Z + delta.Z;
            }
    }

    [Category(categoryName), Description("Meters: where the object is. With Use Position, the asset's position; " +
                                         "otherwise its path's first point. Moving it moves its path along.")]
    public AssetSingle PositionX
    {
        get => Placement.X;
        set => MoveBy(new Vector3(value - Placement.X, 0f, 0f));
    }
    [Category(categoryName), Description("Meters. Moving it moves its path along.")]
    public AssetSingle PositionY
    {
        get => Placement.Y;
        set => MoveBy(new Vector3(0f, value - Placement.Y, 0f));
    }
    [Category(categoryName), Description("Meters. Moving it moves its path along.")]
    public AssetSingle PositionZ
    {
        get => Placement.Z;
        set => MoveBy(new Vector3(0f, 0f, value - Placement.Z));
    }
    [Category(categoryName), Description("Degrees. Used with Use Position.")]
    public AssetSingle Yaw { get; set; }

    [Category(categoryName), Description("The asset GOOL sees as the object's creator (none if 0).")]
    public AssetID Creator { get; set; }

    [Category(categoryName), DisplayName("Sync Entity"),
     Description("An entity moved to follow the GOOL object every frame (none if 0). With Sync Rotation it turns with it too.")]
    public AssetID SyncEntity { get; set; }

    private int[] _args = [];
    [Category(categoryName), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("The initial state's arguments (up to 4), raw: GOOL fixed point, 256 is 1.0 for most values.")]
    public int[] Arguments
    {
        get => _args;
        set => _args = (value ?? []).Take(4).ToArray();
    }

    [Category(categoryName), DisplayName("Arguments (decimal)"), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("The same arguments as decimals (raw / 256).")]
    public AssetSingle[] ArgumentsDecimal
    {
        get => _args.Select(a => (AssetSingle)(a / 256f)).ToArray();
        set => _args = (value ?? []).Take(4).Select(a => (int)Math.Round((float)a * 256f)).ToArray();
    }

    // ---------------------------------------------------------------- spawn data (zCrashEntEntity)

    [Category(categoryEntity), DisplayName("Spawn Flags"), TypeConverter(typeof(HexUShortTypeConverter)),
     Description("c1 spawn_flags. Bit 0 set: the init values are mode flags only (not a rotation). Used with Has Spawn Data.")]
    public ushort SpawnFlags { get; set; }

    [Category(categoryEntity), Description("c1 group: 3 updates (0 is read as 3).")]
    public ushort Group { get; set; } = 3;

    [Category(categoryEntity), DisplayName("Spawn ID"),
     Description("c1 entity ID: the object's slot in the level's spawn states.")]
    public ushort SpawnID { get; set; }

    [Category(categoryEntity), DisplayName("Init A"), Description("c1 init_flags_a: mode flags a (and, without spawn flag 0, a rotation).")]
    public short InitA { get; set; }
    [Category(categoryEntity), DisplayName("Init B"), Description("c1 init_flags_b: mode flags b.")]
    public short InitB { get; set; }
    [Category(categoryEntity), DisplayName("Init C"), Description("c1 init_flags_c: mode flags c.")]
    public short InitC { get; set; }

    private CrashPathPoint[] _path = [];
    [Category(categoryEntity), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("The entity's path, in meters in the scene. The first point places the object.")]
    public CrashPathPoint[] Path
    {
        get => _path;
        set => _path = (value ?? []).Take(ushort.MaxValue).ToArray();
    }

    // ---------------------------------------------------------------- zone data (zCrashEntZone)

    [Category(categoryZone), DisplayName("Zone Flags"), Description("c1 zone header flags. Used with Has Zone Data.")]
    public FlagBitmask ZoneFlags { get; set; } = IntFlagsDescriptor(
        "Up/Down Camera",        // 0x1
        "Bottom Not Solid",      // 0x2
        "Water",                 // 0x4
        "Location-Based Waits",  // 0x8
        null, null, null, null, null, null, null, null, null,
        "Spawns Not Saved",      // 0x2000
        null, null, null,
        "Solid Top",             // 0x20000
        null, null,
        "No Walls");             // 0x100000

    [Category(categoryZone), DisplayName("Bounds Min X"), Description("Meters: the zone's box. Its bottom catches (or, with Bottom Not Solid, kills) what falls below it.")]
    public AssetSingle BoundsMinX { get; set; }
    [Category(categoryZone), DisplayName("Bounds Min Y")]
    public AssetSingle BoundsMinY { get; set; }
    [Category(categoryZone), DisplayName("Bounds Min Z")]
    public AssetSingle BoundsMinZ { get; set; }
    [Category(categoryZone), DisplayName("Bounds Max X")]
    public AssetSingle BoundsMaxX { get; set; }
    [Category(categoryZone), DisplayName("Bounds Max Y"), Description("Meters. With Solid Top, the box's top is a ceiling.")]
    public AssetSingle BoundsMaxY { get; set; }
    [Category(categoryZone), DisplayName("Bounds Max Z")]
    public AssetSingle BoundsMaxZ { get; set; }
    [Category(categoryZone), DisplayName("Water Y"), Description("Meters: the water surface (with Water).")]
    public AssetSingle WaterY { get; set; }

    [Category(categoryZone), DisplayName("Object Colors"), Description("c1 gool_colors for the zone's objects.")]
    public CrashGoolColors ObjectColors { get; set; } = new();
    [Category(categoryZone), DisplayName("Crash Colors"), Description("c1 gool_colors for Crash (the main object).")]
    public CrashGoolColors PlayerColors { get; set; } = new();

    // Places the object at a point: its position (turning Use Position on), and, with spawn data, its path moved
    // along with it so the first point is there
    public void PlaceAt(Vector3 at)
    {
        if (HasEntityData && _path.Length > 0)
        {
            float dx = at.X - (float)_path[0].X, dy = at.Y - (float)_path[0].Y, dz = at.Z - (float)_path[0].Z;
            foreach (var p in _path)
            {
                p.X = (float)p.X + dx;
                p.Y = (float)p.Y + dy;
                p.Z = (float)p.Z + dz;
            }
        }
        _position = at;
        Flags.FlagValueInt |= 0x2;
    }

    // ---------------------------------------------------------------- the 3D view

    public static bool dontRender = false;
    public static bool dontRenderPaths = false;

    // What GOOL executables look like, shared by the entities that run them: by executable and lighting. Used on
    // the render thread only.
    private sealed class Look
    {
        public CrashMesh Mesh;
        public bool Sprite;
        public HashSet<uint> Missing = new();
        public bool NoGool;
        public long Built;
    }
    private static readonly Dictionary<(uint gool, int colors), Look> looks = new();

    private BoundingBox boundingBox;
    private SharpDX.Direct3D11.Buffer pathBuffer;
    private int pathCount;
    private volatile bool pathDirty = true;

    private uint GoolAssetID => GoolExecutable != 0 ? (uint)GoolExecutable : _execEID != 0 ? CrashGfx.AssetIDOfEID(_execEID) : 0u;

    private short[] LookColors => HasZoneData && ObjectColors != null ? ObjectColors.Raw : null;

    private Look GetLook(SharpRenderer renderer)
    {
        uint gool = GoolAssetID;
        if (gool == 0)
            return null;
        short[] colors = LookColors;
        int colorsKey = 0;
        if (colors != null)
            foreach (short c in colors)
                colorsKey = colorsKey * 31 + c;
        var key = (gool, colorsKey);
        long now = Environment.TickCount64;
        if (looks.TryGetValue(key, out Look look))
        {
            // what it needed wasn't loaded yet: look again every few seconds
            if ((look.Missing.Count == 0 && !look.NoGool) || now - look.Built < 3000)
                return look;
            bool found = look.NoGool && CrashGfx.FindEntryByAssetID(gool) != null;
            foreach (uint eid in look.Missing)
                if (CrashGfx.FindEntry(eid) != null)
                {
                    found = true;
                    break;
                }
            if (!found)
            {
                look.Built = now;
                return look;
            }
            look.Mesh?.Dispose();
        }
        look = new Look { Built = now };
        try
        {
            byte[] data = CrashGfx.FindEntryByAssetID(gool);
            if (data == null)
                look.NoGool = true;
            else
                look.Mesh = CrashMesh.Build(renderer, CrashGfx.EmitGoolLook(data, colors, look.Missing, out look.Sprite));
        }
        catch
        {
            look.Mesh = null;
        }
        looks[key] = look;
        return look;
    }

    private Matrix ModelWorld => ((Flags.FlagValueInt & 0x2) != 0 ? Matrix.RotationY(MathUtil.DegreesToRadians(Yaw)) : Matrix.Identity) *
                                 Matrix.Translation(Placement);

    public void CalculateTransformation(SharpRenderer renderer)
    {
        Vector3 at = Placement;
        boundingBox = new BoundingBox(at - new Vector3(0.3f), at + new Vector3(0.3f));
        pathDirty = true;
    }

    public float GetDistanceFrom(Vector3 position) => Vector3.Distance(position, Placement);

    public bool ShouldDraw(SharpRenderer renderer)
    {
        if (isSelected)
            return true;
        if (dontRender || isInvisible)
            return false;
        return renderer.frustum.Intersects(ref boundingBox);
    }

    public void Draw(SharpRenderer renderer)
    {
        Look look = null;
        try
        {
            look = GetLook(renderer);
        }
        catch { }

        if (look?.Mesh != null && !look.Mesh.IsEmpty)
        {
            Matrix world = look.Sprite
                ? Matrix.BillboardRH(Placement, renderer.Camera.Position, renderer.Camera.Up, renderer.Camera.Forward)
                : ModelWorld;
            look.Mesh.Draw(renderer, world, isSelected);
            // the clickable box follows the model
            var b = look.Mesh.Bounds;
            var corners = b.GetCorners();
            for (int i = 0; i < corners.Length; i++)
                corners[i] = Vector3.TransformCoordinate(corners[i], world);
            boundingBox = BoundingBox.FromPoints(corners);
        }
        else
            renderer.DrawCube(Matrix.Translation(Placement), isSelected, 0.3f);

        if (!dontRenderPaths && HasEntityData && _path.Length > 1)
        {
            if (pathDirty || pathBuffer == null)
            {
                pathBuffer?.Dispose();
                var points = _path.Select(p => new Vector3(p.X, p.Y, p.Z)).ToArray();
                pathBuffer = SharpDX.Direct3D11.Buffer.Create(renderer.device.Device, SharpDX.Direct3D11.BindFlags.VertexBuffer, points);
                pathCount = points.Length;
                pathDirty = false;
            }
            renderer.DrawSpline(pathBuffer, pathCount, Matrix.Identity,
                isSelected ? renderer.selectedObjectColor : Color.Orange.ToVector4(), false);
        }
    }

    public float? GetIntersectionPosition(SharpRenderer renderer, Ray ray)
    {
        if (!ShouldDraw(renderer) || !ray.Intersects(ref boundingBox, out float distance))
            return null;
        return distance;
    }

    public BoundingBox GetBoundingBox() => boundingBox;

    [Browsable(false)]
    public bool SpecialBlendMode(SharpRenderer renderer) => false;

    public void Dispose()
    {
        pathBuffer?.Dispose();
        pathBuffer = null;
    }

    // Copy/paste transformation: where the object is (its path comes along) and its yaw
    public AssetTransformation GetTransformation()
    {
        Vector3 at = Placement;
        return new AssetTransformation()
        {
            _positionX = at.X,
            _positionY = at.Y,
            _positionZ = at.Z,
            _yaw = Yaw,
        };
    }

    public void SetTransformation(AssetTransformation transformation)
    {
        MoveBy(new Vector3(transformation._positionX, transformation._positionY, transformation._positionZ) - Placement);
        Yaw = transformation._yaw;
    }

    // ---------------------------------------------------------------- reading and writing

    public AssetCENT(string assetName, Vector3 position) : base(assetName, AssetType.Custom, BaseAssetType.Unknown_Other)
    {
        customAssetTypeCode = TypeCode;
        Flags.FlagValueInt = 0x1 | 0x2; // spawn on start, at its position
        _position = position;
    }

    public AssetCENT(Section_AHDR AHDR, EndianBinaryReader reader) : base(AHDR, reader)
    {
        GoolExecutable = reader.ReadUInt32();
        _execEID = reader.ReadUInt32();
        Subtype = reader.ReadInt32();
        Flags.FlagValueInt = reader.ReadUInt32();
        _position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        Yaw = reader.ReadSingle();
        Creator = reader.ReadUInt32();
        SyncEntity = reader.ReadUInt32();
        uint argc = reader.ReadUInt32();
        var args = new int[4];
        for (int i = 0; i < 4; i++)
            args[i] = reader.ReadInt32();
        _args = args.Take((int)Math.Min(argc, 4)).ToArray();

        if (HasEntityData)
        {
            SpawnFlags = reader.ReadUInt16();
            Group = reader.ReadUInt16();
            SpawnID = reader.ReadUInt16();
            int pathLength = reader.ReadUInt16();
            InitA = reader.ReadInt16();
            InitB = reader.ReadInt16();
            InitC = reader.ReadInt16();
            reader.ReadUInt16(); // pad
            _path = new CrashPathPoint[pathLength];
            for (int i = 0; i < pathLength; i++)
                _path[i] = new CrashPathPoint(reader);
        }

        if (HasZoneData)
        {
            ZoneFlags.FlagValueInt = reader.ReadUInt32();
            BoundsMinX = reader.ReadSingle();
            BoundsMinY = reader.ReadSingle();
            BoundsMinZ = reader.ReadSingle();
            BoundsMaxX = reader.ReadSingle();
            BoundsMaxY = reader.ReadSingle();
            BoundsMaxZ = reader.ReadSingle();
            WaterY = reader.ReadSingle();
            ObjectColors = new CrashGoolColors(reader);
            PlayerColors = new CrashGoolColors(reader);
        }
    }

    public override void Serialize(EndianBinaryWriter writer)
    {
        base.Serialize(writer);
        writer.Write(GoolExecutable);
        writer.Write(_execEID);
        writer.Write(Subtype);
        writer.Write(Flags.FlagValueInt);
        writer.Write(_position.X);
        writer.Write(_position.Y);
        writer.Write(_position.Z);
        writer.Write(Yaw);
        writer.Write(Creator);
        writer.Write(SyncEntity);
        writer.Write(_args.Length);
        for (int i = 0; i < 4; i++)
            writer.Write(i < _args.Length ? _args[i] : 0);

        if (HasEntityData)
        {
            writer.Write(SpawnFlags);
            writer.Write(Group);
            writer.Write(SpawnID);
            writer.Write((ushort)_path.Length);
            writer.Write(InitA);
            writer.Write(InitB);
            writer.Write(InitC);
            writer.Write((ushort)0);
            foreach (var p in _path)
                p.Serialize(writer);
        }

        if (HasZoneData)
        {
            writer.Write(ZoneFlags.FlagValueInt);
            writer.Write(BoundsMinX);
            writer.Write(BoundsMinY);
            writer.Write(BoundsMinZ);
            writer.Write(BoundsMaxX);
            writer.Write(BoundsMaxY);
            writer.Write(BoundsMaxZ);
            writer.Write(WaterY);
            (ObjectColors ?? new()).Serialize(writer);
            (PlayerColors ?? new()).Serialize(writer);
        }

        SerializeLinks(writer);
    }
}

// One point of a Crash entity's path (meters)
public class CrashPathPoint : GenericAssetDataContainer
{
    public AssetSingle X { get; set; }
    public AssetSingle Y { get; set; }
    public AssetSingle Z { get; set; }

    public CrashPathPoint() { }

    public CrashPathPoint(EndianBinaryReader reader)
    {
        X = reader.ReadSingle();
        Y = reader.ReadSingle();
        Z = reader.ReadSingle();
    }

    public override void Serialize(EndianBinaryWriter writer)
    {
        writer.Write(X);
        writer.Write(Y);
        writer.Write(Z);
    }

    public override string ToString() => $"[{(float)X:0.###}, {(float)Y:0.###}, {(float)Z:0.###}]";
}

// c1's gool_colors: 24 16-bit values, 4096 (0x1000) is 1.0
public class CrashGoolColors : GenericAssetDataContainer
{
    private const float One = 4096f;
    private readonly short[] v = new short[24];

    private AssetSingle[] Get(int start, int count) =>
        Enumerable.Range(start, count).Select(i => (AssetSingle)(v[i] / One)).ToArray();

    private void Set(int start, int count, AssetSingle[] values)
    {
        for (int i = 0; i < count; i++)
            v[start + i] = values != null && i < values.Length
                ? (short)Math.Clamp(Math.Round((float)values[i] * One), short.MinValue, short.MaxValue)
                : (short)0;
    }

    [DisplayName("Light Matrix"), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("3x3, row by row: the light directions (1.0 is 4096).")]
    public AssetSingle[] LightMatrix { get => Get(0, 9); set => Set(0, 9, value); }

    [DisplayName("Ambient Color"), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("Red, green, blue.")]
    public AssetSingle[] AmbientColor { get => Get(9, 3); set => Set(9, 3, value); }

    [DisplayName("Color Matrix"), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("3x3, row by row: the lights' colors.")]
    public AssetSingle[] ColorMatrix { get => Get(12, 9); set => Set(12, 9, value); }

    [Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("Red, green, blue.")]
    public AssetSingle[] Intensity { get => Get(21, 3); set => Set(21, 3, value); }

    [DisplayName("Raw Values"), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)),
     Description("All 24 values as stored: light matrix [9], color [3], color matrix [9], intensity [3].")]
    public short[] Raw
    {
        get => (short[])v.Clone();
        set
        {
            for (int i = 0; i < 24; i++)
                v[i] = value != null && i < value.Length ? value[i] : (short)0;
        }
    }

    public CrashGoolColors() { }

    public CrashGoolColors(EndianBinaryReader reader)
    {
        for (int i = 0; i < 24; i++)
            v[i] = reader.ReadInt16();
    }

    public override void Serialize(EndianBinaryWriter writer)
    {
        foreach (short s in v)
            writer.Write(s);
    }

    public override string ToString() => "gool_colors";
}
