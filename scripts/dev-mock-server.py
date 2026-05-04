#!/usr/bin/env python3
"""
KSPEVH Dev Mock Server
======================

A standalone Python mock that emulates the KSPEVH plugin's HTTP API
surface. Run this when KSP isn't launched but you want to iterate on
the test page (WebRoot/index.html) or verify the API contract.

Behaviour:
  - Serves WebRoot/index.html at /
  - Returns plausible JSON for /health, /vessels.json, /kerbals.json
  - Serves a snapshot for /vessel/<pid> and /kerbal/<name>
  - Returns recent events for /vessel/<pid>/events and /kerbal/<name>/events
  - Pushes a synthetic event every 4 seconds to all /stream subscribers
  - CORS headers permissive (matches plugin behaviour)

Usage:
  python scripts/dev-mock-server.py
  → open http://localhost:8091/ in a browser

Requires: Python 3.7+ (standard library only)
"""

import json
import os
import random
import threading
import time
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
from socketserver import ThreadingMixIn

PORT = 8091
WEBROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "WebRoot")
START = datetime.now(timezone.utc)

# ---- synthetic data ----
VESSELS = [
    {
        "vesselPid": "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
        "vesselPersistentId": 1234567890,
        "lastEventUt": 18420.5,
        "lastEventType": "vessel_situation_changed",
        "lastEventTs": "2026-05-04T09:00:00Z",
        "crew": ["Jebediah Kerman", "Bill Kerman"],
        "eventCount": 12,
        "data": {
            "name": "Mün Lander Mk.III",
            "type": "Lander",
            "situation": "ORBITING",
            "body": "Mun",
            "from": "FLYING",
            "to": "ORBITING",
        },
    },
    {
        "vesselPid": "2c5d1b9f-5678-dddd-eeee-ffffffffffff",
        "vesselPersistentId": 9876543210,
        "lastEventUt": 18205.0,
        "lastEventType": "vessel_launched",
        "lastEventTs": "2026-05-04T08:55:00Z",
        "crew": ["Valentina Kerman"],
        "eventCount": 3,
        "data": {
            "name": "Kerbin Atmospheric Probe",
            "type": "Probe",
            "situation": "FLYING",
            "body": "Kerbin",
            "launchSite": "Runway",
        },
    },
    {
        "vesselPid": "3e6f0d2a-9abc-1111-2222-333333333333",
        "vesselPersistentId": 1122334455,
        "lastEventUt": 17050.0,
        "lastEventType": "vessel_recovered",
        "lastEventTs": "2026-05-04T08:30:00Z",
        "crew": [],
        "eventCount": 8,
        "data": {"name": "Sounding Rocket", "quickRecover": True},
    },
]

KERBALS = [
    {
        "name": "Jebediah Kerman",
        "lastEventUt": 18420.5,
        "lastEventType": "vessel_situation_changed",
        "lastEventTs": "2026-05-04T09:00:00Z",
        "lastVesselPid": "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
        "eventCount": 47,
        "data": {"vessel": "Mün Lander Mk.III", "role": "Pilot"},
    },
    {
        "name": "Bill Kerman",
        "lastEventUt": 18420.5,
        "lastEventType": "kerbal_eva",
        "lastEventTs": "2026-05-04T09:00:00Z",
        "lastVesselPid": "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
        "eventCount": 19,
        "data": {"role": "Engineer", "evas": 4},
    },
    {
        "name": "Valentina Kerman",
        "lastEventUt": 18205.0,
        "lastEventType": "vessel_launched",
        "lastEventTs": "2026-05-04T08:55:00Z",
        "lastVesselPid": "2c5d1b9f-5678-dddd-eeee-ffffffffffff",
        "eventCount": 6,
        "data": {"role": "Pilot"},
    },
]

# ---- events for detail views ----
def synth_events(kind: str, ident: str, n: int = 10):
    types = (
        ["vessel_observed", "vessel_launched", "vessel_situation_changed",
         "vessel_stage_activated", "vessel_soi_changed"]
        if kind == "vessel"
        else ["kerbal_observed", "kerbal_boarded", "kerbal_eva", "kerbal_transferred"]
    )
    out = []
    base_ut = 18000.0
    for i in range(n):
        t = random.choice(types)
        out.append({
            "ut": base_ut + i * 10.5,
            "realTs": datetime.now(timezone.utc).isoformat(),
            "type": t,
            "vesselPid": ident if kind == "vessel" else "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
            "vesselPersistentId": 1234567890,
            "crew": [ident] if kind == "kerbal" else [],
            "data": {"stage": i, "altitude": random.randint(1000, 100000)},
        })
    return out

# ---- SSE subscribers ----
SUBSCRIBERS = []
SUBS_LOCK = threading.Lock()


def push_event(payload: dict):
    raw = ("data: " + json.dumps(payload) + "\n\n").encode("utf-8")
    dead = []
    with SUBS_LOCK:
        for wfile in SUBSCRIBERS:
            try:
                wfile.write(raw)
                wfile.flush()
            except Exception:
                dead.append(wfile)
        for d in dead:
            SUBSCRIBERS.remove(d)


