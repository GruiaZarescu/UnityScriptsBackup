#if UNITY_EDITOR
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// The Forest and grass authoring guide (Step 3 / 4) as data, for scripted runs (MCP) through
/// ForestFillWindow.AutoRun. Per forest variant: objects / ground cover carriers, mixes, densities and
/// "Only on" textures; every fill also gets the forest carpet (Grass5, Carpet – Forest).
///
/// Safe order when neighbours share carriers: Wipe(...) every zone first (Clear ALL + each fill's own
/// carrier in its edge strips), then Fill(...) them all without clearing.
/// </summary>
public static class ForestAutoAuthoring
{
    public struct Kind
    {
        public int objProto, groundProto; public string objMix, groundMix; public float objDensity, groundDensity; public string[] textures;
        /// <summary>Own carpet: carpetProto 0 = the shared forest carpet (Grass5, Carpet - Forest), -1 = no carpet.</summary>
        public int carpetProto; public string carpetMix; public float carpetDensity;
    }

    static (int proto, string mix, float density) CarpetOf(Kind k) =>
        k.carpetProto == 0 ? (CarpetProto, CarpetMix, CarpetDensity) : (k.carpetProto, k.carpetMix, k.carpetDensity);

    public const string GrassNormal = "230d99471a8ceec4e91c4455a1f70044";
    public const string GrassSwamp = "f5ab8ba8091ca5640a57ece2058a1a51";
    public const string Snow = "59b98ca43f27d8c4a89d4058d2a962e5";
    public const string GrassDry = "0cbb01b61ed524a48a119d81aa262fed";
    public const string Sand = "1f75228414d5254428e95e86edd17bb3";   // dirt_lighted_up = desert sand
    public const int CarpetProto = 98;                // Grass5_rework
    public const string CarpetMix = "Carpet - Forest";
    public static float CarpetDensity = 9.06f;        // D / 2, D ≈ 18.1 (old Grass003 carpet, Top Island Oak probe)

    public static readonly Dictionary<string, Kind> Kinds = new Dictionary<string, Kind>
    {
        { "Blue",          new Kind { objProto = 37,  objMix = "Blue Spruce - Objects",  objDensity = 0.09f,  groundProto = 89,  groundMix = "Blue Spruce - Ground cover",  groundDensity = 0.068f, textures = new[] { GrassNormal, Snow } } },
        { "Dark",          new Kind { objProto = 1,   objMix = "Dark - Objects",         objDensity = 0.047f, groundProto = 135, groundMix = "Dark - Ground cover",         groundDensity = 0.07f,  textures = new[] { GrassNormal } } },
        { "Fir",           new Kind { objProto = 0,   objMix = "Fir - Objects",          objDensity = 0.080f, groundProto = 88,  groundMix = "Fir - Ground cover",          groundDensity = 0.07f,  textures = new[] { GrassNormal } } },
        { "Oak",           new Kind { objProto = 2,   objMix = "Oak - Objects",          objDensity = 0.030f, groundProto = 64,  groundMix = "Oak - Ground cover",          groundDensity = 0.07f,  textures = new[] { GrassNormal } } },
        { "Light",         new Kind { objProto = 41,  objMix = "Light - Objects",        objDensity = 0.080f, groundProto = 65,  groundMix = "Light - Ground cover",        groundDensity = 0.07f,  textures = new[] { GrassNormal } } },
        { "Jungle",        new Kind { objProto = 4,   objMix = "Jungle - Objects",       objDensity = 0.067f, groundProto = 61,  groundMix = "Jungle - Ground cover",       groundDensity = 0.09f,  textures = new[] { GrassNormal } } },
        { "Swamp Jungle",  new Kind { objProto = 31,  objMix = "Swamp Jungle - Objects", objDensity = 0.054f, groundProto = 62,  groundMix = "Swamp Jungle - Ground cover", groundDensity = 0.09f,  textures = new[] { GrassNormal, GrassSwamp } } },
        { "Beach Jungle",  new Kind { objProto = 7,   objMix = "Beach Jungle - Objects", objDensity = 0.050f, groundProto = 96,  groundMix = "Beach Jungle - Ground cover", groundDensity = 0.07f,  textures = new[] { GrassNormal } } },
        { "Cherry",        new Kind { objProto = 34,  objMix = "Cherry - Objects",       objDensity = 0.032f, groundProto = 67,  groundMix = "Cherry - Ground cover",       groundDensity = 0.06f,  textures = new[] { GrassNormal } } },
        { "Oak And Cherry",new Kind { objProto = 35,  objMix = "Oak Cherry - Objects",   objDensity = 0.031f, groundProto = 63,  groundMix = "Oak Cherry - Ground cover",   groundDensity = 0.06f,  textures = new[] { GrassNormal } } },
        // Savanna (user Dec 17: 70% of the first fill, barren look): own carpet (plains mix, more tall grass, forest density) on carrier 145 = Plants_Grass_Dry_01b.001
        { "Savanna",       new Kind { objProto = 5,   objMix = "Savanna - Objects",      objDensity = 0.007f, groundProto = 144, groundMix = "Savanna - Ground cover",      groundDensity = 0.07f,  textures = new[] { GrassNormal, GrassDry },
                                      carpetProto = 145, carpetMix = "Carpet - Savanna", carpetDensity = 6.34f } },
        // Desert (Biome zone, variant "Desert"): sand only, no carpet. User Dec 17: barren, not alive - objects 0.002 -> 0.0007 -> 0.00035, ground 0.02 -> 0.01. Carriers 137 = Plants_Cactus_01b, 146 = Plants_Grass_Dry_01b
        { "Desert",        new Kind { objProto = 137, objMix = "Desert - Objects",       objDensity = 0.00035f, groundProto = 146, groundMix = "Desert - Ground cover",       groundDensity = 0.01f,  textures = new[] { Sand },
                                      carpetProto = -1 } },
    };

