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

        private FieldInfo _cachedTextureField;     // RenderTexture-typed (legacy probe path)
        private FieldInfo _cachedCameraField;      // Camera-typed (legacy probe path)

        // KSP 1.12.5 path: KerbalPortrait.crewMember (Kerbal wrapper) → Kerbal.avatarTexture
        // (RenderTexture). Cached after the first successful resolve so subsequent ticks
        // are a couple of GetValue calls instead of a full reflection walk.
        private PropertyInfo _cachedKerbalProperty;     // KerbalPortrait → Kerbal
        private FieldInfo _cachedAvatarTextureField;    // Kerbal → RenderTexture
        private FieldInfo _cachedKerbalCamField;        // Kerbal → Camera (targetTexture fallback)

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
        private bool _loggedCrewMemberResolved;
        private bool _loggedNoCrewMember;
        private string _resolvedListField;
        private string _resolvedTextureField;
        private string _resolvedCrewField;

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

            int total = 0, captured = 0, alreadyCached = 0, missingTexture = 0, noCrew = 0;
            foreach (var p in portraits)
            {
                if (p == null) continue;
                total++;

                var crew = GetCrewMember(p);
                if (crew == null)
                {
                    noCrew++;
                    if (!_loggedNoCrewMember)
                    {
                        // First time we hit a portrait whose crew lookup failed: dump
                        // the actual type and members so future debugging doesn't need
                        // a code change. The portrait list itself resolved fine, so the
                        // failure is purely on the per-entry crew probe.
                        var members = DescribeMembers(p.GetType());
                        Debug.LogWarning(
                            $"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                            $"could not resolve a ProtoCrewMember on portrait of type " +
                            $"{p.GetType().FullName}. Members: {members}");
                        _loggedNoCrewMember = true;
                    }
                    continue;
                }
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
            if (total != _lastScanPortraitCount || captured > 0 || missingTexture > 0 || noCrew > 0)
            {
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} PortraitCapture scan: " +
                    $"total={total}, cached={alreadyCached}, captured={captured}, " +
                    $"no-crew={noCrew}, missing-rt={missingTexture} (list field: {_resolvedListField})");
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

        private ProtoCrewMember GetCrewMember(object portrait)
        {
            // KSP 1.12.5 ground-truth (verified by reflecting on Assembly-CSharp.dll):
            //   KerbalPortrait.crewMember -> Kerbal              (the GameObject wrapper, NOT a ProtoCrewMember!)
            //   KerbalPortrait.crewPcm    -> ProtoCrewMember     (this is what we actually want)
            //   Kerbal.protoCrewMember    -> ProtoCrewMember     (the wrapper's PCM, indirect path)
            //
            // The earlier implementation probed for a 'crewMember' field/property of type
            // ProtoCrewMember, which silently returned null on every portrait because in
            // 1.12.5 that property's type is Kerbal. We now check ProtoCrewMember-typed
            // members directly first (covers crewPcm), then walk through Kerbal-shaped
            // wrappers as a fallback for cross-version safety.
            var t = portrait.GetType();

            // Fast path: any property/field on the portrait that's directly a ProtoCrewMember.
            foreach (var pname in new[] { "crewPcm", "ProtoCrewMember", "protoCrewMember" })
            {
                var p = t.GetProperty(pname, ReflectFlags);
                if (p != null && typeof(ProtoCrewMember).IsAssignableFrom(p.PropertyType) &&
                    p.GetValue(portrait, null) is ProtoCrewMember pcmP)
                {
                    LogCrewResolved($"{pname} (ProtoCrewMember property)");
                    return pcmP;
                }
                var f = t.GetField(pname, ReflectFlags);
                if (f != null && typeof(ProtoCrewMember).IsAssignableFrom(f.FieldType) &&
                    f.GetValue(portrait) is ProtoCrewMember pcmF)
                {
                    LogCrewResolved($"{pname} (ProtoCrewMember field)");
                    return pcmF;
                }
            }

            // Indirect path: walk through Kerbal-like wrappers (KerbalPortrait.crewMember
            // is a Kerbal in 1.12.5; the Kerbal exposes its ProtoCrewMember).
            foreach (var pname in new[] { "crewMember", "kerbal" })
            {
                object kerbalLike = null;
                var prop = t.GetProperty(pname, ReflectFlags);
                if (prop != null) kerbalLike = prop.GetValue(portrait, null);
                if (kerbalLike == null)
                {
                    var field = t.GetField(pname, ReflectFlags);
                    if (field != null) kerbalLike = field.GetValue(portrait);
                }
                if (kerbalLike == null) continue;
                if (kerbalLike is ProtoCrewMember direct)
                {
                    LogCrewResolved($"{pname} (direct ProtoCrewMember)");
                    return direct;
                }

                var kt = kerbalLike.GetType();
                foreach (var inner in new[] { "protoCrewMember", "ProtoCrewMember" })
                {
                    var ip = kt.GetProperty(inner, ReflectFlags);
                    if (ip != null && ip.GetValue(kerbalLike, null) is ProtoCrewMember chainedP)
                    {
                        LogCrewResolved($"{pname}.{inner} (chained ProtoCrewMember property)");
                        return chainedP;
                    }
                    var ifx = kt.GetField(inner, ReflectFlags);
                    if (ifx != null && ifx.GetValue(kerbalLike) is ProtoCrewMember chainedF)
                    {
                        LogCrewResolved($"{pname}.{inner} (chained ProtoCrewMember field)");
                        return chainedF;
                    }
                }
            }
            return null;
        }

        private void LogCrewResolved(string via)
        {
            if (_loggedCrewMemberResolved) return;
            _resolvedCrewField = via;
            Debug.Log($"{KSPEVHPlugin.LogPrefix} PortraitCapture: " +
                      $"crew member resolved via {_resolvedCrewField}");
            _loggedCrewMemberResolved = true;
        }

        // ----------------------------------------------------------------

        /// <summary>
        /// Forces the kerbal's portrait camera to render synchronously so the
        /// RenderTexture is freshly populated before ReadPixels runs against it.
        /// This is necessary because <c>avatarTexture</c> is allocated up front
        /// but the IVA camera doesn't always draw into it on the same frame
        /// our 3-second poll fires - leading to all-blank captures (byte-identical
        /// 939-byte PNGs of zeroed pixels) on the original implementation.
        ///
        /// Best-effort: any exception is logged and swallowed so the capture
        /// can still proceed (worst case we get the previous frame's content,
        /// which is better than crashing the tick).
        /// </summary>
        private void ForceKerbalCamRender(object portrait)
        {
            try
            {
                // Resolve the Kerbal wrapper. Reuse the cached property set by
                // ResolveRenderTexture so we don't repeat the reflection walk.
                if (_cachedKerbalProperty == null) return;
                var kerbal = _cachedKerbalProperty.GetValue(portrait, null);
                if (kerbal == null) return;

                // Find the camera. Prefer the cached field; fall back to a
                // direct probe if the texture path was the avatarTexture (in
                // which case _cachedKerbalCamField may still be null because
                // the avatar-texture branch took precedence in ResolveRenderTexture).
                Camera cam = null;
                if (_cachedKerbalCamField != null)
                {
                    cam = _cachedKerbalCamField.GetValue(kerbal) as Camera;
                }
                if (cam == null)
                {
                    var camField = kerbal.GetType().GetField("kerbalCam", ReflectFlags);
                    if (camField != null && typeof(Camera).IsAssignableFrom(camField.FieldType))
                    {
                        cam = camField.GetValue(kerbal) as Camera;
                        // Don't cache here - that's ResolveRenderTexture's job and
                        // it tracks the "resolved via" string. Just use it locally.
                    }
                }

                if (cam != null && cam.targetTexture != null)
                {
                    cam.Render();
                }
            }
            catch (Exception ex)
            {
                // Render() can throw if the camera is in an unusual state during
                // scene transitions. Log once-per-failure-shape and continue with
                // whatever's currently in the RT - that's still better than failing
                // the whole capture.
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} PortraitCapture.ForceKerbalCamRender: " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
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

                // Force a fresh render before reading. The avatarTexture exists and
                // has dimensions, but the IVA camera doesn't necessarily draw into
                // it on every frame - in initial captures we observed all six kerbals
                // producing byte-identical 939-byte PNGs, indicating a zeroed/stale RT
                // at read time. Calling Camera.Render() synchronously executes the
                // camera's frame so the RT contains this kerbal's actual portrait
                // before ReadPixels samples it.
                ForceKerbalCamRender(portrait);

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
            // KSP 1.12.5 ground-truth (verified by reflecting on Assembly-CSharp.dll):
            //   KerbalPortrait.crewMember -> Kerbal              (GameObject wrapper)
            //   Kerbal.avatarTexture      -> RenderTexture       (the live IVA-camera output)
            //   Kerbal.kerbalCam          -> Camera              (its targetTexture == avatarTexture)
            //
            // KerbalPortrait itself does NOT expose a RenderTexture or Camera field. It
            // owns a 'portrait' (UnityEngine.UI.RawImage) whose .texture is the Kerbal's
            // avatarTexture. So the canonical capture path goes through crewMember (Kerbal)
            // → avatarTexture, with kerbalCam.targetTexture as a fallback.

            // Fast path: cached resolution from a prior successful tick.
            if (_cachedKerbalProperty != null && _cachedAvatarTextureField != null)
            {
                var kerbalCached = _cachedKerbalProperty.GetValue(portrait, null);
                if (kerbalCached != null &&
                    _cachedAvatarTextureField.GetValue(kerbalCached) is RenderTexture rtCached &&
                    rtCached.width > 0)
                    return rtCached;
            }
            if (_cachedKerbalProperty != null && _cachedKerbalCamField != null)
            {
                var kerbalCached = _cachedKerbalProperty.GetValue(portrait, null);
                if (kerbalCached != null &&
                    _cachedKerbalCamField.GetValue(kerbalCached) is Camera camCached &&
                    camCached.targetTexture != null && camCached.targetTexture.width > 0)
                    return camCached.targetTexture;
            }

            var t = portrait.GetType();

            // Walk through KerbalPortrait.crewMember (Kerbal) → avatarTexture / kerbalCam.
            foreach (var pname in new[] { "crewMember", "kerbal" })
            {
                var prop = t.GetProperty(pname, ReflectFlags);
                if (prop == null) continue;
                var kerbal = prop.GetValue(portrait, null);
                if (kerbal == null) continue;

                var kt = kerbal.GetType();

                // Try the direct RenderTexture field first (Kerbal.avatarTexture).
                var avField = kt.GetField("avatarTexture", ReflectFlags);
                if (avField != null && typeof(RenderTexture).IsAssignableFrom(avField.FieldType) &&
                    avField.GetValue(kerbal) is RenderTexture rt && rt.width > 0)
                {
                    _cachedKerbalProperty = prop;
                    _cachedAvatarTextureField = avField;
                    _resolvedTextureField = $"{pname}.avatarTexture (Kerbal RenderTexture)";
                    return rt;
                }

                // Fallback: kerbalCam.targetTexture.
                var camField = kt.GetField("kerbalCam", ReflectFlags);
                if (camField != null && typeof(Camera).IsAssignableFrom(camField.FieldType) &&
                    camField.GetValue(kerbal) is Camera cam &&
                    cam.targetTexture != null && cam.targetTexture.width > 0)
                {
                    _cachedKerbalProperty = prop;
                    _cachedKerbalCamField = camField;
                    _resolvedTextureField = $"{pname}.kerbalCam.targetTexture (Camera)";
                    return cam.targetTexture;
                }
            }

            // Last-resort backward-compat probes: any RenderTexture-typed field, or any
            // Camera-typed field, directly on the portrait. Kept for cross-version safety
            // even though KSP 1.12.5 doesn't expose textures this way.
            foreach (var fname in PortraitTextureFields)
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f != null && typeof(RenderTexture).IsAssignableFrom(f.FieldType) &&
                    f.GetValue(portrait) is RenderTexture rt2 && rt2.width > 0)
                {
                    _cachedTextureField = f;
                    _resolvedTextureField = fname + " (RenderTexture field, fallback)";
                    return rt2;
                }
            }
            foreach (var fname in PortraitCameraFields)
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f != null && typeof(Camera).IsAssignableFrom(f.FieldType) &&
                    f.GetValue(portrait) is Camera cam2 &&
                    cam2.targetTexture != null && cam2.targetTexture.width > 0)
                {
                    _cachedCameraField = f;
                    _resolvedTextureField = fname + ".targetTexture (Camera field, fallback)";
                    return cam2.targetTexture;
                }
            }

            return null;
        }
    }
}
