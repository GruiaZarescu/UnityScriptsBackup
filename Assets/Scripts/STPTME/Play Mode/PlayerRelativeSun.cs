using UnityEngine;

/// <summary>
/// Placeholder until the day/night cycle exists: keeps the sun at the same place in the LOCAL sky
/// wherever you are on the planet. The Directional Light's authored rotation is taken as "the sun
/// as seen from the top of the planet" (local up = world up) and is carried to the camera's local
/// up every frame. Without this the light is fixed in world space: on the planet's bottom half it
/// shines up from below through the terrain (shadows only reach ~50 m, so the planet itself can't
/// shadow it).
///
/// Installs itself on RenderSettings.sun at play start - no scene setup. To turn it off, set
/// enabled = false on the component in play mode (or remove the [RuntimeInitializeOnLoadMethod]).
/// Replace with the real sun when the day/night cycle (Audio & ambience block) is built.
///
/// Known placeholder limits: the carried frame is singular at the planet's antipode of world up
/// (the bottom pole) - circling right around that point turns the sun's compass direction around you.
/// Moving at top speed rotates the sun ~3 deg/s, which can make shadow edges shimmer slightly.
/// </summary>
[DefaultExecutionOrder(1000)]   // after the player/camera moved this frame
public class PlayerRelativeSun : MonoBehaviour
{
    private Quaternion _authored;
    private PlayerController _player;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Install()
    {
        Light sun = RenderSettings.sun;
        if (sun == null || sun.type != LightType.Directional || sun.GetComponent<PlayerRelativeSun>() != null) return;
        sun.gameObject.AddComponent<PlayerRelativeSun>();
    }

    private void Awake() => _authored = transform.rotation;

    private void OnDisable() => transform.rotation = _authored;

    private void LateUpdate()
    {
        if (_player == null) _player = FindAnyObjectByType<PlayerController>();
        if (_player == null) return;
        Camera cam = Camera.main;
        Vector3 viewPos = cam != null ? cam.transform.position : _player.transform.position;
        Vector3 up = viewPos - _player.sphereCenter;
        if (up.sqrMagnitude < 1e-6f) return;
        transform.rotation = Quaternion.FromToRotation(Vector3.up, up.normalized) * _authored;
    }
}