    /// <summary>Forest and Biome zones with a known variant, optionally only names starting with a prefix.</summary>
    public static List<ZoneDatabase.Zone> Targets(string prefix = null)
    {
        var db = ZoneOverlay.Database; var res = new List<ZoneDatabase.Zone>();
        foreach (var z in db.zones)
        {
            var t = db.TypeOf(z);
            if (t == null || (t.name != "Forest" && t.name != "Biome") || z.points.Count < 3 || !Kinds.ContainsKey(z.variant ?? "")) continue;
            if (!string.IsNullOrEmpty(prefix) && !z.name.StartsWith(prefix)) continue;
            res.Add(z);
        }
        return res;
    }

    /// <summary>Cities the forests grow into instead of stopping at: Porktown (a city overgrown with jungle) and
    /// Alfheim (Djurgården's forest, Nordland Blue Forest 1, sits inside it).</summary>
    public static readonly HashSet<string> OvergrownCities = new HashSet<string> { "Porktown", "Alfheim" };

    /// <summary>Hard holes for every forest fill: rivers, roads, cities (except the overgrown ones), lakes, farms.
    /// Jungle and beach also leave the swamp corridors to their own fill (soft holes through the
    /// Forest | Forest/Swamp Jungle rule).</summary>
    public static string[] Excludes(ZoneDatabase.Zone z)
    {
        var db = ZoneOverlay.Database; var ex = new List<string>();
        bool skipSwamps = z.variant == "Jungle" || z.variant == "Beach Jungle";
        foreach (var o in db.zones)
        {
            if (o == z) continue;
            var t = db.TypeOf(o); if (t == null) continue;
            if (t.name == "City" && OvergrownCities.Contains(o.name) && z.variant != "Savanna" && z.variant != "Desert") continue;
            if (t.name == "River" || t.name == "Road" || t.name == "City" || t.name == "Lake" || t.name == "Farm") ex.Add(o.name);
            else if (skipSwamps && t.name == "Forest" && o.variant == "Swamp Jungle") ex.Add(o.name);
        }
        return ex.ToArray();
    }

    private static string Tail(string r)
    {
        int k = r.LastIndexOf("Filled:");
        return k < 0 ? r.Replace("\n", " · ") : r.Substring(k).Split('.')[0];
    }

    /// <summary>Clear ALL inside each zone, plus its objects / ground / carpet carriers in its fill region (edge strips).</summary>
    public static string Wipe(string prefix = null)
    {
        var sb = new StringBuilder();
        foreach (var z in Targets(prefix))
        {
            var k = Kinds[z.variant]; var ex = Excludes(z);
            string a = Tail(ForestFillWindow.AutoRun(z.name, k.objProto, k.objMix, k.objDensity, k.textures, ex, true, true, true, false, 6f));
            string b = Tail(ForestFillWindow.AutoRun(z.name, k.groundProto, k.groundMix, k.groundDensity, k.textures, ex, false, true, true, false, 6f));
            var cp = CarpetOf(k);
            string c = k.carpetProto < 0 ? "no carpet" : Tail(ForestFillWindow.AutoRun(z.name, cp.proto, cp.mix, cp.density, k.textures, ex, false, true, true, false, 6f));
            sb.AppendLine($"wipe {z.name}: {Cleared(a)} / {Cleared(b)} / {Cleared(c)}");
        }
        return sb.ToString();
    }

    private static string Cleared(string tail)
    {
        int i = tail.IndexOf("cleared ");
        return i < 0 ? "0" : tail.Substring(i + 8).Split(' ')[0];
    }

