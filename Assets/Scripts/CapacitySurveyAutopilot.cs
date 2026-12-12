using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// DEV UTILITY — planet-wide instance-capacity survey.
///
/// Spreads N sample points evenly over the sphere (Fibonacci lattice), orders them into a short
/// tour, then flies the player along it: at each stop it does a slow height sweep
/// (cruise → ground → max altitude → cruise) while spinning the camera through full 360° turns,
/// then flies low and terrain-following to the next stop, still spinning. Chunks stream in
/// naturally along the way and every direction gets looked at from many heights.
///
/// While running, ImpostorRenderer reads back bucket demand every <see cref="readbackInterval"/>
/// seconds with its console lines muted, so only the session high-water marks accumulate. At the
/// end it prints the usual peak dump and (Editor only, optional) writes the peaks straight into the
/// registry's lodInstanceCapacityOverride arrays — nothing else on the registry is touched.
///
/// Typical capacity workflow: set the capacities you want to measure to 1, enter Play mode,
/// press the toggle key (default F8), wait, read the dump.
///
/// Zones mode: instead of the whole planet, covers chosen zones from the ZoneDatabase (by name and/or
/// type) plus a margin around them. Areas are covered by a serpentine grid of stops (inside the
/// zone or within the margin of its edge); lines (roads, rivers) by lanes along them, out to the
/// margin on both sides. Zones are visited nearest-first from where you are. At each stop it can
/// just fly through, wait for demand to settle, or do the full height sweep.
/// </summary>
public class CapacitySurveyAutopilot : MonoBehaviour
{
    public enum ApplyMode
    {
        Off,
        /// <summary>Every slot that got any demand is set to exactly its peak (+ headroom).</summary>
        SetToPeak,
        /// <summary>Like SetToPeak, but never lowers an existing capacity.</summary>
        RaiseOnly,
    }

    public enum TourMode { Planet, Zones }
    public enum ZoneStopBehaviour
    {
        /// <summary>Keep flying from stop to stop (continuous coverage, fastest).</summary>
        FlyThrough,
        /// <summary>Wait at each stop until instance demand settles.</summary>
        Settle,
        /// <summary>Settle, then the height sweep (up to zoneSweepMaxAltitude).</summary>
        SettleAndSweep,
    }

    [Header("Tour")]
    [SerializeField] private TourMode mode = TourMode.Planet;

    [Header("Zones mode")]
    [Tooltip("Auto-loaded from Resources/ZoneDatabase if empty.")]
    [SerializeField] private ZoneDatabase zoneDatabase;
    [Tooltip("Zones whose name contains any of these (case-insensitive). \"*\" = every zone. " +
             "Right-click the component → Log Zone Names to see them.")]
    [SerializeField] private List<string> zoneNames = new List<string>();
    [Tooltip("...and/or every zone of these types (type names, case-insensitive). \"Type/Variant\" narrows " +
             "to one variant, e.g. \"Forest/Blue\". All entries in both lists are combined (any match counts).")]
    [SerializeField] private List<string> zoneTypes = new List<string>();
    [Tooltip("Also cover this far (m) outside the zone's edge / either side of a line.")]
    [Min(0f)] [SerializeField] private float zoneMargin = 100f;
    [Tooltip("Distance between stops (m), and between lanes.")]
    [Min(10f)] [SerializeField] private float zoneStopSpacing = 150f;
    [SerializeField] private ZoneStopBehaviour zoneStops = ZoneStopBehaviour.FlyThrough;
    [Tooltip("Top of the height sweep in zones mode (SettleAndSweep).")]
    [SerializeField] private float zoneSweepMaxAltitude = 400f;

    [Header("References (auto-found if empty)")]
    [SerializeField] private PlayerController playerController;
    [SerializeField] private PlayerCamera playerCamera;

    [Header("Controls")]
    [Tooltip("Start / stop. Stopping remembers where it was; pressing again resumes from that stop.")]
    [SerializeField] private Key toggleKey = Key.F8;
    [Tooltip("Optional: also measure per-instance culling potential during the tour (report written when it ends).")]
    [SerializeField] private CullingStatsProbe cullingProbe;

    [Header("Sampling")]
    [Tooltip("Stops spread evenly over the whole sphere. More = better coverage, longer run.")]
    [Min(1)] [SerializeField] private int pointCount = 50;
    [Tooltip("Index in the TOUR order to begin at (the tour is deterministic for a given pointCount).")]
    [Min(0)] [SerializeField] private int startStop = 0;

    [Header("Flight between stops")]
    [Tooltip("Ground speed along the great circle, m/s. Keep it slow enough for chunk streaming to keep up.")]
    [SerializeField] private float cruiseSpeed = 50f;
    [Tooltip("Height above the ground while travelling.")]
    [SerializeField] private float cruiseAltitude = 60f;
    [Tooltip("Seconds per full 360° camera turn while travelling. 0 = look along the flight direction.")]
    [SerializeField] private float flightSpinPeriod = 10f;

