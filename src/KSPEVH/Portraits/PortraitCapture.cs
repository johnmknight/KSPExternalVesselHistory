using System;
using System.IO;
using System.Reflection;
using KSPEVH.History;
using KSP.UI.Screens.Flight;
using UnityEngine;

namespace KSPEVH.Portraits
{
    /// <summary>
    /// Polls KSP's <c>KerbalPortraitGallery</c> in the Flight scene for any
    /// kerbal portraits we don't yet have a cached PNG for, captures the
    /// portrait's RenderTexture, encodes to PNG, and writes it under
    /// <c>data/saves/&lt;save&gt;/kerbals/portraits/&lt;name&gt;.png</c>.
    ///
    /// Per-save cache. A "Jeb" in save A and a "Jeb" in save B are distinct
    /// ProtoCrewMember instances with potentially different head textures, so
    /// they get separate cache files.
    ///
    /// This is the most pragmatic of the three approaches considered:
    /// hooks the live in-flight gallery rather than building a standalone
    /// render pipeline. Coverage is "any kerbal you've flown with" — which
    /// is exactly the population that would show up on a career page anyway.
    ///
    /// Reflection-based field discovery: KSP 1.12's <c>KerbalPortrait</c>
    /// class doesn't expose its RenderTexture as a public, stable property.
    /// We try a small set of likely field names; first match wins.
    /// </summary>
    public class PortraitCapture
    {
        private const float CheckIntervalSeconds = 3f;

        private readonly Settings _settings;
        private readonly JournalStore _store;
        private float _accumulatedSeconds;

        // Cached BindingFlags + reflection lookups so the per-frame work
        // stays cheap once we've located a working field path.
        private const BindingFlags ReflectFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // Field names to probe on a KerbalPortrait instance. The first one
        // that yields a non-null RenderTexture (or a Camera with a target
        // texture) wins and is then cached for subsequent calls.
        private static readonly string[] PortraitTextureFields =
            { "texture", "renderTexture", "kerbalRT", "rtex" };
        private static readonly string[] PortraitCameraFields =
            { "kerbalCam", "kerbalCamera", "cam", "camera", "iva", "kerbalIVA" };

        private FieldInfo _cachedTextureField;     // RenderTexture-typed
        private FieldInfo _cachedCameraField;      // Camera-typed

        // ---- diagnostic flags (one-shot logging per plugin lifetime) ----
        // Each flag flips to true the first time the corresponding milestone
        // is hit, after we've logged it. Keeps the log informative without
        // spamming every 3s.
        private bool _loggedFlightEntered;
        private bool _loggedGalleryFound;
        private bool _loggedPortraitListResolved;
        private bool _loggedNoPortraitListAfterProbe;
        private bool _loggedTextureFieldResolved;
        private bool _loggedNoTextureField;
        private string _resolvedListField;
        private string _resolvedTextureField;

        // Last scan summary so we only re-log when state changes.
        private int _lastScanPortraitCount = -1;

