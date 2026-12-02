using System;
using CustomTypes;
using UnityEngine;

/// <summary>
/// How a flat face-plane coordinate maps onto the cube before it is normalised onto the sphere.
///   Gnomonic    : plane factor == cube coordinate. 1 flat m ≈ 1 sphere m at a face centre, shrinking
///                 to ~0.33-0.7 toward edges (area 1.0 → 0.19 at corners, 5.2× variation).
///   EquiAngular : cube coordinate = tan(factor·π/4). Equal angles per flat metre: ~0.79 sphere m per
///                 flat m everywhere along the axes, area variation only ~1.41×.
/// Both map face edges to the same cube edges, so faces stay seamless either way. Switching needs
/// a full rebake (BakeManifest hashes it) and, for placed map objects, the migration tool
/// (Tools ▸ STPTME ▸ Migrate Map Objects To Current Projection).
/// </summary>
public enum CubeSphereProjection : byte
{
    Gnomonic = 0,
    EquiAngular = 1,
}

/// <summary>
/// Single switch point for the plane ⇄ cube warp. Every CPU projection site goes through
/// FactorToCube / CubeToFactor ("factor" = linear face coordinate in [-1,1]); the GPU mirror is
/// ImpostorSolver.compute's FactorToCube / CubeToFactor driven by _CubeProjection.
/// The mode comes from TerrainManagementSettings.projection (set on asset load / OnValidate).
/// Hot loops should read <see cref="IsEquiAngular"/> once and use the (f, equi) overloads.
/// </summary>
public static class CubeProjection
{
    private const float QuarterPi = 0.785398163f;
    private const float InvQuarterPi = 1.273239545f;

    private static bool _initialized;
    private static bool _equiAngular;

    public static bool IsEquiAngular
    {
        get
        {
            if (!_initialized) Refresh();
            return _equiAngular;
        }
    }

    public static CubeSphereProjection Mode => IsEquiAngular ? CubeSphereProjection.EquiAngular : CubeSphereProjection.Gnomonic;

    /// <summary>Called by TerrainManagementSettings whenever its value is loaded or edited.</summary>
    public static void Set(CubeSphereProjection mode)
    {
        _equiAngular = mode == CubeSphereProjection.EquiAngular;
        _initialized = true;
    }

    /// <summary>Re-reads TerrainManagementSettings. Main thread only (Resources.Load).</summary>
    public static void Refresh()
    {
        var s = TerrainManagementSettings.Instance;
        _equiAngular = s != null && s.projection == CubeSphereProjection.EquiAngular;
        _initialized = true;
    }