    [Header("Height sweep at each stop")]
    [Tooltip("Lowest height above ground (≈ eye height).")]
    [SerializeField] private float minAltitude = 2f;
    [SerializeField] private float maxAltitude = 2000f;
    [Tooltip("Seconds to climb from minAltitude to maxAltitude. The descent legs are timed the same way. " +
             "Climb rate is proportional to height, so most of this time is spent near the ground.")]
    [SerializeField] private float climbSeconds = 20f;
    [Tooltip("Seconds per full 360° camera turn during the sweep.")]
    [SerializeField] private float sweepSpinPeriod = 6f;

    [Header("Look")]
    [Tooltip("Degrees below the horizon line (positive = down). The horizon dip at the current height is added automatically.")]
    [SerializeField] private float pitchBias = 4f;
    [Tooltip("± degrees of slow up/down nodding on top of the base pitch, so near and far ground both get framed.")]
    [SerializeField] private float pitchWobble = 12f;
    [SerializeField] private float pitchWobblePeriod = 7.3f;

    [Header("Waiting for chunks")]
    [Tooltip("On arrival at a stop: wait at least this long before the sweep.")]
    [SerializeField] private float settleMinSeconds = 1f;
    [Tooltip("...then until total instance demand stops changing (within settleTolerance) for settleStableSeconds...")]
    [SerializeField] private float settleStableSeconds = 1.5f;
    [Range(0f, 0.2f)] [SerializeField] private float settleTolerance = 0.01f;
    [Tooltip("...but never longer than this.")]
    [SerializeField] private float settleMaxSeconds = 10f;

    [Header("Ground detection")]
    [Tooltip("Layers that count as ground for altitude. Ideally just the terrain layer.")]
    [SerializeField] private LayerMask groundMask = ~0;
    [Tooltip("Rays start this far above the sea-level sphere; must be above the highest terrain.")]
    [SerializeField] private float rayStartHeight = 3000f;
    [Tooltip("How fast the cruise height follows terrain changes (higher = snappier).")]
    [SerializeField] private float groundFollowSharpness = 2f;

    [Header("Measurement")]
    [Tooltip("ImpostorRenderer demand readback interval during the survey.")]
    [SerializeField] private float readbackInterval = 0.25f;
    [Tooltip("Forget earlier peaks when a fresh survey starts (not on resume).")]
    [SerializeField] private bool resetPeaksOnStart = true;

    [Header("Result")]
    [SerializeField] private ApplyMode applyToRegistry = ApplyMode.Off;
    [Tooltip("Peaks above this are treated as bogus readings and never written to the registry.")]
    [SerializeField] private int maxSaneCapacity = 1_000_000;
    [Tooltip("Added on top of the peak when applying. Leave 0 while iterating.")]
    [Range(0f, 100f)] [SerializeField] private float headroomPercent = 0f;
    [Tooltip("Only apply if the survey reached the last stop (a stopped survey is still dumped).")]
    [SerializeField] private bool applyOnlyIfCompleted = true;
    [SerializeField] private bool returnToStartWhenDone = true;

    // ── runtime ─────────────────────────────────────────────────────────────────────────
    private Coroutine _run;
    private int _resumeStop = -1;
    private List<Vector3> _tour;          // kept for resuming (zone tours depend on where you started)
    private TourMode _tourMode;
    private Vector3 _center;
    private float _radius;
    private Vector3 _refForward;   // tangent reference the yaw is measured from (parallel-transported)
    private float _yaw;            // accumulated camera yaw, degrees
    private float _wobbleTime;
    private float _smoothedGroundR;
    private readonly RaycastHit[] _hits = new RaycastHit[16];

    // state to restore
    private bool _prevFlying, _prevLog, _prevQuiet;
    private float _prevInterval;
    private Vector3 _startPos;

    public bool IsRunning => _run != null;

    private void Awake()
    {
        if (!playerController) playerController = FindFirstObjectByType<PlayerController>();
        if (!playerCamera) playerCamera = FindFirstObjectByType<PlayerCamera>();
    }

    private void Update()
    {
        var kb = Keyboard.current;
        if (kb != null && kb[toggleKey].wasPressedThisFrame)
        {
            if (IsRunning) StopSurvey();
            else StartSurvey();
        }
    }

    private void OnDisable()
    {
        if (IsRunning) StopSurvey();
    }

