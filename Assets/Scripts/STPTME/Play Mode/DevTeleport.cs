using System.Collections;
using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Dev teleport (Editor / Development builds). F2 opens a list of every zone in Resources/ZoneDatabase
/// (tabs per zone type); click one to jump inside it. "Back" returns to where you were before the last jump.
///
/// Landing: the ground height is read straight from the baked cell heights (ChunkManager.SampleTerrainHeight
/// via MapObjectChunkMath.TryResolve), so the target is right even before any chunk exists. The player is held
/// in fly mode a few metres above it until the ground collider under it has streamed in, then lands on foot
/// (or keeps hovering if fly mode was on before the jump).
/// Mouse only on purpose: a text field would also feed the game's keys (F toggles fly, WASD walks).
/// </summary>
public class DevTeleport : MonoBehaviour
{
    private static DevTeleport instance;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (instance != null) return;
        var go = new GameObject("DevTeleport");
        go.hideFlags = HideFlags.DontSave;
        DontDestroyOnLoad(go);
        instance = go.AddComponent<DevTeleport>();
#endif
    }

    private const float HoverAboveGround = 3f;     // while waiting for the ground collider
    private const float FlyingAboveGround = 25f;   // final height if fly mode was on before the jump
    private const float ColliderWaitSeconds = 20f;

    private ZoneDatabase db;
    private PlayerController player;
    private PlayerCamera cam;
    private bool open;
    private int tab;              // 0 = all, else type index + 1
    private Vector2 scroll;
    private Vector3? backPosition;
    private bool backWasFlying;
    private string status = "";
    private Coroutine landing;
    private bool prevExternalLook;
    private CursorLockMode prevLock;
    private bool prevCursorVisible;
    private readonly RaycastHit[] hits = new RaycastHit[16];

    private void Update()
    {
        if (!F2Pressed()) return;
        if (open) Close(); else Open();
    }

    private static bool F2Pressed()
    {
#if ENABLE_INPUT_SYSTEM
        var kb = Keyboard.current;
        if (kb != null && kb.f2Key.wasPressedThisFrame) return true;
#endif
#if ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.F2)) return true;
#endif
        return false;
    }

    private bool FindRefs()
    {
        if (db == null) db = Resources.Load<ZoneDatabase>("ZoneDatabase");
        if (player == null) player = FindFirstObjectByType<PlayerController>();
        if (cam == null) cam = FindFirstObjectByType<PlayerCamera>();
        return db != null && player != null;
    }

    private void Open()
    {
        if (!FindRefs()) { Debug.LogWarning("[DevTeleport] Needs a PlayerController in the scene and Resources/ZoneDatabase."); return; }
        open = true;
        prevLock = Cursor.lockState; prevCursorVisible = Cursor.visible;
        Cursor.lockState = CursorLockMode.None; Cursor.visible = true;
        if (cam != null) { prevExternalLook = cam.ExternalLookActive; cam.SetExternalLookActive(true); }   // freeze mouse look
    }

    private void Close()
    {
        open = false;
        Cursor.lockState = prevLock; Cursor.visible = prevCursorVisible;
        if (cam != null) cam.SetExternalLookActive(prevExternalLook);
    }

    private void OnGUI()
    {
        if (!open || db == null) return;
        float s = Mathf.Max(1f, Screen.height / 1080f);
        var m = GUI.matrix;
        GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));
        float w = 460f, h = Mathf.Min(760f, Screen.height / s - 40f);
        GUILayout.BeginArea(new Rect(Screen.width / s - w - 20f, 20f, w, h), GUI.skin.box);
        GUILayout.Label("<b>Teleport</b>  (F2 closes)", new GUIStyle(GUI.skin.label) { richText = true, fontSize = 16 });

        // type tabs (only types that have zones)
        var used = new List<int>();
        foreach (var z in db.zones) if (z.points.Count >= 2 && !used.Contains(z.type)) used.Add(z.type);
        used.Sort();
        GUILayout.BeginHorizontal();
        int perRow = 0;
        if (GUILayout.Toggle(tab == 0, "All", GUI.skin.button)) tab = 0;
        foreach (int t in used)
        {
            if (++perRow % 5 == 0) { GUILayout.EndHorizontal(); GUILayout.BeginHorizontal(); }
            string tn = t >= 0 && t < db.types.Count ? db.types[t].name : "?";
            if (GUILayout.Toggle(tab == t + 1, tn, GUI.skin.button)) tab = t + 1;
        }
        GUILayout.EndHorizontal();

        GUI.enabled = backPosition.HasValue && landing == null;
        if (GUILayout.Button("Back to where I was")) StartJump(backPosition.Value, backWasFlying, "Back", true);
        GUI.enabled = true;
        if (!string.IsNullOrEmpty(status)) GUILayout.Label(status);

        scroll = GUILayout.BeginScrollView(scroll);
        var list = new List<ZoneDatabase.Zone>();
        foreach (var z in db.zones) if (z.points.Count >= 2 && (tab == 0 || z.type == tab - 1)) list.Add(z);
        list.Sort((a, b) => string.Compare(a.name, b.name, System.StringComparison.OrdinalIgnoreCase));
        GUI.enabled = landing == null;
        foreach (var z in list)
        {
            string tn = db.TypeOf(z)?.name ?? "?";
            string label = string.IsNullOrEmpty(z.variant) ? $"{z.name}   <color=#999>{tn}</color>" : $"{z.name}   <color=#999>{tn} / {z.variant}</color>";
            if (GUILayout.Button(label, new GUIStyle(GUI.skin.button) { richText = true, alignment = TextAnchor.MiddleLeft }))
                JumpToZone(z);
        }
        GUI.enabled = true;
        GUILayout.EndScrollView();
        GUILayout.EndArea();
        GUI.matrix = m;
    }

    private void JumpToZone(ZoneDatabase.Zone z)
    {
        var settings = TerrainManagementSettings.Instance;
        Vector3 center = settings != null ? settings.sphereCenter : player.sphereCenter;
        float radius = settings != null ? settings.sphereRadius : 7162f;
        Vector3 dir = InsidePoint(z);
        float ground = GroundHeight(center, radius, dir, settings);
        Vector3 target = center + dir * (radius + ground + HoverAboveGround);
        StartJump(target, player.IsFlying, z.name, false);
    }

    private void StartJump(Vector3 target, bool stayFlying, string label, bool isBack)
    {
        if (!isBack) { backPosition = player.transform.position; backWasFlying = player.IsFlying; }
        if (landing != null) StopCoroutine(landing);
        landing = StartCoroutine(Land(target, stayFlying, label));
    }

    /// <summary>Holds the player above the target until the ground collider exists, then lands it.</summary>
    private IEnumerator Land(Vector3 target, bool stayFlying, string label)
    {
        var settings = TerrainManagementSettings.Instance;
        Vector3 center = settings != null ? settings.sphereCenter : player.sphereCenter;
        Vector3 up = (target - center).normalized;

        player.SetFlyMode(true);
        player.TeleportTo(target);
        status = $"Jumped to {label}, waiting for the ground to load…";

        float t0 = Time.unscaledTime;
        Vector3 hitPoint = Vector3.zero; bool hit = false;
        while (Time.unscaledTime - t0 < ColliderWaitSeconds)
        {
            player.TeleportTo(target);   // hold still while chunks stream in
            if (RaycastGround(target + up * 200f, -up, 600f, out hitPoint)) { hit = true; break; }
            yield return null;
        }

        if (hit)
        {
            if (stayFlying) player.TeleportTo(hitPoint + up * FlyingAboveGround);
            else { player.TeleportTo(hitPoint + up * 0.2f); player.SetFlyMode(false); }
            status = $"At {label}" + (stayFlying ? " (flying)" : "");
        }
        else
        {
            status = $"At {label}: no ground collider after {ColliderWaitSeconds:F0} s, staying in fly mode";
        }
        Debug.Log("[DevTeleport] " + status);
        landing = null;
    }

    private bool RaycastGround(Vector3 origin, Vector3 dir, float dist, out Vector3 point)
    {
        point = Vector3.zero;
        int n = Physics.RaycastNonAlloc(origin, dir, hits, dist, ~0, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            if (hits[i].collider.transform.IsChildOf(player.transform)) continue;
            if (hits[i].distance < best) { best = hits[i].distance; point = hits[i].point; }
        }
        return best < float.MaxValue;
    }

    /// <summary>Baked ground height (m above sphereRadius) under dir; 1500 m if it can't be read.</summary>
    private static float GroundHeight(Vector3 center, float radius, Vector3 dir, TerrainManagementSettings settings)
    {
        var cm = ChunkManager.Instance;
        if (cm == null || settings == null) return 1500f;
        float chunkSize = settings.terrainSize / settings.tilingFactor;
        if (!MapObjectChunkMath.TryResolve(center + dir * radius, center, chunkSize, settings.faceWorldSize,
                                           settings.numberOfChunks, settings.minX, settings.maxX, out var a))
            return 1500f;
        float h = cm.SampleTerrainHeight(a.packed, a.face, a.localXMeters, a.localZMeters);
        return h > 0f ? h : 1500f;
    }

    /// <summary>A direction inside the zone: its centroid if that is inside (concave outlines may not be),
    /// otherwise halfway from the centroid to a corner, otherwise a corner. Lines: their midpoint.</summary>
    private Vector3 InsidePoint(ZoneDatabase.Zone z)
    {
        if (db.IsLine(z)) return ZoneDatabase.Midpoint(z.points).normalized;
        Vector3 c = ZoneDatabase.Centroid(z.points).normalized;
        if (ZoneDatabase.Contains(z, c)) return c;
        foreach (var p in z.points)
        {
            Vector3 q = (c + p.normalized).normalized;
            if (ZoneDatabase.Contains(z, q)) return q;
        }
        return z.points[0].normalized;
    }
}
