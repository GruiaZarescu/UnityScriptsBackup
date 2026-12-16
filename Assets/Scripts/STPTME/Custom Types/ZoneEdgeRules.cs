using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Zone edge fade rules for Forest Fill (bake time). A rule is keyed by a zone TYPE pair:
/// "Type" (any variant) or "Type/Variant", e.g. "Forest/Oak" | "Forest/Birch". Side B may be empty =
/// null = no zone across the edge (a forest fading into open land / a field transition).
///
/// Only stitched edges count (the other zone's border runs within <see cref="stitchTolerance"/> of
/// this zone's border), plus edges with no zone across when a null rule asks for it.
///
/// Shape (cross-fade): along an edge with half-width w, a zone's stand density follows
/// 1 - smoothstep((s + w) / 2w) where s is the signed distance to its border (negative inside), so it
/// is 1 at w inside, 0.5 on the line and 0 at w outside: the neighbour does the mirror image and the
/// two species interleave across a band 2w wide with the total density unchanged. Against nothing
/// the same ramp simply thins the forest out into open land.
/// </summary>
[CreateAssetMenu(fileName = "ZoneEdgeRules", menuName = "STPTME/Zone Edge Rules")]
public class ZoneEdgeRules : ScriptableObject
{
    [Serializable]
    public class Rule
    {
        public bool enabled = true;
        [Tooltip("\"Type\", \"Type/Variant\" (zone type name / zone variant, e.g. \"Forest/Oak\") or an exact zone NAME " +
                 "(e.g. \"Top Island Green Forest lake\"; a name beats a type).")]
        public string a = "Forest/";
        [Tooltip("Other side, same format. Empty = no zone across the edge (outer edge into open land).")]
        public string b = "";
        [Tooltip("> 0: half-width of the cross-fade band (m), from this far inside to this far outside the border.\n" +
                 "< 0: keep this margin (m) from the other zone: nothing closer, soft ramp over the next half margin.\n" +
                 "0: hard edge.\nAlso applies to zones EXCLUDED from a fill (their border fades / keeps out instead of a hard hole).")]
        public float halfWidth = 75f;
        [TextArea(1, 3)] public string notes = "";
    }

    [Tooltip("Stitched edges between two zones of the SAME type (e.g. two forests) that no rule matches use this " +
             "half-width (m). 0 = hard edge. Edges between different types or towards nothing need a rule.")]
    [Min(0f)] public float defaultSameTypeHalfWidth = 75f;
    [Tooltip("Half-width a new null rule (zone | nothing) starts with.")]
    [Min(0f)] public float defaultNullHalfWidth = 50f;
    [Tooltip("Another zone counts as stitched to this border where its own border runs within this distance (m).")]
    [Min(0.1f)] public float stitchTolerance = 3f;

    public List<Rule> rules = new List<Rule>();

    /// <summary>Texture edges (Forest Fill's 'Only on textures'): how a fill behaves where its texture meets
    /// another one. distance &gt; 0: fade INTO the other texture over that many metres (forest thinning out
    /// into snow); &lt; 0: keep that margin away from it (forest stopping short of a beach); 0 = sharp cut
    /// (the default for any pair without a rule, e.g. grass | rock).</summary>
    [Serializable]
    public class TextureRule
    {
        public bool enabled = true;
        [Tooltip("The fill's own texture (one of its ticked 'Only on textures'). Empty = any of them.")]
        public TerrainLayer from;
        [Tooltip("The other texture (not ticked in the fill).")]
        public TerrainLayer to;
        [Tooltip("Only for fills of these zones: \"Type\", \"Type/Variant\" or an exact zone name, several separated by commas " +
                 "(e.g. \"Forest/Fir\" or \"Forest/Fir, Forest/Dark\"). Empty = every fill.")]
        public string appliesTo = "";
        [Tooltip("> 0: fade INTO 'to' over this many metres (density 100% on the border -> 0%).\n" +
                 "< 0: keep this margin (m) away from 'to' (no trees closer, soft ramp over the next half margin).\n" +
                 "0: sharp (same as no rule).")]
        public float distance;
        [TextArea(1, 3)] public string notes = "";

        /// <summary>Does this rule apply to a fill of the zone with this key ("Type/Variant") and name?</summary>
        public bool AppliesTo(string zoneKey, string zoneName) => AppliesScore(zoneKey, zoneName) >= 0;

        /// <summary>-1 = doesn't apply; otherwise how specific the match is: 0 empty (every fill), 1 "Type",
        /// 2 "Type/Variant", 3 exact zone name. For the same from/to pair the most specific rule wins.</summary>
        public int AppliesScore(string zoneKey, string zoneName)
        {
            if (string.IsNullOrWhiteSpace(appliesTo)) return 0;
            int best = -1;
            foreach (var part in appliesTo.Split(','))
            {
                string pt = part.Trim();
                if (pt.Length == 0 || !MatchesZone(pt, zoneKey, zoneName)) continue;
                best = Math.Max(best, SpecificityFor(pt, zoneName));
            }
            return best;
        }
    }