    [ContextMenu("Start Survey")]
    public void StartSurvey()
    {
        if (IsRunning) return;
        if (!Application.isPlaying) { Debug.LogWarning("[Survey] Play mode only."); return; }
        if (!playerController || !playerCamera)
        {
            Debug.LogError("[Survey] PlayerController / PlayerCamera not found.");
            return;
        }
        var settings = TerrainManagementSettings.Instance;
        _center = settings != null ? settings.sphereCenter : playerController.sphereCenter;
        _radius = settings != null ? settings.sphereRadius : 7162f;
        _run = StartCoroutine(Run());
    }

    [ContextMenu("Stop Survey")]
    public void StopSurvey()
    {
        if (!IsRunning) return;
        StopCoroutine(_run);
        _run = null;
        Debug.Log($"[Survey] Stopped. Press {toggleKey} again to resume at stop {_resumeStop}.");
        Finish(completed: false);
    }

    // ── main loop ───────────────────────────────────────────────────────────────────────

    private IEnumerator Run()
    {
        var ir = ImpostorRenderer.Instance;
        bool resuming = _resumeStop >= 0 && _tour != null && _tourMode == mode;

        List<Vector3> tour;
        if (resuming) tour = _tour;
        else if (mode == TourMode.Zones) tour = BuildZoneTour();
        else tour = BuildTour(pointCount);
        if (tour.Count == 0)
        {
            Debug.LogWarning("[Survey] Nothing to fly: no stops (check the zone names/types).");
            _run = null;
            yield break;
        }
        _tour = tour; _tourMode = mode;
        int first = resuming ? Mathf.Min(_resumeStop, tour.Count - 1)
                  : mode == TourMode.Planet ? Mathf.Clamp(startStop, 0, tour.Count - 1) : 0;
        bool zones = mode == TourMode.Zones;
        bool settle = !zones || zoneStops != ZoneStopBehaviour.FlyThrough;
        bool sweep = !zones || zoneStops == ZoneStopBehaviour.SettleAndSweep;
        float sweepTop = zones ? zoneSweepMaxAltitude : maxAltitude;

        // Take over player + camera, speed up and mute the demand readback.
        _startPos = playerController.transform.position;
        _prevFlying = playerController.IsFlying;
        playerController.SetFlyMode(true);
        playerController.AutopilotActive = true;
        playerCamera.SetExternalLookActive(true);
        if (ir != null)
        {
            _prevLog = ir.LogBucketOverflow; _prevQuiet = ir.QuietOverflowLogging; _prevInterval = ir.OverflowCheckInterval;
            ir.LogBucketOverflow = true;
            ir.QuietOverflowLogging = true;
            ir.OverflowCheckInterval = readbackInterval;
            if (resetPeaksOnStart && !resuming) ir.ResetBucketPeakDemand();
        }
        if (cullingProbe != null && cullingProbe.isActiveAndEnabled)
            cullingProbe.BeginRun($"survey {mode}{(mode == TourMode.Zones ? $" ({string.Join(",", zoneTypes)}{(zoneNames.Count > 0 ? ";" + string.Join(",", zoneNames) : "")})" : "")}", reset: !resuming);
        else Debug.LogWarning("[Survey] No ImpostorRenderer instance — flying anyway, but nothing will be measured.");

        LogPlan(tour, first, sweep, sweepTop);

        Vector3 pos = playerController.transform.position;
        Vector3 up = (pos - _center).normalized;
        _refForward = Tangent(playerCamera.transform.forward, up);
        _smoothedGroundR = GroundRadius(up, _radius);
        float runStart = Time.time;

        for (int s = first; s < tour.Count; s++)
        {
            _resumeStop = s;
            float t0 = Time.time;

            yield return FlyTo(tour[s]);
            if (settle) yield return Settle();
            if (sweep) yield return Sweep(sweepTop);

            float elapsed = Time.time - runStart;
            int done = s - first + 1, left = tour.Count - 1 - s;
            float eta = elapsed / done * left;
            if (settle || done % 10 == 0 || left == 0)
                Debug.Log($"[Survey] Stop {s + 1}/{tour.Count} done in {Time.time - t0:F0}s. " +
                          $"Elapsed {elapsed / 60f:F1} min, ~{eta / 60f:F1} min left.");
        }

        _resumeStop = -1;
        _tour = null;
        _run = null;
        Debug.Log($"[Survey] Complete in {(Time.time - runStart) / 60f:F1} min.");
        Finish(completed: true);
    }

    private void Finish(bool completed)
    {
        if (cullingProbe != null && cullingProbe.Running) cullingProbe.EndRun(completed);
        var ir = ImpostorRenderer.Instance;
        if (ir != null)
        {
            ir.DumpBucketPeakDemand();
            if (applyToRegistry != ApplyMode.Off && (completed || !applyOnlyIfCompleted))
                ApplyPeaksToRegistry(ir);
            ir.QuietOverflowLogging = _prevQuiet;
            ir.OverflowCheckInterval = _prevInterval;
            ir.LogBucketOverflow = _prevLog;
        }

        if (playerCamera) playerCamera.SetExternalLookActive(false);
        if (playerController)
        {
            if (completed && returnToStartWhenDone) playerController.TeleportTo(_startPos);
            playerController.AutopilotActive = false;
            playerController.SetFlyMode(_prevFlying);
        }
    }

