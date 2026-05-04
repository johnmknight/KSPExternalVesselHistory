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

        public PortraitCapture(Settings settings, JournalStore store)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _store = store ?? throw new ArgumentNullException(nameof(store));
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
            if (string.IsNullOrEmpty(_store.CurrentSave)) return;

            try { ScanGallery(); }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} PortraitCapture.ScanGallery: " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------

        private void ScanGallery()
        {
            var gallery = KerbalPortraitGallery.Instance;
            if (gallery == null) return;

            // Different KSP point releases expose the portrait list under
            // different names. Try the well-known ones in order.
            var portraits = GetPortraitList(gallery);
            if (portraits == null) return;

            foreach (var p in portraits)
            {
                if (p == null) continue;
                var crew = GetCrewMember(p);
                if (crew == null) continue;
                string name = crew.name;
                if (string.IsNullOrEmpty(name)) continue;

                string path = _store.GetKerbalPortraitPath(name);
                if (path == null) continue;
                if (File.Exists(path)) continue;

                CaptureOne(p, name, path);
            }
        }

        private System.Collections.IEnumerable GetPortraitList(KerbalPortraitGallery gallery)
        {
            // Common access pattern: gallery.Portraits (List<KerbalPortrait>).
            // If absent, gallery.AllActivePortraits or gallery.activePortraits.
            var t = gallery.GetType();
            foreach (var fname in new[] { "Portraits", "ActivePortraits", "activePortraits", "portraits" })
            {
                var f = t.GetField(fname, ReflectFlags);
                if (f != null && f.GetValue(gallery) is System.Collections.IEnumerable list1) return list1;
                var p = t.GetProperty(fname, ReflectFlags);
                if (p != null && p.GetValue(gallery, null) is System.Collections.IEnumerable list2) return list2;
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

        private void CaptureOne(object portrait, string name, string path)
        {
            try
            {
                RenderTexture rt = ResolveRenderTexture(portrait);
                if (rt == null) return;
                if (rt.width <= 0 || rt.height <= 0) return;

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

                if (png == null || png.Length == 0) return;

                File.WriteAllBytes(path, png);
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} Captured portrait for '{name}' " +
                    $"({rt.width}x{rt.height}, {png.Length} bytes) → {path}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} CaptureOne('{name}') failed: " +
                    $"{ex.GetType().Name}: {ex.Message}");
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
                        return cam.targetTexture;
                    }
                }
            }

            return null;
        }
    }
}
