#!/usr/bin/env node
/*
 * KSPEVH Dev Mock Server
 * ======================
 *
 * Standalone Node.js mock that emulates the KSPEVH plugin's HTTP API.
 * Run when KSP isn't launched but you want to iterate on the test page
 * (WebRoot/index.html) or verify the API contract.
 *
 * Behaviour:
 *   - Serves WebRoot/index.html at /
 *   - Returns plausible JSON for /health, /vessels.json, /kerbals.json
 *   - Serves snapshots for /vessel/<pid> and /kerbal/<name>
 *   - Returns recent events for /vessel/<pid>/events and /kerbal/<name>/events
 *   - Pushes a synthetic event every 4s to all /stream subscribers
 *   - CORS permissive (matches plugin)
 *
 * Usage:
 *   node scripts/dev-mock-server.js
 *   → open http://localhost:8091/ in a browser
 *
 * Requires: Node.js (any modern version, no npm install needed)
 */

const http = require("http");
const fs = require("fs");
const path = require("path");

const PORT = 8091;
const WEBROOT = path.join(__dirname, "..", "WebRoot");
const START = new Date();

// ---- synthetic data ----
const VESSELS = [
  {
    vesselPid: "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
    vesselPersistentId: 1234567890,
    lastEventUt: 18420.5,
    lastEventType: "vessel_situation_changed",
    lastEventTs: "2026-05-04T09:00:00Z",
    crew: ["Jebediah Kerman", "Bill Kerman"],
    eventCount: 12,
    data: {
      name: "Mün Lander Mk.III",
      type: "Lander",
      situation: "ORBITING",
      body: "Mun",
      from: "FLYING",
      to: "ORBITING",
    },
  },
  {
    vesselPid: "2c5d1b9f-5678-dddd-eeee-ffffffffffff",
    vesselPersistentId: 9876543210,
    lastEventUt: 18205.0,
    lastEventType: "vessel_launched",
    lastEventTs: "2026-05-04T08:55:00Z",
    crew: ["Valentina Kerman"],
    eventCount: 3,
    data: { name: "Kerbin Atmospheric Probe", type: "Probe", body: "Kerbin", launchSite: "Runway" },
  },
  {
    vesselPid: "3e6f0d2a-9abc-1111-2222-333333333333",
    vesselPersistentId: 1122334455,
    lastEventUt: 17050.0,
    lastEventType: "vessel_recovered",
    lastEventTs: "2026-05-04T08:30:00Z",
    crew: [],
    eventCount: 8,
    data: { name: "Sounding Rocket", quickRecover: true },
  },
];

const KERBALS = [
  {
    name: "Jebediah Kerman",
    lastEventUt: 18420.5,
    lastEventType: "vessel_situation_changed",
    lastEventTs: "2026-05-04T09:00:00Z",
    lastVesselPid: "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
    eventCount: 47,
    data: { vessel: "Mün Lander Mk.III", role: "Pilot" },
  },
  {
    name: "Bill Kerman",
    lastEventUt: 18420.5,
    lastEventType: "kerbal_eva",
    lastEventTs: "2026-05-04T09:00:00Z",
    lastVesselPid: "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
    eventCount: 19,
    data: { role: "Engineer", evas: 4 },
  },
  {
    name: "Valentina Kerman",
    lastEventUt: 18205.0,
    lastEventType: "vessel_launched",
    lastEventTs: "2026-05-04T08:55:00Z",
    lastVesselPid: "2c5d1b9f-5678-dddd-eeee-ffffffffffff",
    eventCount: 6,
    data: { role: "Pilot" },
  },
];

// ---- subscribers ----
const SUBSCRIBERS = new Set();

function pushEvent(payload) {
  const frame = "data: " + JSON.stringify(payload) + "\n\n";
  for (const res of SUBSCRIBERS) {
    try { res.write(frame); }
    catch { /* will be dropped on close event */ }
  }
}

function eventPump() {
  const types = [
    "vessel_observed", "vessel_launched", "vessel_situation_changed",
    "vessel_stage_activated", "kerbal_eva", "kerbal_boarded",
    "vessel_recovered", "kerbal_transferred",
  ];
  const bodies = ["Kerbin", "Mun", "Minmus", "Duna"];
  setInterval(() => {
    const v = VESSELS[Math.floor(Math.random() * VESSELS.length)];
    const t = types[Math.floor(Math.random() * types.length)];
    const payload = {
      ut: (Date.now() / 1000) % 100000,
      realTs: new Date().toISOString(),
      type: t,
      vesselPid: v.vesselPid,
      vesselPersistentId: v.vesselPersistentId,
      crew: t.startsWith("kerbal_") ? v.crew.slice(0, 1) : [],
      data: {
        name: v.data.name,
        body: bodies[Math.floor(Math.random() * bodies.length)],
        altitude: Math.floor(Math.random() * 200000) + 1000,
      },
    };
    pushEvent(payload);
  }, 4000);
}