    // ── legs ────────────────────────────────────────────────────────────────────────────

    /// <summary>Great-circle flight at cruise height above the terrain, camera spinning.</summary>
    private IEnumerator FlyTo(Vector3 targetDir)
    {
        Vector3 startDir = (playerController.transform.position - _center).normalized;
        float startR = (playerController.transform.position - _center).magnitude;
        float angle = Mathf.Acos(Mathf.Clamp(Vector3.Dot(startDir, targetDir), -1f, 1f));
        float dist = angle * _radius;
        if (dist < 1f) yield break;

        float duration = dist / Mathf.Max(1f, cruiseSpeed);
        float climbIn = Mathf.Min(5f, duration * 0.25f);   // ease from the current height into cruise height
        for (float t = 0f; t < duration; t += Time.deltaTime)
        {
            float u = t / duration;
            Vector3 dir = Vector3.Slerp(startDir, targetDir, u).normalized;
            Vector3 travel = Vector3.Slerp(startDir, targetDir, Mathf.Min(1f, u + 0.001f)) - dir;

            float groundR = GroundRadius(dir, _smoothedGroundR);
            _smoothedGroundR = Mathf.Lerp(_smoothedGroundR, groundR, 1f - Mathf.Exp(-groundFollowSharpness * Time.deltaTime));
            // never dip below the instantaneous ground
            float cruiseR = Mathf.Max(_smoothedGroundR, groundR) + cruiseAltitude;
            float r = t < climbIn ? Mathf.Lerp(startR, cruiseR, Mathf.SmoothStep(0f, 1f, t / climbIn)) : cruiseR;

            if (travel.sqrMagnitude > 1e-12f && flightSpinPeriod <= 0f) { _refForward = Tangent(travel, dir); _yaw = 0f; }
            Place(dir, r, flightSpinPeriod, Mathf.Max(0f, r - groundR));
            yield return null;
        }
    }

    /// <summary>Hold position until instance demand stops changing (chunks / buckets settled).</summary>
    private IEnumerator Settle()
    {
        var ir = ImpostorRenderer.Instance;
        Vector3 dir = (playerController.transform.position - _center).normalized;
        float r = (playerController.transform.position - _center).magnitude;
        float t = 0f, stableFor = 0f;
        ulong last = ir != null ? ir.LastTotalDemand : 0;
        int lastCount = ir != null ? ir.DemandReadbackCount : 0;

        while (t < settleMaxSeconds)
        {
            Place(dir, r, sweepSpinPeriod, Mathf.Max(0f, r - GroundRadius(dir, _radius)));
            yield return null;
            t += Time.deltaTime;
            if (ir == null) { if (t >= settleMinSeconds) yield break; continue; }

            if (ir.DemandReadbackCount != lastCount)
            {
                lastCount = ir.DemandReadbackCount;
                ulong now = ir.LastTotalDemand;
                ulong diff = now > last ? now - last : last - now;
                bool stable = diff <= (ulong)Mathf.Max(1f, last * settleTolerance);
                stableFor = stable ? stableFor + ir.OverflowCheckInterval : 0f;
                last = now;
            }
            if (t >= settleMinSeconds && stableFor >= settleStableSeconds) yield break;
        }
    }

    /// <summary>Cruise → ground → max → cruise. Vertical speed ∝ height, so the low part takes longest.</summary>
    private IEnumerator Sweep(float top)
    {
        Vector3 dir = (playerController.transform.position - _center).normalized;
        float groundR = GroundRadius(dir, _smoothedGroundR);
        float startAlt = Mathf.Max(minAltitude, (playerController.transform.position - _center).magnitude - groundR);

        yield return Climb(dir, groundR, startAlt, minAltitude);
        groundR = GroundRadius(dir, groundR);   // colliders near the stop may only exist now
        yield return Climb(dir, groundR, minAltitude, top);
        yield return Climb(dir, groundR, top, cruiseAltitude);
    }

    private const float LogOffset = 20f; // shapes the log-height profile; smaller = even slower near the ground

