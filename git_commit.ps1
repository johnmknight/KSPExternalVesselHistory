$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = 'add -A'
$pinfo.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()
Write-Output "=== git add -A ==="
if ($out) { Write-Output $out }
if ($err) { Write-Output "STDERR: $err" }

Set-Location 'C:\Users\john_\dev\KSPExternalVesselHistory'
& 'C:\Program Files\Git\bin\git.exe' commit -m "Add real HistoryServer routes, SSE /stream, and mission-control test page" -m "- JournalStore: add ListVessels, ListKerbals, ReadVesselSnapshotJson,
  ReadKerbalSnapshotJson, GetVesselEventsPath, GetKerbalEventsPath,
  ReadVesselEvents, ReadKerbalEvents, GetStats, ToJson. Plus
  VesselSummary, KerbalSummary, JournalStats POCOs.

- HistoryServer: full rewrite. Real routes for /health, /vessels.json,
  /kerbals.json, /vessel/<pid>(/events|/events.jsonl),
  /kerbal/<name>(/events|/events.jsonl). New /stream Server-Sent
  Events endpoint with subscriber pool and Push() fan-out. Static
  index.html served at /. CORS permissive.

- EventTracker: now also calls _server.Push(entry) so SSE clients
  see every recorded event in real time.

- Plugin: wires _server.MqttConnectionProbe to _bridge.IsConnected.

- WebRoot/index.html: single-file mission-control test console.
  Polls /health, /vessels.json, /kerbals.json. Subscribes to /stream
  via EventSource. Click-through detail panel for vessels and kerbals.

- csproj DeployToKSP: also copies WebRoot/**/*.* to GameData/KSPEVH/.

- scripts/dev-mock-server.js: zero-dep Node.js mock that emulates
  the plugin's HTTP API for iterating on the test page without
  launching KSP.

Co-Authored-By: Claude Opus 4.7 <noreply@anthropic.com>"
