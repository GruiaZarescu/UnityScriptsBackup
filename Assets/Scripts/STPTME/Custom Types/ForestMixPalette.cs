using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace CustomTypes
{
    /// <summary>
    /// Forest mixes: a palette of named species mixes ("Fir" = 90% fir / 10% dark fir, "Jungle" = 8
    /// species...). A blotch whose packedMeta has the mix flag points at one of these instead of a
    /// prototype; every instance it expands into picks its species from the mix (MixPick), so a mixed
    /// forest costs exactly as many blotches as a uniform one.
    ///
    /// Species per instance (identical on CPU and GPU, integer only so both always agree):
    ///   hb = MixBlotchHash(seed16, packedPos)                     one hash per blotch
    ///   patch blotch (hb &amp; 0xFFFF &lt; patchiness·65536): u = hb >> 16 for every instance (one species,
    ///                                                           a grove)
    ///   otherwise: u = ((hb >> 16) + inst · 40503) &amp; 0xFFFF    golden-ratio sequence (40503/65536 ≈ 0.618):
    ///                                                           proportions almost exact even in small
    ///                                                           blotches, positions stay random
    ///   species = first member whose cumulative weight bound > u (the last member otherwise).
    /// Mirrored by ImpostorSolver.compute (MixPick). Change both together.
    ///
    /// Members of one mix must agree on everything decided per blotch rather than per instance:
    /// GPU-drawable (shouldInstance + valid meshes), chunk-LOD mode (not distance LOD), instanceAlways,
    /// prefab-bubble status, conflict category. Validate() reports violations.
    /// </summary>
    [CreateAssetMenu(fileName = "ForestMixPalette", menuName = "STPTME/Forest Mix Palette")]
    public class ForestMixPalette : ScriptableObject
    {
        [Serializable]
        public struct Member
        {
            [Tooltip("Index in the MapObjectPrototypeRegistry.")]
            public int prototypeIndex;
            [Min(0f)] public float weight;
            [Tooltip("Size override for this member, multiplied on top of the prototype's size variation and the " +
                     "stand's authored scale. 0 = 1. The same prototype may appear several times with different " +
                     "sizes (e.g. a normal and a crawl-through hollow log), each with its own weight.")]
            [Min(0f)] public float heightScale;
            [Tooltip("Width (x/z) size override for this member. 0 = 1.")]
            [Min(0f)] public float widthScale;
            public float HeightScale => heightScale > 0f ? heightScale : 1f;
            public float WidthScale => widthScale > 0f ? widthScale : 1f;
        }

        [Serializable]
        public class Mix
        {
            public string name = "New mix";
            [Tooltip("Share of blotches that take ONE species for the whole blotch (picked with the mix " +
                     "weights) instead of a species per tree. 0 = smooth blend, higher = groves / patches.")]
            [Range(0f, 1f)] public float patchiness = 0f;
            public List<Member> members = new List<Member>();
        }

        public const int MaxMembers = 64;
        public const uint GoldenStep = 40503u;   // 0.6180339887 · 65536

        public List<Mix> mixes = new List<Mix>();

        // ── compiled tables (runtime, rebuilt when the asset changes) ──
        [NonSerialized] private uint[] _headers;   // 4 uints per mix: offset, count, patchQ, 0
        [NonSerialized] private uint[] _entries;   // proto (low 16) | cumulative bound (high 16)
        [NonSerialized] private float[] _scales;   // 2 per entry: member height, width scale
        [NonSerialized] private bool _dirty = true;

        private void OnValidate() { _dirty = true; }
        private void OnEnable() { _dirty = true; }
        public void MarkDirty() { _dirty = true; }

        public int MixCount => mixes?.Count ?? 0;

        public int FindMix(string mixName)
        {
            if (mixes == null) return -1;
            for (int i = 0; i < mixes.Count; i++) if (mixes[i] != null && mixes[i].name == mixName) return i;
            return -1;
        }

        public string MixName(int i) => (mixes != null && i >= 0 && i < mixes.Count && mixes[i] != null) ? mixes[i].name : $"(missing mix {i})";

        /// <summary>Header uints (4 per mix) and entry uints, as uploaded to the GPU.</summary>
        public void GetTables(out uint[] headers, out uint[] entries)
        {
            EnsureCompiled();
            headers = _headers; entries = _entries;
        }

        /// <summary>Per entry (same order as GetTables' entries): member height, width scale.</summary>
        public float[] GetEntryScales()
        {
            EnsureCompiled();
            return _scales;
        }

        private void EnsureCompiled()
        {
            if (!_dirty && _headers != null) return;
            int n = Mathf.Max(1, MixCount);
            var headers = new uint[n * 4];
            var entries = new List<uint>();
            var scales = new List<float>();
            for (int m = 0; m < MixCount; m++)
            {
                var mix = mixes[m];
                uint off = (uint)entries.Count;
                double total = 0;
                if (mix?.members != null)
                    foreach (var mb in mix.members) if (mb.weight > 0f && mb.prototypeIndex >= 0) total += mb.weight;
                uint count = 0;
                if (total > 0)
                {
                    double acc = 0;
                    foreach (var mb in mix.members)
                    {
                        if (mb.weight <= 0f || mb.prototypeIndex < 0 || mb.prototypeIndex > 0xFFFF) continue;
                        if (count >= MaxMembers) break;
                        acc += mb.weight;
                        uint bound = (uint)Math.Min(65535.0, Math.Round(acc / total * 65536.0));
                        entries.Add(((uint)mb.prototypeIndex & 0xFFFFu) | (bound << 16));
                        scales.Add(mb.HeightScale); scales.Add(mb.WidthScale);
                        count++;
                    }
                }
                headers[m * 4 + 0] = off;
                headers[m * 4 + 1] = count;
                headers[m * 4 + 2] = (uint)Mathf.Clamp(Mathf.RoundToInt((mix?.patchiness ?? 0f) * 65536f), 0, 65536);
                headers[m * 4 + 3] = 0u;
            }
            if (entries.Count == 0) { entries.Add(0u); scales.Add(1f); scales.Add(1f); }
            _headers = headers;
            _entries = entries.ToArray();
            _scales = scales.ToArray();
            _dirty = false;
        }

        // ── the pick (mirrors ImpostorSolver.compute) ──

        public static uint MixBlotchHash(uint seed16, uint packedPos)
            => BlotchHash.PCGHash((seed16 & 0xFFFFu) ^ BlotchHash.PCGHash(packedPos ^ 0x9E3779B9u));

        /// <summary>Prototype instance <paramref name="inst"/> of a blotch using this mix gets, or -1 if the
        /// mix doesn't exist or has no members.</summary>
        public int Pick(int mixIndex, uint blotchHash, uint inst)
        {
            int e = PickEntry(mixIndex, blotchHash, inst);
            return e < 0 ? -1 : (int)(_entries[e] & 0xFFFFu);
        }

        /// <summary>Member size (height, width) of entry <paramref name="entry"/> (from PickEntry); (1,1) if none.</summary>
        public Vector2 EntryScale(int entry)
        {
            EnsureCompiled();
            return entry < 0 || entry * 2 + 1 >= _scales.Length ? Vector2.one : new Vector2(_scales[entry * 2], _scales[entry * 2 + 1]);
        }

        /// <summary>Entry index (into the compiled table) instance <paramref name="inst"/> picks, or -1.</summary>
        public int PickEntry(int mixIndex, uint blotchHash, uint inst)
        {
            EnsureCompiled();
            if (mixIndex < 0 || mixIndex >= MixCount) return -1;
            uint off = _headers[mixIndex * 4], cnt = _headers[mixIndex * 4 + 1], patchQ = _headers[mixIndex * 4 + 2];
            if (cnt == 0) return -1;
            uint u = (blotchHash & 0xFFFFu) < patchQ ? (blotchHash >> 16)
                                                     : (((blotchHash >> 16) + inst * GoldenStep) & 0xFFFFu);
            for (uint i = 0; i < cnt; i++)
            {
                uint e = _entries[off + i];
                if (u < (e >> 16) || i == cnt - 1) return (int)(off + i);
            }
            return -1;
        }

        /// <summary>First member: decides everything a mix blotch does per blotch (members must agree).</summary>
        public int Representative(int mixIndex)
        {
            EnsureCompiled();
            if (mixIndex < 0 || mixIndex >= MixCount || _headers[mixIndex * 4 + 1] == 0) return -1;
            return (int)(_entries[_headers[mixIndex * 4]] & 0xFFFFu);
        }

        // ── validation ──

        /// <summary>Problems with one mix against the registry, or null when it's fine.</summary>
        public string Validate(int mixIndex, MapObjectPrototypeRegistry registry)
        {
            if (mixIndex < 0 || mixIndex >= MixCount || mixes[mixIndex] == null) return "Mix does not exist.";
            var mix = mixes[mixIndex];
            var sb = new StringBuilder();
            MapObjectPrototypeRegistry.MapObjectPrototypeEntry first = null;
            int firstIdx = -1, live = 0;
            foreach (var mb in mix.members)
            {
                if (mb.weight <= 0f) continue;
                live++;
                var e = registry != null ? registry.GetEntry(mb.prototypeIndex) : null;
                if (e == null) { sb.AppendLine($"Member {mb.prototypeIndex} has no registry entry."); continue; }
                if (!e.shouldInstance || !e.IsValid) sb.AppendLine($"'{e.name}' is not GPU-instanced (shouldInstance off or no LOD meshes).");
                if (first == null) { first = e; firstIdx = mb.prototypeIndex; continue; }
                // A mix blotch runs on ONE path: the distance path (useDistanceLOD: ground cover) or the chunk path
                // (chunk rings or per-instance distance LOD, which may be mixed freely).
                if (e.useDistanceLOD != first.useDistanceLOD)
                    sb.AppendLine($"'{e.name}' {(e.useDistanceLOD ? "is" : "is not")} on the distance path (useDistanceLOD) but '{first.name}' {(first.useDistanceLOD ? "is" : "is not")}: one mix can't span both paths.");
                if (e.instanceAlways != first.instanceAlways) sb.AppendLine($"'{e.name}' instanceAlways differs from '{first.name}'.");
                if (e.UsesPrefabBubble != first.UsesPrefabBubble) sb.AppendLine($"'{e.name}' prefab-bubble status differs from '{first.name}' (one has a prefab, the other not).");
                if (e.conflictCategory != first.conflictCategory) sb.AppendLine($"'{e.name}' conflict category differs from '{first.name}'.");
            }
            if (live == 0) sb.AppendLine("No members with weight > 0.");
            if (live > MaxMembers) sb.AppendLine($"More than {MaxMembers} members; the rest are ignored.");
            return sb.Length == 0 ? null : sb.ToString().TrimEnd();
        }

        /// <summary>Normalised share of each member (prototype → fraction), for reports.</summary>
        public Dictionary<int, float> Shares(int mixIndex)
        {
            var d = new Dictionary<int, float>();
            if (mixIndex < 0 || mixIndex >= MixCount || mixes[mixIndex] == null) return d;
            float total = 0f;
            foreach (var mb in mixes[mixIndex].members) if (mb.weight > 0f) total += mb.weight;
            if (total <= 0f) return d;
            foreach (var mb in mixes[mixIndex].members)
                if (mb.weight > 0f) { d.TryGetValue(mb.prototypeIndex, out float v); d[mb.prototypeIndex] = v + mb.weight / total; }
            return d;
        }
    }

    /// <summary>Resolves the prototype of blotch instances on the CPU (prefab bubble, pool planning,
    /// validation). Plain blotches return their prototype; mix blotches go through the registry's palette.</summary>
    public static class ForestMixResolve
    {
        /// <summary>Prototype that instance <paramref name="inst"/> of this blotch renders as (-1 = none).</summary>
        public static int ResolvePrototype(this MapObjectPrototypeRegistry registry, in BlotchData b, uint inst)
        {
            if (!b.IsMix) return b.PrototypeIndex;
            var pal = registry != null ? registry.forestMixPalette : null;
            if (pal == null) return -1;
            return pal.Pick(b.MixIndex, ForestMixPalette.MixBlotchHash(b.seedAndDensity, b.packedPos), inst);
        }

        /// <summary>Prototype of instance <paramref name="inst"/> plus its mix member's size override
        /// (height, width; (1,1) for plain blotches). Multiply into the instance's size like the GPU does.</summary>
        public static int ResolvePrototype(this MapObjectPrototypeRegistry registry, in BlotchData b, uint inst, out Vector2 memberScale)
        {
            memberScale = Vector2.one;
            if (!b.IsMix) return b.PrototypeIndex;
            var pal = registry != null ? registry.forestMixPalette : null;
            if (pal == null) return -1;
            int e = pal.PickEntry(b.MixIndex, ForestMixPalette.MixBlotchHash(b.seedAndDensity, b.packedPos), inst);
            if (e < 0) return -1;
            memberScale = pal.EntryScale(e);
            return pal.Pick(b.MixIndex, ForestMixPalette.MixBlotchHash(b.seedAndDensity, b.packedPos), inst);
        }

        /// <summary>Prototype that decides per-blotch behaviour (bubble, instanceAlways, LOD mode):
        /// the blotch's own prototype, or a mix's first member.</summary>
        public static int RepresentativePrototype(this MapObjectPrototypeRegistry registry, in BlotchData b)
        {
            if (!b.IsMix) return b.PrototypeIndex;
            var pal = registry != null ? registry.forestMixPalette : null;
            return pal != null ? pal.Representative(b.MixIndex) : -1;
        }
    }
}