    private IEnumerator Climb(Vector3 dir, float groundR, float fromAlt, float toAlt)
    {
        float a = Mathf.Log(fromAlt + LogOffset), b = Mathf.Log(toAlt + LogOffset);
        float fullSpan = Mathf.Log(maxAltitude + LogOffset) - Mathf.Log(minAltitude + LogOffset);
        float duration = climbSeconds * Mathf.Abs(b - a) / Mathf.Max(1e-4f, fullSpan);
        for (float t = 0f; t < duration; t += Time.deltaTime)
        {
            float alt = Mathf.Exp(Mathf.Lerp(a, b, t / duration)) - LogOffset;
            Place(dir, groundR + alt, sweepSpinPeriod, alt);
            yield return null;
        }
        Place(dir, groundR + toAlt, sweepSpinPeriod, toAlt);
    }

    /// <summary>Moves the player and points the camera: yaw keeps spinning, pitch tracks the horizon.</summary>
    private void Place(Vector3 dir, float r, float spinPeriod, float altitude)
    {
        playerController.TeleportTo(_center + dir * r);

        _refForward = Tangent(_refForward, dir);
        if (spinPeriod > 0f) _yaw = (_yaw + 360f * Time.deltaTime / spinPeriod) % 360f;
        Vector3 look = Quaternion.AngleAxis(_yaw, dir) * _refForward;

        _wobbleTime += Time.deltaTime;
        float dip = Mathf.Acos(Mathf.Clamp01(_radius / (_radius + Mathf.Max(0f, altitude)))) * Mathf.Rad2Deg;
        float wobble = pitchWobblePeriod > 0f ? Mathf.Sin(_wobbleTime * 2f * Mathf.PI / pitchWobblePeriod) * pitchWobble : 0f;
        playerCamera.SetExternalLook(look, Mathf.Clamp(dip + pitchBias + wobble, -80f, 85f));
    }

    // ── geometry ────────────────────────────────────────────────────────────────────────

    private static Vector3 Tangent(Vector3 v, Vector3 up)
    {
        Vector3 t = Vector3.ProjectOnPlane(v, up);
        if (t.sqrMagnitude < 1e-8f) t = Vector3.ProjectOnPlane(Vector3.forward, up);
        if (t.sqrMagnitude < 1e-8f) t = Vector3.ProjectOnPlane(Vector3.right, up);
        return t.normalized;
    }

