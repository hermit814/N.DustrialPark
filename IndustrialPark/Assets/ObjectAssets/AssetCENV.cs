using HipHopFile;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing.Design;
using System.Linq;

namespace IndustrialPark.Assets;

// The CENV (Crash Environment) asset of the evilengine repo's Crash support (src/Engine/Game/crash/zCrashEnv.h,
// docs/crash_gool.md): Crash scenery in an EvilEngine scene, as a list of ZDAT (zone) assets. Each zone draws the
// WGEO assets its own header lists, and its octree is solid. It's a custom asset type, so it's kept as an
// AssetType.Custom asset with the type code "CENV".
//
// Layout (the archive's endianness; big-endian on GameCube):
//   xBaseAsset (8), flags, zoneCount, zoneCount ZDAT asset IDs, links
public class AssetCENV : BaseAsset, IAssetAddSelected
{
    public const string TypeCode = "CENV";

    private const string categoryName = "Crash Environment";

    public override string AssetInfo => $"{TypeCode}: {ItemsString(Zones.Length, "zone")}";

    [Category(categoryName), Description("CENV_FLAG_* (zCrashEnv.h): how the zones start. Reset and SceneBegin " +
                                         "put them back this way.")]
    public FlagBitmask Flags { get; set; } = IntFlagsDescriptor(
        "Start Hidden",
        "Start Not Solid");

    [Category(categoryName), Editor(typeof(AssetPropertyCollectionEditor), typeof(UITypeEditor)), ValidReferenceRequired,
     Description("The ZDAT (zone) assets of the environment, in order: it starts at the first, then follows the " +
                 "players through each zone's neighbors. Every zone listed is solid.")]
    public AssetID[] Zones { get; set; }

    public AssetCENV(string assetName) : base(assetName, AssetType.Custom, BaseAssetType.Unknown_Other)
    {
        customAssetTypeCode = TypeCode;
        Zones = [];
    }

    public AssetCENV(Section_AHDR AHDR, EndianBinaryReader reader) : base(AHDR, reader)
    {
        Flags.FlagValueInt = reader.ReadUInt32();
        uint zoneCount = reader.ReadUInt32();
        long room = (reader.BaseStream.Length - reader.BaseStream.Position - _links.Length * Link.sizeOfStruct) / 4;
        if (zoneCount > room)
            zoneCount = (uint)System.Math.Max(room, 0);
        Zones = new AssetID[zoneCount];
        for (int i = 0; i < Zones.Length; i++)
            Zones[i] = reader.ReadUInt32();
    }

    public override void Serialize(EndianBinaryWriter writer)
    {
        base.Serialize(writer);
        writer.Write(Flags.FlagValueInt);
        writer.Write((uint)Zones.Length);
        foreach (var z in Zones)
            writer.Write(z);
        SerializeLinks(writer);
    }

    [Browsable(false)]
    public string GetItemsText => "zone list";

    public void AddItems(List<uint> newItems)
    {
        var zones = Zones.ToList();
        foreach (uint i in newItems)
            if (!zones.Contains(i))
                zones.Add(i);
        Zones = zones.ToArray();
    }

    public List<uint> GetItems() => Zones.Select(u => (uint)u).Where(i => i != 0).ToList();
}
