using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KSPEVH.History;
using UnityEngine;

namespace KSPEVH.Http
{
    /// <summary>
    /// In-plugin HTTP server. Mirrors KSPEVU's pattern of an embedded
    /// <see cref="HttpListener"/> that exposes a small fixed route set
    /// — but here the routes are journal queries, plus a Server-Sent
    /// Events <c>/stream</c> endpoint for live event push to a browser
    /// dashboard.
    ///
    /// All bulky reads (per-vessel and per-kerbal full timelines) go
    /// through HTTP rather than MQTT, since MQTT retained messages
    /// would have to fit in broker memory and chunking would
    /// complicate consumers. HTTP gives us range queries, pagination,
    /// streaming, and CORS for browser dashboards for free.
    ///
    /// Routes:
    /// <list type="bullet">
    ///   <item><c>GET /</c> — bundled test page (WebRoot/index.html)</item>
    ///   <item><c>GET /health</c></item>
    ///   <item><c>GET /vessels.json</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;/events?limit=N</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;/events.jsonl</c></item>
    ///   <item><c>GET /kerbals.json</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;/events?limit=N</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;/events.jsonl</c></item>
    ///   <item><c>GET /stream</c> — Server-Sent Events</item>
    /// </list>
    /// </summary>
    public class HistoryServer
    {
        private readonly Settings _settings;
        private readonly JournalStore _store;
        private readonly DateTime _startedAt = DateTime.UtcNow;

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _loop;

        // SSE subscribers. Each holds its HttpListenerContext open;
        // Push() writes one frame per event to every subscriber's
        // OutputStream. Lock guards add/remove during fan-out.
        private readonly object _subsLock = new object();
        private readonly List<SseSubscriber> _subs = new List<SseSubscriber>();

        /// <summary>
        /// Optional callback that <c>/health</c> calls to report MQTT
        /// connection state. Plugin wires this to
        /// <c>() =&gt; _bridge.IsConnected</c> so we don't take a hard
        /// dependency on <c>MqttBridge</c> from this class.
        /// </summary>
        public Func<bool> MqttConnectionProbe { get; set; }