        public PortraitCapture(Settings settings, JournalStore store)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture initialised " +
                      $"(poll every {CheckIntervalSeconds}s in Flight scene)");
        }

        /// <summary>
        /// Called from <see cref="KSPEVHPlugin.Update"/>. Throttles itself to
        /// <see cref="CheckIntervalSeconds"/> so the per-frame overhead is
        /// effectively zero when there's nothing to do.
        /// </summary>
        public void Tick(float deltaTime)
        {
            _accumulatedSeconds += deltaTime;
            if (_accumulatedSeconds < CheckIntervalSeconds) return;
            _accumulatedSeconds = 0f;

            // Portraits only render in the Flight scene.
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;

            if (!_loggedFlightEntered)
            {
                Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                          $"entered Flight scene, polling active");
                _loggedFlightEntered = true;
            }

            if (string.IsNullOrEmpty(_store.CurrentSave))
            {
                // Save context not yet established — onGameStateLoad hasn't
                // fired since plugin start. Diagnostic only on the first
                // tick after entering Flight to avoid spam.
                return;
            }

            try { ScanGallery(); }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} PortraitCapture.ScanGallery: " +
                    $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
        }

        // ----------------------------------------------------------------

        private void ScanGallery()
        {
            var gallery = KerbalPortraitGallery.Instance;
            if (gallery == null)
            {
                if (_loggedFlightEntered && !_loggedGalleryFound)
                {
                    Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                              $"in Flight but KerbalPortraitGallery.Instance is null " +
                              $"(gallery may not have initialised yet)");
                    _loggedGalleryFound = true;  // suppress repeats; flips to "found" branch below if Instance later non-null
                }
                return;
            }

            if (!_loggedGalleryFound || _resolvedListField == null)
            {
                Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                          $"KerbalPortraitGallery.Instance found ({gallery.GetType().FullName})");
                _loggedGalleryFound = true;
            }

            // Different KSP point releases expose the portrait list under
            // different names. Try the well-known ones in order.
            var portraits = GetPortraitList(gallery);
            if (portraits == null)
            {
                if (!_loggedNoPortraitListAfterProbe)
                {
                    var probed = string.Join(", ", new[] { "Portraits", "ActivePortraits", "activePortraits", "portraits" });
                    var members = DescribeMembers(gallery.GetType());
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                        $"could not resolve a portrait list on the gallery. " +
                        $"Tried: [{probed}]. Members on type: {members}");
                    _loggedNoPortraitListAfterProbe = true;
                }
                return;
            }

            int total = 0, captured = 0, alreadyCached = 0, missingTexture = 0;
            foreach (var p in portraits)
            {
                if (p == null) continue;
                total++;

                var crew = GetCrewMember(p);
                if (crew == null) continue;
                string name = crew.name;
                if (string.IsNullOrEmpty(name)) continue;

                string path = _store.GetKerbalPortraitPath(name);
                if (path == null) continue;
                if (File.Exists(path)) { alreadyCached++; continue; }

                bool ok = CaptureOne(p, name, path);
                if (ok) captured++;
                else missingTexture++;
            }

            // Log the scan summary on every tick where state changes
            // (different portrait count or non-zero capture activity).
            if (total != _lastScanPortraitCount || captured > 0 || missingTexture > 0)
            {
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} PortraitCapture scan: " +
                    $"total={total}, cached={alreadyCached}, captured={captured}, " +
                    $"missing-rt={missingTexture} (list field: {_resolvedListField})");
                _lastScanPortraitCount = total;
            }
        }

        private static string DescribeMembers(Type t)
        {
            var fields = t.GetFields(ReflectFlags);
            var props = t.GetProperties(ReflectFlags);
            var fnames = new System.Collections.Generic.List<string>();
            foreach (var f in fields) fnames.Add($"{f.Name}:{f.FieldType.Name}");
            foreach (var p in props) fnames.Add($"{p.Name}:{p.PropertyType.Name}");
            // Limit to a sensible length so the log isn't a wall of text.
            if (fnames.Count > 20) return string.Join(",", fnames.GetRange(0, 20)) + $",...({fnames.Count - 20} more)";
            return string.Join(",", fnames);
        }

        private System.Collections.IEnumerable GetPortraitList(KerbalPortraitGallery gallery)
        {
            // Common access pattern: gallery.Portraits (List<KerbalPortrait>).
            // If absent, gallery.AllActivePortraits or gallery.activePortraits.
            var t = gallery.GetType();
            foreach (var fname in new[] { "Portraits", "ActivePortraits", "activePortraits", "portraits" })
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f != null && f.GetValue(gallery) is System.Collections.IEnumerable list1)
                {
                    if (!_loggedPortraitListResolved)
                    {
                        Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                                  $"portrait list resolved via field '{fname}' " +
                                  $"({f.FieldType.Name})");
                        _loggedPortraitListResolved = true;
                        _resolvedListField = fname;
                    }
                    return list1;
                }
                var p = t.GetProperty(fname, ReflectFlags);
                if (p != null && p.GetValue(gallery, null) is System.Collections.IEnumerable list2)
                {
                    if (!_loggedPortraitListResolved)
                    {
                        Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                                  $"portrait list resolved via property '{fname}' " +
                                  $"({p.PropertyType.Name})");
                        _loggedPortraitListResolved = true;
                        _resolvedListField = fname;
                    }
                    return list2;
                }
            }
            return null;
        }

        private static ProtoCrewMember GetCrewMember(object portrait)
        {
            // crewMember is a public field/property on KerbalPortrait in 1.12.
            var t = portrait.GetType();
            foreach (var fname in new[] { "crewMember", "kerbal" })
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f != null && f.GetValue(portrait) is ProtoCrewMember pcm1) return pcm1;
                var p = t.GetProperty(fname, ReflectFlags);
                if (p != null && p.GetValue(portrait, null) is ProtoCrewMember pcm2) return pcm2;
            }
            return null;
        }

        private bool CaptureOne(object portrait, string name, string path)
        {
            try
            {
                RenderTexture rt = ResolveRenderTexture(portrait);
                if (rt == null)
                {
                    if (!_loggedNoTextureField)
                    {
                        var members = DescribeMembers(portrait.GetType());
                        Debug.LogWarning(
                            $"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                            $"could not resolve a RenderTexture on KerbalPortrait for '{name}'. " +
                            $"Probed texture fields: [{string.Join(",", PortraitTextureFields)}], " +
                            $"camera fields: [{string.Join(",", PortraitCameraFields)}]. " +
                            $"Members on type: {members}");
                        _loggedNoTextureField = true;
                    }
                    return false;
                }
                if (rt.width <= 0 || rt.height <= 0)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                        $"RenderTexture for '{name}' has zero dimensions ({rt.width}x{rt.height})");
                    return false;
                }

                if (!_loggedTextureFieldResolved && _resolvedTextureField != null)
                {
                    Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                              $"RenderTexture resolved via '{_resolvedTextureField}' " +
                              $"({rt.width}x{rt.height})");
                    _loggedTextureFieldResolved = true;
                }

                _store.EnsureKerbalPortraitDir();

                // Read the active RenderTexture into a Texture2D, then encode.
                var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                var prevActive = RenderTexture.active;
                try
                {
                    RenderTexture.active = rt;
                    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                    tex.Apply();
                }
                finally
                {
                    RenderTexture.active = prevActive;
                }

                byte[] png = tex.EncodeToPNG();
                UnityEngine.Object.Destroy(tex);

                if (png == null || png.Length == 0)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                        $"EncodeToPNG returned null/empty for '{name}'");
                    return false;
                }

                File.WriteAllBytes(path, png);
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} Captured portrait for '{name}' " +
                    $"({rt.width}x{rt.height}, {png.Length} bytes) → {path}");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} CaptureOne('{name}') failed: " +
                    $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return false;
            }
        }

        private RenderTexture ResolveRenderTexture(object portrait)
        {
            // First try cached field path (after first successful resolve).
            if (_cachedTextureField != null)
            {
                if (_cachedTextureField.GetValue(portrait) is RenderTexture rt && rt.width > 0)
                    return rt;
            }
            if (_cachedCameraField != null)
            {
                if (_cachedCameraField.GetValue(portrait) is Camera cam &&
                    cam.targetTexture != null && cam.targetTexture.width > 0)
                    return cam.targetTexture;
            }

            var t = portrait.GetType();

            // Try direct RenderTexture fields.
            foreach (var fname in PortraitTextureFields)
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f == null) continue;
                if (f.FieldType == typeof(RenderTexture) ||
                    typeof(RenderTexture).IsAssignableFrom(f.FieldType))
                {
                    if (f.GetValue(portrait) is RenderTexture rt && rt.width > 0)
                    {
                        _cachedTextureField = f;
                        _resolvedTextureField = fname + " (RenderTexture field)";
                        return rt;
                    }
                }
            }

            // Try Camera-typed fields, returning their targetTexture.
            foreach (var fname in PortraitCameraFields)
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f == null) continue;
                if (typeof(Camera).IsAssignableFrom(f.FieldType))
                {
                    if (f.GetValue(portrait) is Camera cam &&
                        cam.targetTexture != null && cam.targetTexture.width > 0)
                    {
                        _cachedCameraField = f;
                        _resolvedTextureField = fname + ".targetTexture (Camera field)";
                        return cam.targetTexture;
                    }
                }
            }

            return null;
        }
    }
}