def event_pump():
    """Push a synthetic event every 4 seconds."""
    types = [
        "vessel_observed", "vessel_launched", "vessel_situation_changed",
        "vessel_stage_activated", "kerbal_eva", "kerbal_boarded",
        "vessel_recovered", "kerbal_transferred",
    ]
    bodies = ["Kerbin", "Mun", "Minmus", "Duna"]
    while True:
        time.sleep(4)
        v = random.choice(VESSELS)
        t = random.choice(types)
        payload = {
            "ut": time.time() % 100000,
            "realTs": datetime.now(timezone.utc).isoformat(),
            "type": t,
            "vesselPid": v["vesselPid"],
            "vesselPersistentId": v["vesselPersistentId"],
            "crew": v["crew"][:1] if t.startswith("kerbal_") else [],
            "data": {
                "name": v["data"]["name"],
                "body": random.choice(bodies),
                "altitude": random.randint(1000, 200000),
            },
        }
        push_event(payload)


# ---- HTTP handler ----
class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        # Quieter than default
        print(f"[{datetime.now().strftime('%H:%M:%S')}] {self.command} {self.path}")

    def _cors(self):
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Cache-Control", "no-cache")

    def _json(self, code: int, payload):
        body = json.dumps(payload, indent=2).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self._cors()
        self.end_headers()
        self.wfile.write(body)

    def _html(self, code: int, body: str):
        b = body.encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(b)))
        self._cors()
        self.end_headers()
        self.wfile.write(b)

    def _serve_file(self, path: str, content_type: str):
        with open(path, "rb") as f:
            data = f.read()
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self._cors()
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        # Strip query
        path = self.path.split("?", 1)[0]

        if path in ("/", "/index.html"):
            idx = os.path.join(WEBROOT, "index.html")
            if os.path.exists(idx):
                return self._serve_file(idx, "text/html; charset=utf-8")
            return self._html(404, "<h1>WebRoot/index.html missing</h1>")

        if path == "/health":
            return self._json(200, {
                "name": "KSPEVH",
                "version": "0.1.0-mock",
                "status": "ok",
                "uptimeSeconds": int((datetime.now(timezone.utc) - START).total_seconds()),
                "mqttConnected": True,
                "vesselsTracked": len(VESSELS),
                "kerbalsTracked": len(KERBALS),
                "sseSubscribers": len(SUBSCRIBERS),
            })

        if path == "/vessels.json":
            # Strip the heavy 'data' field from list view (matches plugin)
            slim = [{k: v for k, v in it.items() if k != "data"} for it in VESSELS]
            for s, full in zip(slim, VESSELS):
                s["name"] = full["data"].get("name")
            return self._json(200, slim)

        if path == "/kerbals.json":
            slim = [{k: v for k, v in it.items() if k != "data"} for it in KERBALS]
            return self._json(200, slim)

        if path.startswith("/vessel/"):
            parts = path.strip("/").split("/")
            if len(parts) >= 2:
                pid = parts[1]
                v = next((x for x in VESSELS if x["vesselPid"] == pid), None)
                if v is None:
                    return self._json(404, {"error": "not_found", "pid": pid})
                if len(parts) == 2:
                    return self._json(200, v)
                if parts[2] == "events":
                    return self._json(200, synth_events("vessel", pid, 12))

        if path.startswith("/kerbal/"):
            parts = path.strip("/").split("/")
            if len(parts) >= 2:
                name = parts[1].replace("%20", " ")
                k = next((x for x in KERBALS if x["name"] == name), None)
                if k is None:
                    return self._json(404, {"error": "not_found", "name": name})
                if len(parts) == 2:
                    return self._json(200, k)
                if parts[2] == "events":
                    return self._json(200, synth_events("kerbal", name, 8))

        if path == "/stream":
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "keep-alive")
            self._cors()
            self.end_headers()
            hello = f": kspevh mock stream open at {datetime.now(timezone.utc).isoformat()}\n\n"
            self.wfile.write(hello.encode("utf-8"))
            self.wfile.flush()
            with SUBS_LOCK:
                SUBSCRIBERS.append(self.wfile)
            # Block this handler until client disconnects.
            try:
                while True:
                    time.sleep(60)
                    # Keep-alive comment so proxies don't close the conn.
                    try:
                        self.wfile.write(b": keep-alive\n\n")
                        self.wfile.flush()
                    except Exception:
                        break
            finally:
                with SUBS_LOCK:
                    if self.wfile in SUBSCRIBERS:
                        SUBSCRIBERS.remove(self.wfile)
            return

        return self._json(404, {"error": "not_found", "path": path})


class ThreadingHTTPServer(ThreadingMixIn, HTTPServer):
    daemon_threads = True


def main():
    print(f"KSPEVH dev mock server")
    print(f"  WebRoot: {WEBROOT}")
    print(f"  Listening on http://localhost:{PORT}/")
    print(f"  Open http://localhost:{PORT}/ in a browser to test the page")
    print(f"  Synthetic events will start arriving on /stream every 4s")
    print(f"  Ctrl-C to stop\n")

    threading.Thread(target=event_pump, daemon=True).start()
    httpd = ThreadingHTTPServer(("", PORT), Handler)
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        print("\n[stopped]")


if __name__ == "__main__":
    main()
