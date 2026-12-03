#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Editor-side map between the flat authoring scene (6 face containers laid out as a cross, each a
/// square grid of Unity terrains) and the planet sphere. Same math as the bake:
///
///   flat world (x, z) in container f
///     → container-normalized (wx, wz) ∈ [0,1]²
///     → face plane (u, v) via the face's rotation/mirror (read from MeshSaver)
///     → plane factor (2u-1, 2v-1) → cube point (CubeProjection warp) → sphere direction.
///
/// Every authoring tool that has to work "across the cross" (seam labels, seam sync, the
/// cross-edge stamp, the planet preview) goes through this one class, so they can never disagree
/// with each other or with the bake.
/// </summary>
public class CubeSphereAtlas
{
    public struct Face
    {
        public bool valid;
        public FaceId id;
        public Transform container;
        public FaceContainerOrientation orientation;
        public float minX, minZ, span, baseY, tileSize;
        public int gridN;
        public Terrain[] terrains;
        public Vector3 localUp, axisA, axisB;
    }

    public readonly Face[] faces = new Face[6];
    public Vector3 sphereCenter;
    public float sphereRadius;
    public bool equiAngular;

    public bool AnyValid
    {
        get { for (int i = 0; i < 6; i++) if (faces[i].valid) return true; return false; }
    }

    /// <summary>Builds the atlas from the 6 face containers (index = FaceId) and the MeshSaver
    /// whose orientation settings the bake uses (null = FaceContainerOrientations defaults).</summary>
    public static CubeSphereAtlas Build(Transform[] containers, MeshSaver meshSaver)
    {
        var atlas = new CubeSphereAtlas();
        var settings = TerrainManagementSettings.Instance;
        CubeProjection.Refresh();
        atlas.equiAngular = CubeProjection.IsEquiAngular;
        atlas.sphereCenter = settings != null ? settings.sphereCenter : Vector3.zero;
        atlas.sphereRadius = settings != null ? settings.sphereRadius : 7162f;

        for (int f = 0; f < 6; f++)
        {
            var face = new Face { id = (FaceId)f };
            FaceIdUtility.GetFaceAxes(face.id, out face.localUp, out face.axisA, out face.axisB);

            Transform c = containers != null && f < containers.Length ? containers[f] : null;
            if (c != null)
            {
                var list = new List<Terrain>();
                foreach (var t in c.GetComponentsInChildren<Terrain>())
                    if (t != null && t.terrainData != null) list.Add(t);

                int n = Mathf.RoundToInt(Mathf.Sqrt(list.Count));
                if (list.Count > 0 && n * n == list.Count)
                {
                    float minX = float.MaxValue, minZ = float.MaxValue;
                    foreach (var t in list)
                    {
                        Vector3 p = t.GetPosition();
                        minX = Mathf.Min(minX, p.x);
                        minZ = Mathf.Min(minZ, p.z);
                    }
                    face.valid = true;
                    face.container = c;
                    face.terrains = list.ToArray();
                    face.gridN = n;
                    face.tileSize = list[0].terrainData.size.x;
                    face.span = n * face.tileSize;
                    face.minX = minX;
                    face.minZ = minZ;
                    face.baseY = list[0].GetPosition().y;
                    face.orientation = ReadOrientation(meshSaver, face.id);
                }
                else if (list.Count > 0)
                {
                    Debug.LogWarning($"[CubeSphereAtlas] Face {face.id}: {list.Count} terrains isn't a square grid; face ignored.");
                }
            }
            atlas.faces[f] = face;
        }
        return atlas;
    }

    public static FaceContainerOrientation ReadOrientation(MeshSaver meshSaver, FaceId face)
    {
        if (meshSaver == null) return FaceContainerOrientations.Get(face);
        string prefix = face switch
        {
            FaceId.Up => "upFace",
            FaceId.Down => "downFace",
            FaceId.Left => "leftFace",
            FaceId.Right => "rightFace",
            FaceId.Forward => "forwardFace",
            _ => "backFace",
        };
        var so = new SerializedObject(meshSaver);
        var rot = so.FindProperty(prefix + "Rotation");
        var mir = so.FindProperty(prefix + "Mirror");
        if (rot == null || mir == null) return FaceContainerOrientations.Get(face);
        return FaceContainerOrientations.Compose((FaceContainerRotation)rot.intValue, (FaceContainerMirror)mir.intValue);
    }

    // ─────────────────────────── flat → sphere ───────────────────────────

    /// <summary>Which face container's square contains this flat XZ point (-1 if none).</summary>
    public int FaceAtFlat(float x, float z)
    {
        for (int f = 0; f < 6; f++)
        {
            ref Face fc = ref faces[f];
            if (!fc.valid) continue;
            if (x >= fc.minX && x <= fc.minX + fc.span && z >= fc.minZ && z <= fc.minZ + fc.span) return f;
        }
        return -1;
    }