        public HistoryServer(Settings settings, JournalStore store)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// Begin accepting requests. Idempotent — calling twice is
        /// safe. Failures (port in use, etc.) are logged and the
        /// server stays in a "not started" state; the rest of the
        /// plugin keeps working.
        /// </summary>
        public void Start()
        {
            if (_listener != null) return;

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://+:{_settings.HttpPort}/");

            try
            {
                _listener.Start();
                _cts = new CancellationTokenSource();
                _loop = Task.Run(() => AcceptLoop(_cts.Token));
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer listening on " +
                    $"http://+:{_settings.HttpPort}/  (test page at /  · SSE at /stream)");
            }
            catch (HttpListenerException ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer failed to start on " +
                    $"port {_settings.HttpPort}: {ex.Message}. " +
                    "If you see 'access denied', try a port above 1024 or " +
                    "run with elevated privileges (not recommended).");
                _listener = null;
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer.Start failed: {ex.Message}");
                _listener = null;
            }
        }

        /// <summary>Stop the listener and join the accept loop. Idempotent.</summary>
        public void Stop()
        {
            if (_listener == null) return;
            try
            {
                _cts?.Cancel();
                CloseAllSubscribers();
                _listener.Stop();
                _listener.Close();
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer.Stop: {ex.Message}");
            }
            finally
            {
                _listener = null;
                _cts = null;
                _loop = null;
            }
        }

        /// <summary>Number of connected SSE subscribers, surfaced via /health.</summary>
        public int SubscriberCount
        {
            get { lock (_subsLock) return _subs.Count; }
        }

        /// <summary>
        /// Push a new event to every connected SSE client. Called by
        /// <see cref="EventTracker"/> right after <see cref="JournalStore.Append"/>
        /// so live subscribers see the same event that was persisted.
        /// Subscribers whose connection is broken are pruned in-place.
        /// </summary>
        public void Push(EventEntry entry)
        {
            if (entry == null) return;
            byte[] bytes;
            try
            {
                string payload = _store.ToJson(entry, indented: false);
                string frame = "data: " + payload + "\n\n";
                bytes = Encoding.UTF8.GetBytes(frame);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer.Push serialise failed: {ex.Message}");
                return;
            }

            List<SseSubscriber> dead = null;
            lock (_subsLock)
            {
                foreach (var sub in _subs)
                {
                    try
                    {
                        sub.Stream.Write(bytes, 0, bytes.Length);
                        sub.Stream.Flush();
                    }
                    catch
                    {
                        if (dead == null) dead = new List<SseSubscriber>();
                        dead.Add(sub);
                    }
                }
                if (dead != null)
                {
                    foreach (var d in dead)
                    {
                        _subs.Remove(d);
                        try { d.Context.Response.Close(); } catch { }
                    }
                }
            }
        }

        // ----------------------------------------------------------------

        private async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => HandleRequest(ctx));
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            try
            {
                string rawPath = ctx.Request.Url?.AbsolutePath ?? "/";
                string path = Uri.UnescapeDataString(rawPath);

                // CORS — plugin runs on the user's own machine, attack
                // surface is minimal, and this is a development tool first.
                ctx.Response.Headers.Add("Access-Control-Allow-Origin", "*");
                ctx.Response.Headers.Add("Cache-Control", "no-cache");

                if (path == "/" || path == "/index.html")
                {
                    ServeIndex(ctx);
                    return;
                }

                if (path == "/stream")
                {
                    BeginSseStream(ctx);
                    return;
                }

                if (path == "/saves.json")
                {
                    Reply(ctx, 200, "application/json", _store.ToJson(_store.ListSaves()));
                    return;
                }

                // Optional /save/<name>/ prefix selects a specific save.
                // Without prefix we use the active save (or null = empty).
                string saveFolder = null;
                if (path.StartsWith("/save/"))
                {
                    int second = path.IndexOf('/', 6);
                    if (second < 0)
                    {
                        // /save/<name> with no trailing slash → describe the save itself
                        string name = path.Substring(6);
                        var idx = _store.ReadIndex(name);
                        if (idx == null)
                            Reply(ctx, 404, "application/json", $"{{\"error\":\"not_found\",\"save\":\"{JsonEscape(name)}\"}}");
                        else
                            Reply(ctx, 200, "application/json", _store.ToJson(idx));
                        return;
                    }
                    saveFolder = path.Substring(6, second - 6);
                    path = path.Substring(second);    // strip "/save/<name>"
                }

                if (path == "/health")
                {
                    ServeHealth(ctx, saveFolder);
                    return;
                }

                if (path == "/vessels.json")
                {
                    int? branch = ParseBranch(ctx);
                    var list = _store.ListVessels(saveFolder);
                    Reply(ctx, 200, "application/json", _store.ToJson(list));
                    return;
                }

                if (path == "/kerbals.json")
                {
                    var list = _store.ListKerbals(saveFolder);
                    Reply(ctx, 200, "application/json", _store.ToJson(list));
                    return;
                }

                if (path.StartsWith("/vessel/"))
                {
                    HandleVesselRoute(ctx, path, saveFolder);
                    return;
                }

                if (path.StartsWith("/kerbal/"))
                {
                    HandleKerbalRoute(ctx, path, saveFolder);
                    return;
                }

                // Static file fallback — any path that didn't match a JSON
                // route gets resolved against WebRoot/. Lets us add new
                // pages (career.html, etc.) by dropping the file in.
                if (TryServeStaticFile(ctx, path)) return;

                Reply(ctx, 404, "application/json",
                    $"{{\"error\":\"not_found\",\"path\":\"{JsonEscape(path)}\"}}");
            }
            catch (Exception ex)
            {
                // Full ToString includes InnerException + stack trace, which
                // we need to diagnose static-cctor failures (TypeInitializationException
                // hides the real cause in InnerException).
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer.HandleRequest failed: {ex}");
                try { ctx.Response.StatusCode = 500; ctx.Response.OutputStream.Close(); } catch { }
            }
        }

        // ----------------------------------------------------------------
        // Route handlers
        // ----------------------------------------------------------------

        private void ServeIndex(HttpListenerContext ctx)
        {
            string indexPath = ResolveWebRootIndex();
            if (indexPath != null && File.Exists(indexPath))
            {
                byte[] bytes = File.ReadAllBytes(indexPath);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                using (var os = ctx.Response.OutputStream) os.Write(bytes, 0, bytes.Length);
                return;
            }

            // Fallback minimal page so /health and the JSON routes are
            // still discoverable when WebRoot/index.html is missing.
            string fallback =
                "<!doctype html><meta charset=utf-8><title>KSPEVH</title>" +
                "<style>body{font-family:system-ui;background:#0b0f14;color:#e2e8f0;padding:2em}a{color:#0ea5e9}</style>" +
                "<h1>KSPEVH HistoryServer</h1>" +
                "<p>The bundled test page (<code>WebRoot/index.html</code>) was not found.</p>" +
                "<p>JSON routes still work:</p><ul>" +
                "<li><a href='/health'>/health</a></li>" +
                "<li><a href='/vessels.json'>/vessels.json</a></li>" +
                "<li><a href='/kerbals.json'>/kerbals.json</a></li>" +
                "<li><code>/stream</code> (Server-Sent Events)</li>" +
                "</ul>";
            Reply(ctx, 200, "text/html; charset=utf-8", fallback);
        }

        private void ServeHealth(HttpListenerContext ctx, string saveFolder)
        {
            var stats = _store.GetStats(saveFolder);
            string save = saveFolder ?? _store.CurrentSave;
            var payload = new HealthPayload
            {
                name = "KSPEVH",
                version = KSPEVHPlugin.Version,
                status = "ok",
                uptimeSeconds = (int)(DateTime.UtcNow - _startedAt).TotalSeconds,
                mqttConnected = MqttConnectionProbe?.Invoke() ?? false,
                currentSave = save,
                currentBranch = (save != null && save == _store.CurrentSave)
                    ? _store.CurrentBranch
                    : (_store.ReadIndex(save)?.currentBranch ?? -1),
                vesselsTracked = stats.vesselsTracked,
                kerbalsTracked = stats.kerbalsTracked,
                sseSubscribers = SubscriberCount,
            };
            Reply(ctx, 200, "application/json", _store.ToJson(payload));
        }

        private void HandleVesselRoute(HttpListenerContext ctx, string path, string saveFolder)
        {
            // /vessel/<pid>             → snapshot
            // /vessel/<pid>/events      → recent N (JSON array, ?branch=N filter, ?limit=N)
            // /vessel/<pid>/events.jsonl → raw JSONL stream (all branches)
            string[] parts = path.TrimStart('/').Split('/');
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[1]))
            {
                Reply(ctx, 400, "application/json", "{\"error\":\"missing_pid\"}");
                return;
            }
            string pid = parts[1];
            string sub = parts.Length >= 3 ? parts[2] : "";

            if (sub == "")
            {
                string json = _store.ReadVesselSnapshotJson(pid, saveFolder);
                if (json == null)
                {
                    Reply(ctx, 404, "application/json",
                        $"{{\"error\":\"not_found\",\"pid\":\"{JsonEscape(pid)}\"}}");
                    return;
                }
                Reply(ctx, 200, "application/json", json);
                return;
            }

            if (sub == "events")
            {
                int limit = ParseLimit(ctx, _settings.RecentEventsCount);
                int? branch = ParseBranch(ctx);
                var events = _store.ReadVesselEvents(pid, limit, saveFolder, branch);
                Reply(ctx, 200, "application/json", _store.ToJson(events));
                return;
            }

            if (sub == "events.jsonl")
            {
                string fp = _store.GetVesselEventsPath(pid, saveFolder);
                if (fp == null)
                {
                    Reply(ctx, 404, "application/x-ndjson", "");
                    return;
                }
                StreamFile(ctx, fp, "application/x-ndjson");
                return;
            }

            Reply(ctx, 404, "application/json",
                $"{{\"error\":\"not_found\",\"path\":\"{JsonEscape(path)}\"}}");
        }

        private void HandleKerbalRoute(HttpListenerContext ctx, string path, string saveFolder)
        {
            // /kerbal/<name>             → snapshot
            // /kerbal/<name>/events      → recent N
            // /kerbal/<name>/events.jsonl → raw JSONL stream
            // /kerbal/<name>/full         → server-side join of own log + each
            //                               served vessel's slice (UT-ordered)
            string[] parts = path.TrimStart('/').Split('/');
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[1]))
            {
                Reply(ctx, 400, "application/json", "{\"error\":\"missing_name\"}");
                return;
            }
            string name = parts[1];
            string sub = parts.Length >= 3 ? parts[2] : "";

            if (sub == "")
            {
                string json = _store.ReadKerbalSnapshotJson(name, saveFolder);
                if (json == null)
                {
                    Reply(ctx, 404, "application/json",
                        $"{{\"error\":\"not_found\",\"name\":\"{JsonEscape(name)}\"}}");
                    return;
                }
                Reply(ctx, 200, "application/json", json);
                return;
            }

            if (sub == "events")
            {
                int limit = ParseLimit(ctx, _settings.RecentEventsCount);
                int? branch = ParseBranch(ctx);
                var events = _store.ReadKerbalEvents(name, limit, saveFolder, branch);
                Reply(ctx, 200, "application/json", _store.ToJson(events));
                return;
            }

            if (sub == "events.jsonl")
            {
                string fp = _store.GetKerbalEventsPath(name, saveFolder);
                if (fp == null)
                {
                    Reply(ctx, 404, "application/x-ndjson", "");
                    return;
                }
                StreamFile(ctx, fp, "application/x-ndjson");
                return;
            }

            if (sub == "full")
            {
                int? branch = ParseBranch(ctx);
                var combined = _store.ReadKerbalFullCareer(name, saveFolder, branch);
                Reply(ctx, 200, "application/json", _store.ToJson(combined));
                return;
            }

            if (sub == "portrait.png" || sub == "portrait")
            {
                ServeKerbalPortrait(ctx, name, saveFolder);
                return;
            }

            Reply(ctx, 404, "application/json",
                $"{{\"error\":\"not_found\",\"path\":\"{JsonEscape(path)}\"}}");
        }

        // --------------------------------------------------------------------
        // Portrait serving — real captured PNG if cached, bundled fallback
        // (WebRoot/img/no-portrait.svg) otherwise. Server-side fallback so the
        // client <img> never fires onerror.
        // --------------------------------------------------------------------

        private void ServeKerbalPortrait(HttpListenerContext ctx, string name, string saveFolder)
        {
            string path = _store.GetKerbalPortraitPath(name, saveFolder);
            if (path != null && File.Exists(path))
            {
                StreamFile(ctx, path, "image/png");
                return;
            }

            string fallback = ResolveWebRootAsset("img", "no-portrait.svg");
            if (fallback != null && File.Exists(fallback))
            {
                StreamFile(ctx, fallback, "image/svg+xml");
                return;
            }

            // Last-resort builtin SVG so the route still returns something
            // displayable even if the bundled asset is missing.
            byte[] svg = Encoding.UTF8.GetBytes(BuiltinNoPortraitSvg);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "image/svg+xml";
            ctx.Response.ContentLength64 = svg.Length;
            using (var os = ctx.Response.OutputStream) os.Write(svg, 0, svg.Length);
        }

        private static string ResolveWebRootAsset(params string[] segments)
        {
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            string modDir = Path.GetDirectoryName(dllDir) ?? dllDir;
            string root = Path.Combine(modDir, "WebRoot");
            foreach (var seg in segments) root = Path.Combine(root, seg);
            return root;
        }

        /// <summary>
        /// Serve any path that maps to an existing file under WebRoot/.
        /// Returns true if served (200), false if no matching file (caller
        /// should 404). Rejects path-traversal attempts.
        /// </summary>
        private bool TryServeStaticFile(HttpListenerContext ctx, string path)
        {
            if (string.IsNullOrEmpty(path) || path == "/") return false;
            string rel = path.TrimStart('/');
            if (rel.Contains("..")) return false;

            string webRoot = ResolveWebRootAsset();
            if (string.IsNullOrEmpty(webRoot) || !Directory.Exists(webRoot)) return false;

            string full = Path.Combine(webRoot, rel.Replace('/', Path.DirectorySeparatorChar));

            // Defence-in-depth: confirm the resolved file is actually under
            // webRoot, not somewhere else via a symlink or odd separator.
            string fullCanonical, rootCanonical;
            try
            {
                fullCanonical = Path.GetFullPath(full);
                rootCanonical = Path.GetFullPath(webRoot);
            }
            catch { return false; }
            if (!fullCanonical.StartsWith(rootCanonical, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!File.Exists(fullCanonical)) return false;

            StreamFile(ctx, fullCanonical, MimeTypeFor(fullCanonical));
            return true;
        }

        private static string MimeTypeFor(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".html":
                case ".htm":   return "text/html; charset=utf-8";
                case ".css":   return "text/css; charset=utf-8";
                case ".js":    return "application/javascript; charset=utf-8";
                case ".json":  return "application/json";
                case ".png":   return "image/png";
                case ".jpg":
                case ".jpeg":  return "image/jpeg";
                case ".gif":   return "image/gif";
                case ".svg":   return "image/svg+xml";
                case ".ico":   return "image/x-icon";
                case ".woff":  return "font/woff";
                case ".woff2": return "font/woff2";
                case ".txt":   return "text/plain; charset=utf-8";
                default:       return "application/octet-stream";
            }
        }

        // Embedded fallback. Matches the prototype's NO_PHOTO_SVG so the
        // missing-portrait look is consistent regardless of whether
        // WebRoot/img/no-portrait.svg shipped.
        private const string BuiltinNoPortraitSvg =
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 100 100'>" +
              "<defs>" +
                "<pattern id='hatch' width='6' height='6' patternUnits='userSpaceOnUse'>" +
                  "<path d='M-1,1 l2,-2 M0,6 l6,-6 M5,7 l2,-2' stroke='#1c2330' stroke-width='1'/>" +
                "</pattern>" +
              "</defs>" +
              "<rect width='100' height='100' fill='#0a0e13'/>" +
              "<rect width='100' height='100' fill='url(#hatch)'/>" +
              "<circle cx='50' cy='38' r='15' fill='#1c2330'/>" +
              "<path d='M 22 100 C 22 70, 78 70, 78 100 Z' fill='#1c2330'/>" +
              "<text x='50' y='90' fill='#4a5564' font-family='monospace' " +
                  "font-size='6' text-anchor='middle' letter-spacing='0.5'>NO IMAGE</text>" +
            "</svg>";

        private static int? ParseBranch(HttpListenerContext ctx)
        {
            string v = ctx.Request.QueryString.Get("branch");
            if (string.IsNullOrEmpty(v)) return null;
            if (v == "all") return null;
            if (int.TryParse(v, out int n)) return n;
            return null;
        }

        // ----------------------------------------------------------------
        // SSE
        // ----------------------------------------------------------------

        private void BeginSseStream(HttpListenerContext ctx)
        {
            try
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.Headers.Add("Cache-Control", "no-cache");
                ctx.Response.Headers.Add("Connection", "keep-alive");
                ctx.Response.SendChunked = true;

                // Initial comment frame so the browser confirms the
                // connection without needing a real event. Also
                // doubles as a useful "did the SSE plumbing work"
                // signal in the test page.
                string hello = $": kspevh stream open at {DateTime.UtcNow:o}\n\n";
                byte[] helloBytes = Encoding.UTF8.GetBytes(hello);
                ctx.Response.OutputStream.Write(helloBytes, 0, helloBytes.Length);
                ctx.Response.OutputStream.Flush();

                var sub = new SseSubscriber
                {
                    Context = ctx,
                    Stream = ctx.Response.OutputStream,
                };
                lock (_subsLock) _subs.Add(sub);

                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} SSE subscriber added " +
                    $"(now {SubscriberCount})");

                // Don't close ctx — the connection stays open until
                // the client disconnects, at which point Push() detects
                // a write failure and prunes this subscriber.
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} BeginSseStream: {ex.Message}");
                try { ctx.Response.Close(); } catch { }
            }
        }

        private void CloseAllSubscribers()
        {
            lock (_subsLock)
            {
                foreach (var s in _subs)
                {
                    try { s.Context.Response.Close(); } catch { }
                }
                _subs.Clear();
            }
        }

        // ----------------------------------------------------------------
        // Helpers
        // ----------------------------------------------------------------

        private static int ParseLimit(HttpListenerContext ctx, int defaultLimit)
        {
            string v = ctx.Request.QueryString.Get("limit");
            if (int.TryParse(v, out int n) && n > 0 && n <= 10000) return n;
            return defaultLimit;
        }

        private static string ResolveWebRootIndex()
        {
            // The DLL lives at GameData/KSPEVH/Plugins/KSPEVH.dll;
            // bundled WebRoot sits next to the Plugins directory at
            // GameData/KSPEVH/WebRoot/.
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            string modDir = Path.GetDirectoryName(dllDir) ?? dllDir;
            return Path.Combine(modDir, "WebRoot", "index.html");
        }

        private void StreamFile(HttpListenerContext ctx, string path, string contentType)
        {
            try
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = contentType;
                ctx.Response.SendChunked = true;
                using (var fs = File.OpenRead(path))
                using (var os = ctx.Response.OutputStream)
                {
                    byte[] buf = new byte[16 * 1024];
                    int read;
                    while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                        os.Write(buf, 0, read);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} StreamFile({path}): " +
                    $"{ex.GetType().Name}: {ex.Message}");
                try { ctx.Response.OutputStream.Close(); } catch { }
            }
        }

        private static void Reply(HttpListenerContext ctx, int status, string contentType, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            using (var os = ctx.Response.OutputStream)
                os.Write(bytes, 0, bytes.Length);
        }

        private static string JsonEscape(string s)
        {
            // Just enough escaping for embedding inline in 404 bodies.
            // Real responses always go through JournalStore.ToJson.
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        // ----------------------------------------------------------------

        private class SseSubscriber
        {
            public HttpListenerContext Context;
            public Stream Stream;
        }

        [Serializable]
        private class HealthPayload
        {
            public string name;
            public string version;
            public string status;
            public int uptimeSeconds;
            public bool mqttConnected;
            public string currentSave;     // null until a save is loaded
            public int currentBranch;      // -1 if no save
            public int vesselsTracked;
            public int kerbalsTracked;
            public int sseSubscribers;
        }
    }
}
