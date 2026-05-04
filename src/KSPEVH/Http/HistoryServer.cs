using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KSPEVH.History;
using UnityEngine;

namespace KSPEVH.Http
{
    /// <summary>
    /// Tiny HTTP server that exposes the journal store to external
    /// consumers. Mirrors KSPEVU's pattern: an in-plugin
    /// <see cref="HttpListener"/> on a configured port, routing a
    /// fixed set of paths.
    ///
    /// All bulky reads (per-vessel and per-kerbal full timelines)
    /// go through HTTP rather than MQTT, since MQTT retained
    /// messages would have to fit in broker memory and chunking
    /// would complicate consumers. HTTP gives us range queries,
    /// pagination, and streaming for free.
    ///
    /// Routes (subject to change as the project matures; this
    /// skeleton stubs them out):
    /// <list type="bullet">
    ///   <item><c>GET /vessels.json</c></item>
    ///   <item><c>GET /kerbals.json</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;/history.json</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;/history.jsonl</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;/snapshot.json</c></item>
    ///   <item><c>GET /vessel/&lt;pid&gt;/lineage.json</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;/history.json</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;/history.jsonl</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;/snapshot.json</c></item>
    ///   <item><c>GET /kerbal/&lt;name&gt;/career.json</c></item>
    /// </list>
    /// </summary>
    public class HistoryServer
    {
        private readonly Settings _settings;
        private readonly JournalStore _store;

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _loop;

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
                    $"http://+:{_settings.HttpPort}/");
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
                    // Listener was stopped underneath us; exit cleanly.
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                // Fire-and-forget: don't block the accept loop on a
                // single request.
                _ = Task.Run(() => HandleRequest(ctx));
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";

                // Skeleton routing - real implementations come in
                // follow-up sessions. The shape of the response is
                // fixed here so consumers can write against it now.
                if (path == "/vessels.json")
                {
                    Reply(ctx, 200, "application/json",
                        $"{{\"status\":\"stub\",\"path\":\"{path}\",\"vessels\":[]}}");
                }
                else if (path == "/kerbals.json")
                {
                    Reply(ctx, 200, "application/json",
                        $"{{\"status\":\"stub\",\"path\":\"{path}\",\"kerbals\":[]}}");
                }
                else if (path.StartsWith("/vessel/") || path.StartsWith("/kerbal/"))
                {
                    Reply(ctx, 200, "application/json",
                        $"{{\"status\":\"stub\",\"path\":\"{path}\",\"events\":[]}}");
                }
                else if (path == "/" || path == "/health")
                {
                    Reply(ctx, 200, "application/json",
                        $"{{\"name\":\"KSPEVH\",\"version\":\"{KSPEVHPlugin.Version}\",\"status\":\"ok\"}}");
                }
                else
                {
                    Reply(ctx, 404, "application/json",
                        $"{{\"error\":\"not_found\",\"path\":\"{path}\"}}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} HistoryServer.HandleRequest failed: " +
                    $"{ex.GetType().Name}: {ex.Message}");
                try { ctx.Response.StatusCode = 500; ctx.Response.OutputStream.Close(); } catch { }
            }
        }

        private void Reply(HttpListenerContext ctx, int status, string contentType, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            // Permissive CORS for browser dashboards on different
            // origins. Plugin runs on the user's own machine; the
            // attack surface is minimal and this is a development
            // tool first.
            ctx.Response.Headers.Add("Access-Control-Allow-Origin", "*");
            using (var os = ctx.Response.OutputStream)
                os.Write(bytes, 0, bytes.Length);
        }
    }
}