    [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void InitRuntime() => Refresh();

#if UNITY_EDITOR
    [UnityEditor.InitializeOnLoadMethod]
    private static void InitEditor() => UnityEditor.EditorApplication.delayCall += Refresh;
#endif

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static float FactorToCube(float factor, bool equiAngular)
        => equiAngular ? Mathf.Tan(factor * QuarterPi) : factor;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static float CubeToFactor(float cube, bool equiAngular)
        => equiAngular ? Mathf.Atan(cube) * InvQuarterPi : cube;

    public static float FactorToCube(float factor) => FactorToCube(factor, IsEquiAngular);
    public static float CubeToFactor(float cube) => CubeToFactor(cube, IsEquiAngular);
}

public enum FaceId : byte
{
    Up = 0,
    Down = 1,
    Left = 2,
    Right = 3,
    Forward = 4,
    Back = 5,
}

public readonly struct ChunkKey : IEquatable<ChunkKey>
{
    public readonly int packed;
    public readonly FaceId face;

    public ChunkKey(int packed, FaceId face)
    {
        this.packed = packed;
        this.face = face;
    }

    public bool Equals(ChunkKey other)
    {
        return packed == other.packed && face == other.face;
    }

    public override bool Equals(object obj)
    {
        return obj is ChunkKey other && Equals(other);
    }

    public override int GetHashCode()
    {
        return (packed << 3) | (int)face;
    }

    public static bool operator ==(ChunkKey left, ChunkKey right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(ChunkKey left, ChunkKey right)
    {
        return !left.Equals(right);
    }
}

public readonly struct MapFaceKey : IEquatable<MapFaceKey>
{
    public readonly Vector2SByte map;
    public readonly FaceId face;

    public MapFaceKey(Vector2SByte map, FaceId face)
    {
        this.map = map;
        this.face = face;
    }

    public bool Equals(MapFaceKey other)
    {
        return map.Equals(other.map) && face == other.face;
    }

    public override bool Equals(object obj)
    {
        return obj is MapFaceKey other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(map, (byte)face);
    }

    public static bool operator ==(MapFaceKey left, MapFaceKey right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(MapFaceKey left, MapFaceKey right)
    {
        return !left.Equals(right);
    }
}

public static class FaceIdUtility
{
    public const int StorageFaceCount = 6;

    public static bool TryToLegacyIsTop(FaceId face, out bool isTop)
    {
        if (face == FaceId.Up)
        {
            isTop = true;
            return true;
        }

        if (face == FaceId.Down)
        {
            isTop = false;
            return true;
        }

        isTop = false;
        return false;
    }

    public static FaceId FromLegacyIsTop(bool isTop)
    {
        return isTop ? FaceId.Up : FaceId.Down;
    }

    public static int GetStorageFaceColumn(FaceId face)
    {
        return (int)face;
    }

    public static int GetStorageIndex(int globalIndex, FaceId face)
    {
        return (globalIndex * StorageFaceCount) + GetStorageFaceColumn(face);
    }

    public static string GetFilePrefix(FaceId face)
    {
        return face switch
        {
            FaceId.Up => "top",
            FaceId.Down => "bottom",
            FaceId.Left => "left",
            FaceId.Right => "right",
            FaceId.Forward => "forward",
            FaceId.Back => "back",
            _ => throw new ArgumentOutOfRangeException(nameof(face), face, null),
        };
    }

    public static Vector3 GetLocalUp(FaceId face)
    {
        return face switch
        {
            FaceId.Up => Vector3.up,
            FaceId.Down => Vector3.down,
            FaceId.Left => Vector3.left,
            FaceId.Right => Vector3.right,
            FaceId.Forward => Vector3.forward,
            FaceId.Back => Vector3.back,
            _ => throw new ArgumentOutOfRangeException(nameof(face), face, null),
        };
    }

    public static void GetFaceAxes(FaceId face, out Vector3 localUp, out Vector3 axisA, out Vector3 axisB)
    {
        localUp = GetLocalUp(face);
        switch (face)
        {
            case FaceId.Up:
                axisA = Vector3.right;
                axisB = Vector3.forward;
                break;
            case FaceId.Down:
                axisA = Vector3.right;
                axisB = Vector3.back;
                break;
            case FaceId.Left:
                axisA = Vector3.forward;
                axisB = Vector3.up;
                break;
            case FaceId.Right:
                axisA = Vector3.back;
                axisB = Vector3.up;
                break;
            case FaceId.Forward:
                axisA = Vector3.right;
                axisB = Vector3.up;
                break;
            case FaceId.Back:
                axisA = Vector3.left;
                axisB = Vector3.up;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(face), face, null);
        }
    }

    public static FaceId GetClosestFace(Vector3 worldPosition, Vector3 sphereCenter)
    {
        Vector3 direction = worldPosition - sphereCenter;
        if (direction.sqrMagnitude <= 1e-12f)
            return FaceId.Up;

        direction.Normalize();

        FaceId bestFace = FaceId.Up;
        float bestDot = float.NegativeInfinity;
        for (int i = 0; i < StorageFaceCount; i++)
        {
            FaceId face = (FaceId)i;
            float dot = Vector3.Dot(direction, GetLocalUp(face));
            if (dot > bestDot)
            {
                bestDot = dot;
                bestFace = face;
            }
        }

        return bestFace;
    }

    public static bool TryProjectWorldPointToFacePlane(Vector3 worldPosition, FaceId face, float faceSize, Vector3 sphereCenter, out Vector2 planePosition)
    {
        planePosition = default;

        Vector3 direction = worldPosition - sphereCenter;
        if (direction.sqrMagnitude <= 1e-12f || faceSize <= 0f)
            return false;

        direction.Normalize();
        GetFaceAxes(face, out Vector3 localUp, out Vector3 axisA, out Vector3 axisB);

        float upDot = Vector3.Dot(direction, localUp);
        if (upDot <= 1e-5f)
            return false;

        Vector3 pointOnUnitCube = direction / upDot;
        Vector3 faceOffset = pointOnUnitCube - localUp;

        bool equi = CubeProjection.IsEquiAngular;
        float percentX = 0.5f + (CubeProjection.CubeToFactor(Vector3.Dot(faceOffset, axisA), equi) * 0.5f);
        float percentY = 0.5f + (CubeProjection.CubeToFactor(Vector3.Dot(faceOffset, axisB), equi) * 0.5f);

        const float tolerance = 1e-4f;
        if (percentX < -tolerance || percentX > 1f + tolerance || percentY < -tolerance || percentY > 1f + tolerance)
            return false;

        planePosition = new Vector2(
            Mathf.Clamp01(percentX) * faceSize,
            Mathf.Clamp01(percentY) * faceSize);
        return true;
    }

    public static Vector3 ProjectFacePlanePoint(FaceId face, float planeX, float planeY, float faceSize, Vector3 sphereCenter, float sphereRadius)
    {
        GetFaceAxes(face, out Vector3 localUp, out Vector3 axisA, out Vector3 axisB);

        float percentX = faceSize > 0f ? planeX / faceSize : 0f;
        float percentY = faceSize > 0f ? planeY / faceSize : 0f;

        bool equi = CubeProjection.IsEquiAngular;
        Vector3 pointOnUnitCube = localUp
            + CubeProjection.FactorToCube((percentX - 0.5f) * 2f, equi) * axisA
            + CubeProjection.FactorToCube((percentY - 0.5f) * 2f, equi) * axisB;

        return sphereCenter + pointOnUnitCube.normalized * sphereRadius;
    }
}