    /// <summary>Sphere direction of a flat XZ point on face f (unclamped: points slightly outside
    /// the container extrapolate smoothly, which the seam tools rely on).</summary>
    public Vector3 FlatToDir(int f, float x, float z)
    {
        ref Face fc = ref faces[f];
        float wx = (x - fc.minX) / fc.span;
        float wz = (z - fc.minZ) / fc.span;
        FaceContainerOrientations.NormalizedWorldToPlane(fc.orientation, wx, wz, out float u, out float v);
        float a = CubeProjection.FactorToCube(u * 2f - 1f, equiAngular);
        float b = CubeProjection.FactorToCube(v * 2f - 1f, equiAngular);
        return (fc.localUp + a * fc.axisA + b * fc.axisB).normalized;
    }

    public bool TryFlatToDir(Vector3 flat, out int face, out Vector3 dir)
    {
        face = FaceAtFlat(flat.x, flat.z);
        dir = face >= 0 ? FlatToDir(face, flat.x, flat.z) : Vector3.up;
        return face >= 0;
    }

    // ─────────────────────────── sphere → flat ───────────────────────────

    /// <summary>Flat XZ of a direction on a GIVEN face (unclamped). False if the direction is on the
    /// far side of that face's plane.</summary>
    public bool DirToFlatOnFace(int f, Vector3 dir, out Vector2 flatXZ)
    {
        ref Face fc = ref faces[f];
        float upDot = Vector3.Dot(dir, fc.localUp);
        if (upDot <= 1e-5f) { flatXZ = default; return false; }
        Vector3 offset = dir / upDot - fc.localUp;
        float u = 0.5f + CubeProjection.CubeToFactor(Vector3.Dot(offset, fc.axisA), equiAngular) * 0.5f;
        float v = 0.5f + CubeProjection.CubeToFactor(Vector3.Dot(offset, fc.axisB), equiAngular) * 0.5f;
        PlaneToContainerNormalized(fc.orientation, u, v, out float wx, out float wz);
        flatXZ = new Vector2(fc.minX + wx * fc.span, fc.minZ + wz * fc.span);
        return true;
    }

    /// <summary>Flat XZ on the face the direction actually belongs to (closest face). False if that
    /// face has no container in the scene.</summary>
    public bool DirToFlat(Vector3 dir, out int face, out Vector2 flatXZ)
    {
        face = (int)FaceIdUtility.GetClosestFace(sphereCenter + dir, sphereCenter);
        if (!faces[face].valid) { flatXZ = default; return false; }
        return DirToFlatOnFace(face, dir, out flatXZ);
    }

    /// <summary>Inverse of FaceContainerOrientations.NormalizedWorldToPlane.</summary>
    public static void PlaneToContainerNormalized(FaceContainerOrientation o, float u, float v, out float wx, out float wz)
    {
        switch (o)
        {
            case FaceContainerOrientation.Identity:       wx = u;      wz = v;      break;
            case FaceContainerOrientation.Rot180:         wx = 1f - u; wz = 1f - v; break;
            case FaceContainerOrientation.RotCW:          wx = 1f - v; wz = u;      break;
            case FaceContainerOrientation.RotCCW:         wx = v;      wz = 1f - u; break;
            case FaceContainerOrientation.MirrorX:        wx = 1f - u; wz = v;      break;
            case FaceContainerOrientation.MirrorY:        wx = u;      wz = 1f - v; break;
            case FaceContainerOrientation.MirrorDiag:     wx = v;      wz = u;      break;
            case FaceContainerOrientation.MirrorAntiDiag: wx = 1f - v; wz = 1f - u; break;
            default:                                      wx = u;      wz = v;      break;
        }
    }

    // ─────────────────────────── terrain helpers ───────────────────────────

    public Terrain TerrainAt(int f, float x, float z)
    {
        if (f < 0 || !faces[f].valid) return null;
        foreach (var t in faces[f].terrains)
        {
            Vector3 p = t.GetPosition();
            Vector3 s = t.terrainData.size;
            if (x >= p.x && x <= p.x + s.x && z >= p.z && z <= p.z + s.z) return t;
        }
        return null;
    }

    /// <summary>World Y of the terrain surface at a flat point (face base Y if no terrain there).</summary>
    public float SurfaceY(int f, float x, float z)
    {
        Terrain t = TerrainAt(f, x, z);
        if (t == null) return f >= 0 && faces[f].valid ? faces[f].baseY : 0f;
        var pos = new Vector3(x, 0f, z);
        return t.SampleHeight(pos) + t.GetPosition().y;
    }

    // ─────────────────────────── seams ───────────────────────────

