using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using RoadPathfinding;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.SceneManagement;

namespace TargetEstimator
{
    [BepInPlugin("com.noms.targetestimator", "TargetEstimator", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static bool modEnabled = true;

        internal static ConfigEntry<float> cfgUncertaintyFactor;
        internal static ConfigEntry<float> cfgMinSpeed;
        internal static ConfigEntry<KeyCode> cfgToggleKey;
        internal static ConfigEntry<float> cfgAircraftMaxTime;

        internal static Dictionary<PersistentID, DeadReckonData> database
            = new Dictionary<PersistentID, DeadReckonData>();

        static EstimatorHelper helperInstance;

        void Awake()
        {
            Log = Logger;

            cfgUncertaintyFactor = Config.Bind("General", "UncertaintyFactor", 0.15f,
                new ConfigDescription(
                    "Uncertainty circle growth rate for aircraft",
                    new AcceptableValueRange<float>(0.01f, 1f)));
            cfgMinSpeed = Config.Bind("General", "MinSpeedForEstimation", 5f,
                "Don't estimate targets moving slower than this (m/s)");
            cfgToggleKey = Config.Bind("General", "ToggleKey", KeyCode.F10,
                "Key to toggle estimation overlay");
            cfgAircraftMaxTime = Config.Bind("General", "AircraftMaxEstimationTime", 60f,
                new ConfigDescription(
                    "Max seconds to estimate aircraft position per selection (reselect to reset)",
                    new AcceptableValueRange<float>(5f, 300f)));

            SceneManager.sceneLoaded += (scene, mode) =>
            {
                if (helperInstance == null)
                {
                    var go = new GameObject("[TargetEstimatorHelper]");
                    helperInstance = go.AddComponent<EstimatorHelper>();
                    Log.LogInfo($"[TE] Helper created in scene: {scene.name}");
                }
            };

            new Harmony("com.noms.targetestimator").PatchAll();
            Logger.LogInfo("TargetEstimator v1.0.0 loaded");
        }

        internal static DeadReckonData GetOrCreate(PersistentID id)
        {
            if (!database.TryGetValue(id, out var data))
            {
                data = new DeadReckonData();
                database[id] = data;
            }
            return data;
        }

        internal static bool TryGetData(PersistentID id, out DeadReckonData data)
        {
            return database.TryGetValue(id, out data);
        }
    }

    internal enum UnitKind { Ground, Ship, Aircraft }

    internal class DeadReckonData
    {
        public Vector3 lastVelocity;
        public GlobalPosition lastPosition;
        public float lastUpdateTime;
        public float heading;
        public bool destroyed;
        public UnitKind kind;

        public GlobalPosition EstimatedPosition(float currentTime)
        {
            float dt = currentTime - lastUpdateTime;
            return lastPosition + lastVelocity * dt;
        }

        public float UncertaintyRadius(float currentTime, float factor)
        {
            float stale = currentTime - lastUpdateTime - 4f;
            if (stale <= 0f) return 0f;
            return stale * lastVelocity.magnitude * factor;
        }

        public float StaleDuration(float currentTime)
        {
            return currentTime - lastUpdateTime - 4f;
        }
    }

    // === Velocity Capture ===

    [HarmonyPatch(typeof(TrackingInfo), "UpdateInfo")]
    static class TrackingUpdatePatch
    {
        static void Postfix(TrackingInfo __instance, GlobalPosition position)
        {
            if (!__instance.TryGetUnit(out Unit unit)) return;
            if (unit.rb == null) return;

            var data = Plugin.GetOrCreate(__instance.id);
            data.lastVelocity = unit.rb.velocity;
            data.lastPosition = position;
            data.lastUpdateTime = Time.timeSinceLevelLoad;
            data.heading = unit.transform.eulerAngles.y;
            data.destroyed = false;

            if (unit is GroundVehicle) data.kind = UnitKind.Ground;
            else if (unit is Aircraft) data.kind = UnitKind.Aircraft;
            else if (unit is Ship) data.kind = UnitKind.Ship;
            else data.kind = UnitKind.Ground;
        }
    }

    // === Helper: selected-target-only estimation display ===

    internal class EstimatorHelper : MonoBehaviour
    {
        // Aircraft: X cross marker + direction line + uncertainty circle
        // Ship: square marker + direction line
        // Ground: square marker only (snapped to nearest road)
        private GameObject crossMarkerGO;
        private GameObject squareMarkerGO;
        private GameObject circleGO;
        private GameObject lineGO;
        private Texture2D crossTex;
        private Texture2D ringTex;

        // Track current selection for aircraft timer reset
        private PersistentID lastDisplayedID;
        private float displayStartTime;
        private bool wasDisplaying;

        // Ground vehicle road-snap cache
        private PersistentID cachedSnapTarget;
        private float cachedSnapTime;
        private GlobalPosition cachedSnapPos;

        static readonly Color goldColor = new Color(1f, 0.85f, 0f);

        void Awake()
        {
            DontDestroyOnLoad(gameObject);
            crossTex = CreateCrossTexture(32);
            ringTex = CreateRingTexture(64, 3);
            Plugin.Log.LogInfo("[TE] Helper Awake");
        }

        void OnDestroy()
        {
            if (crossMarkerGO != null) Destroy(crossMarkerGO);
            if (squareMarkerGO != null) Destroy(squareMarkerGO);
            if (circleGO != null) Destroy(circleGO);
            if (lineGO != null) Destroy(lineGO);
            if (crossTex != null) Destroy(crossTex);
            if (ringTex != null) Destroy(ringTex);
        }

        readonly Dictionary<GameObject, bool> markerVisibility = new Dictionary<GameObject, bool>();
        bool collectingVisibility;
        void SetMarkerVisible(GameObject marker, bool visible)
        {
            if (marker == null) return;
            if (collectingVisibility) markerVisibility[marker] = visible;
            else if (marker.activeSelf != visible) marker.SetActive(visible);
        }
        void CommitMarkerVisibility()
        {
            collectingVisibility = false;
            try
            {
                foreach (var pair in markerVisibility)
                    if (pair.Key != null && pair.Key.activeSelf != pair.Value) pair.Key.SetActive(pair.Value);
            }
            finally { markerVisibility.Clear(); }
        }

        void Update()
        {
            collectingVisibility = true;
            try {
            if (Input.GetKeyDown(Plugin.cfgToggleKey.Value))
            {
                Plugin.modEnabled = !Plugin.modEnabled;
                Plugin.Log.LogInfo($"[TE] Estimation: {(Plugin.modEnabled ? "ON" : "OFF")}");
            }

            // Hide all by default
            if (crossMarkerGO != null) SetMarkerVisible(crossMarkerGO, false);
            if (squareMarkerGO != null) SetMarkerVisible(squareMarkerGO, false);
            if (circleGO != null) SetMarkerVisible(circleGO, false);
            if (lineGO != null) SetMarkerVisible(lineGO, false);

            if (!Plugin.modEnabled) return;

            DynamicMap map;
            try { map = SceneSingleton<DynamicMap>.i; } catch { return; }
            if (map == null || map.mapImage == null) return;

            float mapDisplayFactor;
            try { mapDisplayFactor = map.mapDisplayFactor; } catch { return; }

            // Inverse scale for constant-screen-size elements
            float invScale = 1f / Mathf.Max(0.001f, map.mapImage.transform.localScale.x);

            List<MapIcon> selectedIcons;
            try { selectedIcons = map.selectedIcons; } catch { return; }
            if (selectedIcons == null || selectedIcons.Count == 0) return;

            float now = Time.timeSinceLevelLoad;
            bool displayed = false;

            foreach (var icon in selectedIcons)
            {
                var unitIcon = icon as UnitMapIcon;
                if (unitIcon == null) continue;
                Unit unit = unitIcon.unit;
                if (unit == null) continue;

                if (!Plugin.TryGetData(unit.persistentID, out var data)) continue;
                if (data.destroyed) continue;

                float stale = data.StaleDuration(now);
                if (stale <= 0f) continue;

                float minSpdSq = Plugin.cfgMinSpeed.Value * Plugin.cfgMinSpeed.Value;
                if (data.lastVelocity.sqrMagnitude < minSpdSq) continue;

                // Reset timer on new selection (deselect+reselect = timer reset)
                if (!wasDisplaying || !unit.persistentID.Equals(lastDisplayedID))
                {
                    lastDisplayedID = unit.persistentID;
                    displayStartTime = now;
                }

                // Aircraft: cap estimation time per selection
                if (data.kind == UnitKind.Aircraft &&
                    (now - displayStartTime) > Plugin.cfgAircraftMaxTime.Value)
                    continue;

                // Compute estimated position
                GlobalPosition est;
                if (data.kind == UnitKind.Ground)
                {
                    // Ground: straight-line estimate → snap to nearest road
                    est = GetRoadSnappedEstimate(data, unit.persistentID, now);
                }
                else
                {
                    est = data.EstimatedPosition(now);
                }

                Vector3 estMap = est.AsVector3() * mapDisplayFactor;
                Vector3 markerPos = new Vector3(estMap.x, estMap.z, 0f);

                GlobalPosition lastKnown = data.lastPosition;
                Vector3 lkMap = lastKnown.AsVector3() * mapDisplayFactor;
                Vector3 fromPos = new Vector3(lkMap.x, lkMap.z, 0f);

                Transform parent = map.mapImage.transform;

                switch (data.kind)
                {
                    case UnitKind.Ground:
                        ShowSquareMarker(parent, markerPos, invScale);
                        break;

                    case UnitKind.Ship:
                        ShowSquareMarker(parent, markerPos, invScale);
                        ShowLine(parent, fromPos, markerPos, invScale);
                        break;

                    case UnitKind.Aircraft:
                        ShowCrossMarker(parent, markerPos, invScale);
                        ShowLine(parent, fromPos, markerPos, invScale);
                        ShowCircle(parent, markerPos, data, now, mapDisplayFactor);
                        break;
                }

                displayed = true;
                break; // one target at a time
            }

            wasDisplaying = displayed;
        } finally { CommitMarkerVisibility(); }
        }

        GlobalPosition GetRoadSnappedEstimate(DeadReckonData data, PersistentID id, float now)
        {
            // Recompute every 2 seconds or on target change
            bool needRecompute = (now - cachedSnapTime > 2f)
                || !id.Equals(cachedSnapTarget);

            if (needRecompute)
            {
                GlobalPosition straightEst = data.EstimatedPosition(now);
                cachedSnapPos = SnapToNearestRoad(straightEst);
                cachedSnapTime = now;
                cachedSnapTarget = id;
            }

            return cachedSnapPos;
        }

        static GlobalPosition SnapToNearestRoad(GlobalPosition estimate)
        {
            RoadNetwork network;
            try { network = NetworkSceneSingleton<LevelInfo>.i.roadNetwork; }
            catch { return estimate; }
            if (network == null || network.roads == null) return estimate;

            float minDist = float.MaxValue;
            GlobalPosition nearest = estimate;

            for (int r = 0; r < network.roads.Count; r++)
            {
                Road road = network.roads[r];
                if (road.points == null) continue;
                for (int p = 0; p < road.points.Count; p++)
                {
                    float d = FastMath.SquareDistance(estimate, road.points[p]);
                    if (d < minDist)
                    {
                        minDist = d;
                        nearest = road.points[p];
                    }
                }
            }

            return nearest;
        }

        void ShowCrossMarker(Transform parent, Vector3 pos, float invScale)
        {
            if (crossMarkerGO == null)
            {
                crossMarkerGO = new GameObject("[TE_Cross]");
                var img = crossMarkerGO.AddComponent<RawImage>();
                img.texture = crossTex;
                img.raycastTarget = false;
                img.color = new Color(goldColor.r, goldColor.g, goldColor.b, 0.9f);
                var rt = crossMarkerGO.GetComponent<RectTransform>();
                rt.sizeDelta = new Vector2(32f, 32f);
            }
            crossMarkerGO.transform.SetParent(parent, false);
            crossMarkerGO.transform.localPosition = pos;
            crossMarkerGO.transform.localScale = Vector3.one * invScale * 15f / 32f;
            SetMarkerVisible(crossMarkerGO, true);
        }

        void ShowSquareMarker(Transform parent, Vector3 pos, float invScale)
        {
            if (squareMarkerGO == null)
            {
                squareMarkerGO = new GameObject("[TE_Square]");
                var img = squareMarkerGO.AddComponent<Image>();
                img.raycastTarget = false;
                img.color = new Color(goldColor.r, goldColor.g, goldColor.b, 0.85f);
                var rt = squareMarkerGO.GetComponent<RectTransform>();
                rt.sizeDelta = new Vector2(1f, 1f);
            }
            squareMarkerGO.transform.SetParent(parent, false);
            squareMarkerGO.transform.localPosition = pos;
            squareMarkerGO.transform.localScale = Vector3.one * invScale * 10f;
            SetMarkerVisible(squareMarkerGO, true);
        }

        void ShowCircle(Transform parent, Vector3 pos, DeadReckonData data,
            float now, float mapDisplayFactor)
        {
            if (circleGO == null)
            {
                circleGO = new GameObject("[TE_Circle]");
                var img = circleGO.AddComponent<RawImage>();
                img.texture = ringTex;
                img.raycastTarget = false;
                img.color = new Color(goldColor.r, goldColor.g, goldColor.b, 0.4f);
                var rt = circleGO.GetComponent<RectTransform>();
                rt.sizeDelta = new Vector2(64f, 64f);
            }
            circleGO.transform.SetParent(parent, false);
            circleGO.transform.localPosition = pos;

            float worldRadius = data.UncertaintyRadius(now, Plugin.cfgUncertaintyFactor.Value);
            float mapDiameter = 2f * worldRadius * mapDisplayFactor;
            if (mapDiameter < 0.5f) { SetMarkerVisible(circleGO, false); return; }
            circleGO.transform.localScale = Vector3.one * mapDiameter / 64f;
            SetMarkerVisible(circleGO, true);
        }

        void ShowLine(Transform parent, Vector3 from, Vector3 to, float invScale)
        {
            Vector3 diff = to - from;
            float length = diff.magnitude;
            if (length < 1f) return;

            if (lineGO == null)
            {
                lineGO = new GameObject("[TE_Line]");
                var img = lineGO.AddComponent<Image>();
                img.raycastTarget = false;
                img.color = new Color(goldColor.r, goldColor.g, goldColor.b, 0.5f);
                var rt = lineGO.GetComponent<RectTransform>();
                rt.pivot = new Vector2(0f, 0.5f);
            }
            lineGO.transform.SetParent(parent, false);
            lineGO.transform.localPosition = from;

            float angle = Mathf.Atan2(diff.y, diff.x) * Mathf.Rad2Deg;
            lineGO.transform.localEulerAngles = new Vector3(0f, 0f, angle);
            lineGO.transform.localScale = Vector3.one;

            var rect = lineGO.GetComponent<RectTransform>();
            float lineWidth = 2f * invScale;
            rect.sizeDelta = new Vector2(length, lineWidth);
            SetMarkerVisible(lineGO, true);
        }

        // X-shape cross for aircraft
        static Texture2D CreateCrossTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            var pixels = new Color32[size * size];
            Color32 clear = new Color32(0, 0, 0, 0);
            Color32 white = new Color32(255, 255, 255, 255);
            float center = size / 2f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Abs(x - center);
                    float dy = Mathf.Abs(y - center);
                    float diag = Mathf.Abs(dx - dy);
                    float dist = Mathf.Max(dx, dy);
                    bool onX = diag < 2.5f && dist > 2f && dist < center - 1f;
                    pixels[y * size + x] = onX ? white : clear;
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        // Ring outline for uncertainty
        static Texture2D CreateRingTexture(int size, int ringWidth)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            var pixels = new Color32[size * size];
            Color32 clear = new Color32(0, 0, 0, 0);
            Color32 white = new Color32(255, 255, 255, 255);
            float center = size / 2f;
            float outerR = center - 1f;
            float innerR = outerR - ringWidth;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - center;
                    float dy = y - center;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    pixels[y * size + x] = (dist <= outerR && dist >= innerR) ? white : clear;
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }
    }
}