    /// <summary>One zone's fills (which: "objects", "ground", "carpet" or "all"), without clearing.</summary>
    public static string Fill(string zoneName, string which = "all")
    {
        var db = ZoneOverlay.Database;
        var z = db.zones.Find(q => q.name == zoneName);
        if (z == null || !Kinds.ContainsKey(z.variant ?? "")) return $"{zoneName}: not a fillable forest zone";
        var k = Kinds[z.variant]; var ex = Excludes(z); var sb = new StringBuilder(zoneName + ": ");
        if (which == "all" || which == "objects") sb.Append("objects " + Tail(ForestFillWindow.AutoRun(z.name, k.objProto, k.objMix, k.objDensity, k.textures, ex, false, false, false, false)) + " | ");
        if (which == "all" || which == "ground") sb.Append("ground " + Tail(ForestFillWindow.AutoRun(z.name, k.groundProto, k.groundMix, k.groundDensity, k.textures, ex, false, false, false, false)) + " | ");
        var cp = CarpetOf(k);
        if ((which == "all" || which == "carpet") && k.carpetProto >= 0) sb.Append("carpet " + Tail(ForestFillWindow.AutoRun(z.name, cp.proto, cp.mix, cp.density, k.textures, ex, false, false, false, false)));
        return sb.ToString();
    }

    // ─────────────────────────── plains carpet (Step 6) ───────────────────────────

    public const int PlainsProto = 9;                 // Gras_03_BlotchType_0 = registry Grass003
    public const string PlainsMix = "Carpet - Plains";
    public static float PlainsDensity = 18.1f;        // D: the old Grass003 carpet (Top Island Oak probe)
    public static float PlainsCell = 6f;              // big regions: 6–8 m mask cells (30 M cell limit)

    /// <summary>Region zones for the plains carpet: every State except one lying inside another (filled by it).</summary>
    public static List<ZoneDatabase.Zone> PlainsRegions()
    {
        var db = ZoneOverlay.Database; var res = new List<ZoneDatabase.Zone>();
        var states = db.zones.FindAll(z => db.TypeOf(z) != null && db.TypeOf(z).name == "State" && z.points.Count >= 3);
        foreach (var s in states)
        {
            bool nested = false;
            foreach (var o in states)
            {
                if (o == s) continue;
                bool all = true;
                foreach (var p in s.points) if (!ZoneDatabase.Contains(o, p)) { all = false; break; }
                if (all) { nested = true; break; }
            }
            if (!nested) res.Add(s);
        }
        return res;
    }

    /// <summary>Plains carpet holes: every forest zone (cross-fade via State | Forest), farms, cities, lakes, roads, rivers.</summary>
    public static string[] PlainsExcludes(ZoneDatabase.Zone region)
    {
        var db = ZoneOverlay.Database; var ex = new List<string>();
        foreach (var o in db.zones)
        {
            if (o == region) continue;
            var t = db.TypeOf(o); if (t == null) continue;
            if (t.name == "Forest" || t.name == "Biome" || t.name == "Farm" || t.name == "City" || t.name == "Lake" || t.name == "Road" || t.name == "River") ex.Add(o.name);
        }
        return ex.ToArray();
    }

    /// <summary>wipe = clear the plains carrier in the region's fill area (old Grass003 carpet included), no stands.</summary>
    public static string Plains(ZoneDatabase.Zone region, bool wipe)
    {
        string r = ForestFillWindow.AutoRun(region.name, PlainsProto, PlainsMix, PlainsDensity, new[] { GrassNormal }, PlainsExcludes(region),
                                            false, wipe, wipe, false, PlainsCell, region);
        var head = r.Split('\n');
        return region.name + ": " + (head.Length > 1 ? head[1] + " · " : "") + Tail(r);
    }

    /// <summary>Exact duplicate trees (same prototype, same position) per prototype on the whole planet.</summary>
    public static string Duplicates(bool remove)
    {
        var atlas = ZoneOverlay.Atlas(); var dup = new Dictionary<int, int>(); int removed = 0;
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            foreach (var t in atlas.faces[f].terrains)
            {
                var td = t.terrainData; var arr = td.treeInstances; var seen = new HashSet<(int, int, int)>(); var keep = new List<TreeInstance>(arr.Length);
                foreach (var tr in arr)
                {
                    var key = (tr.prototypeIndex, Mathf.RoundToInt(tr.position.x * 1e6f), Mathf.RoundToInt(tr.position.z * 1e6f));
                    if (!seen.Add(key)) { dup.TryGetValue(tr.prototypeIndex, out int n); dup[tr.prototypeIndex] = n + 1; if (remove) continue; }
                    keep.Add(tr);
                }
                if (remove && keep.Count != arr.Length) { td.SetTreeInstances(keep.ToArray(), true); EditorUtility.SetDirty(td); removed += arr.Length - keep.Count; }
            }
        }
        var sb = new StringBuilder(remove ? $"removed {removed} · " : "");
        foreach (var kv in dup) sb.Append($"{kv.Key}:{kv.Value} ");
        return sb.Length == 0 ? "no duplicates" : sb.ToString();
    }
}
#endif