    [Tooltip("A cell counts as the 'to' texture where that layer weighs at least this much.")]
    [Range(0.05f, 1f)] public float textureDominance = 0.5f;
    public List<TextureRule> textureRules = new List<TextureRule>();

    public static string Key(string typeName, string variant)
        => string.IsNullOrEmpty(variant) ? (typeName ?? "") : $"{typeName}/{variant}";

    /// <summary>Pattern matches the zone by exact name, or by type key (see Matches).</summary>
    public static bool MatchesZone(string pattern, string key, string name)
        => (!string.IsNullOrEmpty(pattern) && !string.IsNullOrEmpty(name) && string.Equals(pattern.Trim(), name, StringComparison.OrdinalIgnoreCase))
           || Matches(pattern, key);

    private static int SpecificityFor(string pattern, string name)
        => !string.IsNullOrEmpty(pattern) && !string.IsNullOrEmpty(name) && string.Equals(pattern.Trim(), name, StringComparison.OrdinalIgnoreCase) ? 3 : Specificity(pattern);

    public static bool Matches(string pattern, string key)
    {
        if (string.IsNullOrEmpty(pattern)) return string.IsNullOrEmpty(key);
        if (string.IsNullOrEmpty(key)) return false;
        pattern = pattern.Trim();
        if (pattern.EndsWith("/")) pattern = pattern.Substring(0, pattern.Length - 1);
        if (string.Equals(pattern, key, StringComparison.OrdinalIgnoreCase)) return true;
        // "Forest" matches "Forest/Oak"
        return pattern.IndexOf('/') < 0 && key.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static int Specificity(string pattern) => string.IsNullOrEmpty(pattern) ? 0 : (pattern.IndexOf('/') >= 0 && !pattern.EndsWith("/") ? 2 : 1);

    /// <summary>Half-width (m) for the edge between zone keys <paramref name="self"/> and
    /// <paramref name="other"/> (null/empty = nothing across). 0 = hard edge. The most specific matching
    /// rule wins (either order); otherwise same-type stitched pairs get the default.</summary>
    public float HalfWidth(string self, string other, out string ruleLabel)
        => HalfWidth(self, null, other, null, true, out ruleLabel);

    /// <summary>As above, with zone names (rules may name a zone exactly). allowDefault = false: only
    /// explicit rules (used for excluded zones, which stay hard holes without one).</summary>
    public float HalfWidth(string self, string selfName, string other, string otherName, bool allowDefault, out string ruleLabel)
    {
        Rule best = null; int bestScore = -1;
        bool otherNull = string.IsNullOrEmpty(other) && string.IsNullOrEmpty(otherName);
        foreach (var r in rules)
        {
            if (r == null || !r.enabled) continue;
            int score = -1;
            if (MatchesZone(r.a, self, selfName) && (otherNull ? string.IsNullOrEmpty(r.b) : MatchesZone(r.b, other, otherName)))
                score = SpecificityFor(r.a, selfName) + (otherNull ? 0 : SpecificityFor(r.b, otherName));
            else if (!otherNull && MatchesZone(r.b, self, selfName) && MatchesZone(r.a, other, otherName))
                score = SpecificityFor(r.b, selfName) + SpecificityFor(r.a, otherName);
            if (score > bestScore) { bestScore = score; best = r; }
        }
        if (best != null) { ruleLabel = $"{best.a} | {(string.IsNullOrEmpty(best.b) ? "nothing" : best.b)}"; return best.halfWidth; }
        if (allowDefault && !string.IsNullOrEmpty(other) && !string.IsNullOrEmpty(self))
        {
            string ta = self.Split('/')[0], tb = other.Split('/')[0];
            if (string.Equals(ta, tb, StringComparison.OrdinalIgnoreCase) && defaultSameTypeHalfWidth > 0f)
            { ruleLabel = $"default ({ta} | {tb})"; return defaultSameTypeHalfWidth; }
        }
        ruleLabel = null;
        return 0f;
    }

    /// <summary>Density weight of a zone at signed distance s (m, negative inside its own side) from an edge
    /// with rule value w: w &gt; 0 cross-fade, w &lt; 0 keep |w| away (soft ramp over the next |w|/2), 0 hard.</summary>
    public static float Fade(float s, float w)
    {
        if (w < 0f)
        {
            float m = -w, d = -s;   // distance back into the own side
            if (d < m) return 0f;
            if (d < 1.5f * m) { float k = (d - m) / (0.5f * m); return k * k * (3f - 2f * k); }
            return 1f;
        }
        if (w == 0f) return s <= 0f ? 1f : 0f;
        float t = Mathf.Clamp01((s + w) / (2f * w));
        return 1f - t * t * (3f - 2f * t);
    }
}
