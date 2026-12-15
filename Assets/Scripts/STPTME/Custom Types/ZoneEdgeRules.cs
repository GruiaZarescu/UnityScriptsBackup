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
        [Tooltip("\"Type\" or \"Type/Variant\" (zone type name / zone variant), e.g. \"Forest/Oak\".")]
        public string a = "Forest/";
        [Tooltip("Other side, same format. Empty = no zone across the edge (outer edge into open land).")]
        public string b = "";
        [Tooltip("Half-width of the band (m): the fade runs from this far inside to this far outside the border.")]
        [Min(0f)] public float halfWidth = 75f;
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

    public static string Key(string typeName, string variant)
        => string.IsNullOrEmpty(variant) ? (typeName ?? "") : $"{typeName}/{variant}";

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
    {
        Rule best = null; int bestScore = -1;
        foreach (var r in rules)
        {
            if (r == null || !r.enabled) continue;
            int score = -1;
            if (Matches(r.a, self) && Matches(r.b, other)) score = Specificity(r.a) + Specificity(r.b);
            else if (!string.IsNullOrEmpty(other) && Matches(r.b, self) && Matches(r.a, other)) score = Specificity(r.a) + Specificity(r.b);
            if (score > bestScore) { bestScore = score; best = r; }
        }
        if (best != null) { ruleLabel = $"{best.a} | {(string.IsNullOrEmpty(best.b) ? "nothing" : best.b)}"; return best.halfWidth; }
        if (!string.IsNullOrEmpty(other) && !string.IsNullOrEmpty(self))
        {
            string ta = self.Split('/')[0], tb = other.Split('/')[0];
            if (string.Equals(ta, tb, StringComparison.OrdinalIgnoreCase) && defaultSameTypeHalfWidth > 0f)
            { ruleLabel = $"default ({ta} | {tb})"; return defaultSameTypeHalfWidth; }
        }
        ruleLabel = null;
        return 0f;
    }

    /// <summary>Density weight of a zone at signed distance s (m, negative inside) from an edge of half-width w.</summary>
    public static float Fade(float s, float w)
    {
        if (w <= 0f) return s <= 0f ? 1f : 0f;
        float t = Mathf.Clamp01((s + w) / (2f * w));
        return 1f - t * t * (3f - 2f * t);
    }
}