    /// <summary>Distance from the planet centre to the ground along dir, or fallback if nothing was hit
    /// (terrain colliders far from the player may not exist yet).</summary>
    private float GroundRadius(Vector3 dir, float fallback)
    {
        Vector3 origin = _center + dir * (_radius + rayStartHeight);
        int n = Physics.RaycastNonAlloc(origin, -dir, _hits, rayStartHeight + _radius * 0.5f, groundMask, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        Transform player = playerController.transform;
        for (int i = 0; i < n; i++)
        {
            if (_hits[i].collider.transform.IsChildOf(player)) continue;
            if (_hits[i].distance < best) best = _hits[i].distance;
        }
        return best < float.MaxValue ? _radius + rayStartHeight - best : fallback;
    }

    /// <summary>Fibonacci-lattice points, ordered into a short open tour (nearest neighbour + 2-opt),
    /// starting from point 0 so the order is the same every run.</summary>
    private static List<Vector3> BuildTour(int n)
    {
        var pts = new Vector3[n];
        float golden = Mathf.PI * (3f - Mathf.Sqrt(5f));
        for (int i = 0; i < n; i++)
        {
            float y = 1f - 2f * (i + 0.5f) / n;
            float rr = Mathf.Sqrt(1f - y * y);
            float th = golden * i;
            pts[i] = new Vector3(Mathf.Cos(th) * rr, y, Mathf.Sin(th) * rr);
        }

        var order = new List<int> { 0 };
        var used = new bool[n]; used[0] = true;
        for (int k = 1; k < n; k++)
        {
            int last = order[order.Count - 1], best = -1;
            float bestD = float.MaxValue;
            for (int j = 0; j < n; j++)
                if (!used[j]) { float d = Arc(pts[last], pts[j]); if (d < bestD) { bestD = d; best = j; } }
            used[best] = true; order.Add(best);
        }

        // 2-opt on the open path (endpoints fixed at the start).
        bool improved = true; int guard = 0;
        while (improved && guard++ < 200)
        {
            improved = false;
            for (int i = 1; i < n - 1; i++)
            for (int j = i + 1; j < n; j++)
            {
                Vector3 a = pts[order[i - 1]], b = pts[order[i]], c = pts[order[j]];
                float before = Arc(a, b), after = Arc(a, c);
                if (j + 1 < n) { Vector3 d = pts[order[j + 1]]; before += Arc(c, d); after += Arc(b, d); }
                if (after < before - 1e-6f) { order.Reverse(i, j - i + 1); improved = true; }
            }
        }

        var tour = new List<Vector3>(n);
        foreach (int i in order) tour.Add(pts[i]);
        return tour;
    }

    private static float Arc(Vector3 a, Vector3 b) => Mathf.Acos(Mathf.Clamp(Vector3.Dot(a, b), -1f, 1f));

    private void LogPlan(List<Vector3> tour, int first, bool sweeping, float top)
    {
        float km = 0f;
        Vector3 prev = (playerController.transform.position - _center).normalized;
        for (int i = first; i < tour.Count; i++) { km += Arc(prev, tour[i]) * _radius / 1000f; prev = tour[i]; }
        float fullSpan = Mathf.Log(maxAltitude + LogOffset) - Mathf.Log(minAltitude + LogOffset);
        float upSpan = Mathf.Log(top + LogOffset) - Mathf.Log(minAltitude + LogOffset);
        float cruiseSpan = Mathf.Log(cruiseAltitude + LogOffset) - Mathf.Log(minAltitude + LogOffset);
        float sweep = !sweeping ? 0f
            : climbSeconds * (upSpan + Mathf.Abs(Mathf.Log(top + LogOffset) - Mathf.Log(cruiseAltitude + LogOffset)) + Mathf.Abs(cruiseSpan)) / fullSpan;
        int stops = tour.Count - first;
        bool settling = mode == TourMode.Planet || zoneStops != ZoneStopBehaviour.FlyThrough;
        float est = km * 1000f / Mathf.Max(1f, cruiseSpeed) + stops * (sweep + (settling ? settleMinSeconds + settleStableSeconds : 0f));
        string spacing = mode == TourMode.Zones ? $"{zoneStopSpacing:F0} m apart, {zoneMargin:F0} m margin"
                       : $"~{Mathf.Sqrt(4f * Mathf.PI * _radius * _radius / tour.Count) / 1000f:F1} km apart";
        Debug.Log($"[Survey] {(first > 0 ? $"Resuming at stop {first + 1}" : "Starting")}: {stops} stops ({spacing}), " +
                  $"{km:F1} km of flight{(sweeping ? $", ~{sweep:F0}s per sweep" : "")}. Estimated {est / 60f:F0}+ min. Press {toggleKey} to stop.");
    }

    // ── zones tour ──────────────────────────────────────────────────────────────────────

    private ZoneDatabase Zones()
    {
        if (zoneDatabase == null) zoneDatabase = Resources.Load<ZoneDatabase>("ZoneDatabase");
        return zoneDatabase;
    }

    [ContextMenu("Log Zone Names")]
    private void LogZoneNames()
    {
        var db = Zones();
        if (db == null) { Debug.LogWarning("[Survey] No ZoneDatabase (Resources/ZoneDatabase)."); return; }
        float R = TerrainManagementSettings.Instance != null ? TerrainManagementSettings.Instance.sphereRadius : 7162f;
        var sb = new StringBuilder($"[Survey] {db.zones.Count} zones:\n");
        foreach (var z in db.zones)
        {
            var t = db.TypeOf(z);
            string size = db.IsLine(z) ? $"{ZoneDatabase.Length(z, R) / 1000f:F2} km long"
                                       : $"{ZoneDatabase.Area(z, R) / 1e6f:F2} km²";
            sb.AppendLine($"  '{z.name}'  [{t?.name}]  {size}{(z.hidden ? "  (hidden)" : "")}");
        }
        Debug.Log(sb.ToString());
    }

    private bool ZoneSelected(ZoneDatabase db, ZoneDatabase.Zone z)
    {
        foreach (var n in zoneNames)
        {
            if (string.IsNullOrWhiteSpace(n)) continue;
            if (n.Trim() == "*" || z.name.IndexOf(n.Trim(), System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        string tn = db.TypeOf(z)?.name;
        if (tn != null)
            foreach (var t in zoneTypes)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                int slash = t.IndexOf('/');
                string type = (slash >= 0 ? t.Substring(0, slash) : t).Trim();
                if (!string.Equals(tn, type, System.StringComparison.OrdinalIgnoreCase)) continue;
                if (slash < 0) return true;                                   // "Forest": every variant
                string variant = t.Substring(slash + 1).Trim();
                if (string.Equals(z.variant ?? "", variant, System.StringComparison.OrdinalIgnoreCase)) return true;
            }
        return false;
    }

    /// <summary>Stops for every selected zone (serpentine grids for areas, lanes for lines), zones
    /// ordered nearest-first from the player, each zone entered from its nearer end.</summary>
    private List<Vector3> BuildZoneTour()
    {
        var tour = new List<Vector3>();
        var db = Zones();
        if (db == null) { Debug.LogWarning("[Survey] No ZoneDatabase (Resources/ZoneDatabase)."); return tour; }

        var perZone = new List<List<Vector3>>();
        var names = new List<string>();
        foreach (var z in db.zones)
        {
            if (z.points.Count < 2 || !ZoneSelected(db, z)) continue;
            var stops = db.IsLine(z) ? LineStops(z) : AreaStops(z);
            if (stops.Count == 0) continue;
            perZone.Add(stops);
            names.Add($"{z.name} ({stops.Count})");
        }

        Vector3 here = (playerController.transform.position - _center).normalized;
        var done = new bool[perZone.Count];
        for (int k = 0; k < perZone.Count; k++)
        {
            int best = -1; bool rev = false; float bestA = float.MaxValue;
            for (int i = 0; i < perZone.Count; i++)
            {
                if (done[i]) continue;
                var s = perZone[i];
                float a0 = Arc(here, s[0]), a1 = Arc(here, s[s.Count - 1]);
                if (a0 < bestA) { bestA = a0; best = i; rev = false; }
                if (a1 < bestA) { bestA = a1; best = i; rev = true; }
            }
            done[best] = true;
            var list = perZone[best];
            if (rev) list.Reverse();
            tour.AddRange(list);
            here = list[list.Count - 1];
        }
        Debug.Log($"[Survey] Zones: {string.Join(", ", names)}");
        return tour;
    }

    /// <summary>Tangent frame (gnomonic, the projection ZoneDatabase.Contains uses) at the zone centroid.</summary>
    private static void Frame(List<Vector3> pts, out Vector3 c, out Vector3 t1, out Vector3 t2)
    {
        c = ZoneDatabase.Centroid(pts);
        t1 = Vector3.Cross(c, Mathf.Abs(c.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
        t2 = Vector3.Cross(c, t1);
    }

    private static Vector2 Project(Vector3 v, Vector3 c, Vector3 t1, Vector3 t2)
    {
        float d = Mathf.Max(Vector3.Dot(v, c), 1e-4f);
        Vector3 q = v / d;
        return new Vector2(Vector3.Dot(q, t1), Vector3.Dot(q, t2));
    }

    private static Vector3 Unproject(Vector2 p, Vector3 c, Vector3 t1, Vector3 t2) => (c + p.x * t1 + p.y * t2).normalized;

    /// <summary>Angular distance (rad) from dir to the zone's edges (closed for areas).</summary>
    private static float AngleToEdges(List<Vector3> pts, Vector3 dir, bool closed)
    {
        int n = pts.Count;
        float best = float.MaxValue;
        int edges = closed ? n : n - 1;
        for (int i = 0; i < edges; i++)
        {
            Vector3 a = pts[i], b = pts[(i + 1) % n];
            Vector3 nn = Vector3.Cross(a, b);
            float d;
            if (nn.sqrMagnitude < 1e-14f) d = Vector3.Angle(dir, a) * Mathf.Deg2Rad;
            else
            {
                nn.Normalize();
                Vector3 p = dir - nn * Vector3.Dot(dir, nn);
                if (p.sqrMagnitude > 1e-12f && Vector3.Dot(Vector3.Cross(a, p), nn) >= 0f && Vector3.Dot(Vector3.Cross(p, b), nn) >= 0f)
                    d = Mathf.Asin(Mathf.Clamp(Mathf.Abs(Vector3.Dot(dir, nn)), 0f, 1f));
                else
                    d = Mathf.Min(Vector3.Angle(dir, a), Vector3.Angle(dir, b)) * Mathf.Deg2Rad;
            }
            if (d < best) best = d;
        }
        return best;
    }

    /// <summary>Serpentine grid over the zone's bounding box (+margin) in the tangent plane, keeping
    /// points inside the zone or within zoneMargin of its edge.</summary>
    private List<Vector3> AreaStops(ZoneDatabase.Zone z)
    {
        var res = new List<Vector3>();
        Frame(z.points, out var c, out var t1, out var t2);
        Vector2 min = new Vector2(float.MaxValue, float.MaxValue), max = -min;
        foreach (var p in z.points) { var q = Project(p, c, t1, t2); min = Vector2.Min(min, q); max = Vector2.Max(max, q); }
        float m = zoneMargin / _radius, step = zoneStopSpacing / _radius;   // plane units ≈ radians near the centre
        min -= Vector2.one * m; max += Vector2.one * m;
        int nx = Mathf.Clamp(Mathf.CeilToInt((max.x - min.x) / step) + 1, 1, 2000);
        int ny = Mathf.Clamp(Mathf.CeilToInt((max.y - min.y) / step) + 1, 1, 2000);
        float marginAng = zoneMargin / _radius;
        for (int j = 0; j < ny; j++)
        {
            var row = new List<Vector3>();
            for (int i = 0; i < nx; i++)
            {
                var d = Unproject(new Vector2(min.x + i * step, min.y + j * step), c, t1, t2);
                if (ZoneDatabase.Contains(z, d) || (marginAng > 0f && AngleToEdges(z.points, d, true) <= marginAng))
                    row.Add(d);
            }
            if ((j & 1) == 1) row.Reverse();          // serpentine
            res.AddRange(row);
        }
        if (res.Count == 0) res.Add(c);                // tiny zone: at least its centre
        return res;
    }

    /// <summary>Lanes along a line zone: the line itself plus parallel lanes out to zoneMargin on both
    /// sides (lane gap ≤ zoneStopSpacing), alternating direction.</summary>
    private List<Vector3> LineStops(ZoneDatabase.Zone z)
    {
        var res = new List<Vector3>();
        Frame(z.points, out var c, out var t1, out var t2);
        var poly = new List<Vector2>();
        foreach (var p in z.points) poly.Add(Project(p, c, t1, t2));
        float step = zoneStopSpacing / _radius;
        int half = zoneMargin > 0f ? Mathf.CeilToInt(zoneMargin / zoneStopSpacing) : 0;
        float laneGap = half > 0 ? zoneMargin / half / _radius : 0f;

        // Order lanes 0, +1, -1, +2, -2 ... so the tour starts on the line itself.
        var lanes = new List<int> { 0 };
        for (int k = 1; k <= half; k++) { lanes.Add(k); lanes.Add(-k); }

        bool forward = true;
        foreach (int lane in lanes)
        {
            float off = lane * laneGap;
            var pts = new List<Vector3>();
            for (int i = 0; i + 1 < poly.Count; i++)
            {
                Vector2 a = poly[i], b = poly[i + 1], ab = b - a;
                float len = ab.magnitude;
                if (len < 1e-9f) continue;
                Vector2 nrm = new Vector2(-ab.y, ab.x) / len;
                int steps = Mathf.Max(1, Mathf.CeilToInt(len / step));
                for (int s = (pts.Count == 0 ? 0 : 1); s <= steps; s++)
                    pts.Add(Unproject(a + ab * (s / (float)steps) + nrm * off, c, t1, t2));
            }
            if (!forward) pts.Reverse();
            res.AddRange(pts);
            forward = !forward;
        }
        return res;
    }

    // ── registry write-back (Editor only) ───────────────────────────────────────────────

    private void ApplyPeaksToRegistry(ImpostorRenderer ir)
    {
#if UNITY_EDITOR
        var reg = ir.PrototypeRegistry;
        var peaks = new Dictionary<(int proto, int lod), uint>();
        if (reg == null || reg.entries == null || !ir.TryGetSlotPeaks(peaks))
        {
            Debug.LogWarning("[Survey] Nothing to apply (no registry or no peak data).");
            return;
        }

        Undo.RecordObject(reg, "Capacity survey: apply peaks");
        var sb = new StringBuilder("[Survey] Applied peaks to lodInstanceCapacityOverride:\n");
        int changed = 0;
        foreach (var kv in peaks)
        {
            int p = kv.Key.proto, lod = kv.Key.lod;
            if (kv.Value == 0 || p < 0 || p >= reg.entries.Length || reg.entries[p] == null || lod < 0) continue;
            var e = reg.entries[p];
            if (kv.Value > maxSaneCapacity)
            {
                sb.AppendLine($"  SKIPPED {kv.Key}: peak {kv.Value:N0} is above the sanity limit {maxSaneCapacity:N0} (bogus reading).");
                continue;
            }
            int target = Mathf.CeilToInt(kv.Value * (1f + headroomPercent / 100f));

            int[] arr = e.lodInstanceCapacityOverride ?? new int[0];
            int old = arr.Length > 0 ? arr[Mathf.Min(lod, arr.Length - 1)] : 0;
            if (applyToRegistry == ApplyMode.RaiseOnly && old >= target) continue;
            if (old == target && lod < arr.Length) continue;

            if (lod >= arr.Length)
            {
                // Grow without changing behaviour of the new slots: an empty array means "global
                // table" (0), a non-empty one clamps to its last entry.
                int fill = arr.Length > 0 ? arr[arr.Length - 1] : 0;
                var grown = new int[lod + 1];
                for (int i = 0; i < grown.Length; i++) grown[i] = i < arr.Length ? arr[i] : fill;
                arr = grown;
            }
            arr[lod] = target;
            e.lodInstanceCapacityOverride = arr;
            changed++;
            sb.AppendLine($"  proto {p} '{e.name}' slot {lod}: {old} -> {target}");
        }

        if (changed == 0) { Debug.Log("[Survey] Registry already matches the peaks — nothing changed."); return; }
        EditorUtility.SetDirty(reg);
        AssetDatabase.SaveAssetIfDirty(reg);
        sb.Append($"  ({changed} slot(s). Buckets rebuild with the new sizes next time the renderer initialises — re-enter Play mode.)");
        Debug.Log(sb.ToString());
#else
        Debug.Log("[Survey] Registry apply is Editor-only.");
#endif
    }
}