    /// <summary>Container side: 0 = south (minZ), 1 = east (maxX), 2 = north (maxZ), 3 = west (minX).
    /// Points run counter-clockwise seen from above (S: west→east, E: south→north, N: east→west,
    /// W: north→south), parameter t ∈ [0,1].</summary>
    public Vector2 SidePoint(int f, int side, float t)
    {
        ref Face fc = ref faces[f];
        float x0 = fc.minX, z0 = fc.minZ, x1 = fc.minX + fc.span, z1 = fc.minZ + fc.span;
        switch (side)
        {
            case 0: return new Vector2(Mathf.Lerp(x0, x1, t), z0);
            case 1: return new Vector2(x1, Mathf.Lerp(z0, z1, t));
            case 2: return new Vector2(Mathf.Lerp(x1, x0, t), z1);
            default: return new Vector2(x0, Mathf.Lerp(z1, z0, t));
        }
    }

    /// <summary>Inward unit normal of a container side in flat XZ.</summary>
    public static Vector2 SideInward(int side) => side switch
    {
        0 => new Vector2(0, 1),
        1 => new Vector2(-1, 0),
        2 => new Vector2(0, -1),
        _ => new Vector2(1, 0),
    };

    public struct Seam
    {
        public int faceA, sideA, faceB, sideB;
        /// <summary>True when t on side A corresponds to (1 - t) on side B.</summary>
        public bool reversed;
        /// <summary>True when both sides already touch in the flat layout (Unity's own brushes work across it).</summary>
        public bool adjacentInFlat;
        public int index;
    }

    /// <summary>
    /// Derives which container side meets which, straight from the projection (no hand-written
    /// tables): a point just outside side s of face f is mapped onto the sphere, the face it lands
    /// on is the neighbour, and the side of that neighbour it's closest to is the partner side.
    /// Returns one Seam per pair (12 when all 6 faces are present).
    /// </summary>
    public List<Seam> ComputeSeams()
    {
        var seams = new List<Seam>();
        var done = new HashSet<(int, int)>();

        for (int f = 0; f < 6; f++)
        {
            if (!faces[f].valid) continue;
            for (int s = 0; s < 4; s++)
            {
                if (done.Contains((f, s))) continue;

                Vector2 mid = SidePoint(f, s, 0.5f);
                Vector2 outward = -SideInward(s) * (faces[f].span * 0.01f);
                Vector3 outsideDir = FlatToDir(f, mid.x + outward.x, mid.y + outward.y);
                int g = (int)FaceIdUtility.GetClosestFace(sphereCenter + outsideDir, sphereCenter);
                if (g == f || !faces[g].valid) continue;

                // Partner side: the side of g closest to this side's midpoint.
                Vector3 midDir = FlatToDir(f, mid.x, mid.y);
                if (!DirToFlatOnFace(g, midDir, out Vector2 midOnG)) continue;
                int bestSide = 0; float bestDist = float.MaxValue;
                for (int s2 = 0; s2 < 4; s2++)
                {
                    float d = (SidePoint(g, s2, 0.5f) - midOnG).sqrMagnitude;
                    if (d < bestDist) { bestDist = d; bestSide = s2; }
                }

                // Direction: where does t = 0 of side (f, s) land on side (g, bestSide)?
                Vector2 a0 = SidePoint(f, s, 0.1f);
                DirToFlatOnFace(g, FlatToDir(f, a0.x, a0.y), out Vector2 a0OnG);
                float dStart = (SidePoint(g, bestSide, 0.1f) - a0OnG).sqrMagnitude;
                float dEnd = (SidePoint(g, bestSide, 0.9f) - a0OnG).sqrMagnitude;

                // Already touching in the flat layout — and running the right way? Two sides that
                // touch run opposite (b0 at c1). The join only really matches when the planet agrees,
                // i.e. the seam is reversed too; otherwise the flat neighbour is mirrored along it.
                Vector2 b0 = SidePoint(f, s, 0f), b1 = SidePoint(f, s, 1f);
                Vector2 c0 = SidePoint(g, bestSide, 0f), c1 = SidePoint(g, bestSide, 1f);
                float tol = faces[f].span * 0.001f;
                bool touchOpposite = (b0 - c1).magnitude < tol && (b1 - c0).magnitude < tol;
                bool touchSame = (b0 - c0).magnitude < tol && (b1 - c1).magnitude < tol;
                bool isReversed = dEnd < dStart;
                bool touching = (touchOpposite && isReversed) || (touchSame && !isReversed);

                seams.Add(new Seam
                {
                    faceA = f, sideA = s, faceB = g, sideB = bestSide,
                    reversed = isReversed,
                    adjacentInFlat = touching,
                    index = seams.Count,
                });
                done.Add((f, s));
                done.Add((g, bestSide));
            }
        }
        return seams;
    }

    /// <summary>Cube corner id (0-7) a sphere direction is closest to, from its axis signs.</summary>
    public static int CubeCornerId(Vector3 dir)
        => (dir.x >= 0 ? 1 : 0) | (dir.y >= 0 ? 2 : 0) | (dir.z >= 0 ? 4 : 0);
}
#endif