function synthEvents(kind, ident, n) {
  const types = kind === "vessel"
    ? ["vessel_observed", "vessel_launched", "vessel_situation_changed", "vessel_stage_activated", "vessel_soi_changed"]
    : ["kerbal_observed", "kerbal_boarded", "kerbal_eva", "kerbal_transferred"];
  const out = [];
  const base = 18000.0;
  for (let i = 0; i < n; i++) {
    out.push({
      ut: base + i * 10.5,
      realTs: new Date().toISOString(),
      type: types[Math.floor(Math.random() * types.length)],
      vesselPid: kind === "vessel" ? ident : "1d4f2a8e-1234-aaaa-bbbb-cccccccccccc",
      vesselPersistentId: 1234567890,
      crew: kind === "kerbal" ? [ident] : [],
      data: { stage: i, altitude: Math.floor(Math.random() * 99000) + 1000 },
    });
  }
  return out;
}

// ---- helpers ----
function corsHeaders() {
  return {
    "Access-Control-Allow-Origin": "*",
    "Cache-Control": "no-cache",
  };
}

function sendJson(res, code, payload) {
  const body = JSON.stringify(payload, null, 2);
  res.writeHead(code, {
    "Content-Type": "application/json",
    "Content-Length": Buffer.byteLength(body),
    ...corsHeaders(),
  });
  res.end(body);
}

function sendFile(res, file, type) {
  fs.readFile(file, (err, buf) => {
    if (err) {
      res.writeHead(500, { "Content-Type": "text/plain" });
      return res.end("read error: " + err.message);
    }
    res.writeHead(200, {
      "Content-Type": type,
      "Content-Length": buf.length,
      ...corsHeaders(),
    });
    res.end(buf);
  });
}

// ---- handler ----
const server = http.createServer((req, res) => {
  const u = new URL(req.url, "http://localhost");
  const p = u.pathname;
  console.log(`[${new Date().toLocaleTimeString()}] ${req.method} ${p}`);

  if (p === "/" || p === "/index.html") {
    const idx = path.join(WEBROOT, "index.html");
    if (fs.existsSync(idx)) return sendFile(res, idx, "text/html; charset=utf-8");
    res.writeHead(404, { "Content-Type": "text/html" });
    return res.end("<h1>WebRoot/index.html missing</h1>");
  }

  if (p === "/health") {
    return sendJson(res, 200, {
      name: "KSPEVH",
      version: "0.1.0-mock",
      status: "ok",
      uptimeSeconds: Math.floor((Date.now() - START.getTime()) / 1000),
      mqttConnected: true,
      vesselsTracked: VESSELS.length,
      kerbalsTracked: KERBALS.length,
      sseSubscribers: SUBSCRIBERS.size,
    });
  }

  if (p === "/vessels.json") {
    const slim = VESSELS.map((v) => ({
      vesselPid: v.vesselPid,
      name: v.data.name,
      lastEventUt: v.lastEventUt,
      lastEventType: v.lastEventType,
      lastEventTs: v.lastEventTs,
      eventCount: v.eventCount,
    }));
    return sendJson(res, 200, slim);
  }

  if (p === "/kerbals.json") {
    const slim = KERBALS.map((k) => ({
      name: k.name,
      lastEventUt: k.lastEventUt,
      lastEventType: k.lastEventType,
      lastEventTs: k.lastEventTs,
      lastVesselPid: k.lastVesselPid,
      eventCount: k.eventCount,
    }));
    return sendJson(res, 200, slim);
  }

  if (p.startsWith("/vessel/")) {
    const parts = p.replace(/^\/+|\/+$/g, "").split("/");
    if (parts.length >= 2) {
      const pid = decodeURIComponent(parts[1]);
      const v = VESSELS.find((x) => x.vesselPid === pid);
      if (!v) return sendJson(res, 404, { error: "not_found", pid });
      if (parts.length === 2) return sendJson(res, 200, v);
      if (parts[2] === "events") return sendJson(res, 200, synthEvents("vessel", pid, 12));
    }
  }

  if (p.startsWith("/kerbal/")) {
    const parts = p.replace(/^\/+|\/+$/g, "").split("/");
    if (parts.length >= 2) {
      const name = decodeURIComponent(parts[1]);
      const k = KERBALS.find((x) => x.name === name);
      if (!k) return sendJson(res, 404, { error: "not_found", name });
      if (parts.length === 2) return sendJson(res, 200, k);
      if (parts[2] === "events") return sendJson(res, 200, synthEvents("kerbal", name, 8));
    }
  }

  if (p === "/stream") {
    res.writeHead(200, {
      "Content-Type": "text/event-stream",
      Connection: "keep-alive",
      ...corsHeaders(),
    });
    res.write(`: kspevh mock stream open at ${new Date().toISOString()}\n\n`);
    SUBSCRIBERS.add(res);
    req.on("close", () => SUBSCRIBERS.delete(res));
    return;
  }

  return sendJson(res, 404, { error: "not_found", path: p });
});

server.listen(PORT, () => {
  console.log(`KSPEVH dev mock server`);
  console.log(`  WebRoot: ${WEBROOT}`);
  console.log(`  Listening on http://localhost:${PORT}/`);
  console.log(`  Open http://localhost:${PORT}/ in a browser`);
  console.log(`  Synthetic events arrive on /stream every 4s`);
  console.log(`  Ctrl-C to stop\n`);
  eventPump();
});
