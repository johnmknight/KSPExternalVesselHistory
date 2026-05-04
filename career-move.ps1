
# Career Page Move Workflow

# Step 1: Delete prototype file and directory
Write-Output "=== STEP 1: Delete Prototype ==="
$protoFile = 'C:\Users\john_\dev\KSPExternalVesselHistory\prototypes\career-cards.html'
$protoDir = 'C:\Users\john_\dev\KSPExternalVesselHistory\prototypes'

$fileExisted = Test-Path $protoFile
if ($fileExisted) {
  Remove-Item $protoFile -Force -ErrorAction SilentlyContinue
  Write-Output "Prototype file deleted"
} else {
  Write-Output "Prototype file did not exist"
}

$itemsInDir = @(Get-ChildItem $protoDir -Force -ErrorAction SilentlyContinue)
if ($itemsInDir.Count -eq 0 -and (Test-Path $protoDir)) {
  Remove-Item $protoDir -Force -Recurse -ErrorAction SilentlyContinue
  Write-Output "Prototypes directory was empty, deleted it"
} else {
  Write-Output "Prototypes directory still has items"
}

# Step 2: Build
Write-Output ""
Write-Output "=== STEP 2: Build ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\dotnet\dotnet.exe'
$pinfo.Arguments = 'build C:\Users\john_\dev\KSPExternalVesselHistory\src\KSPEVH\KSPEVH.csproj -c Release --nologo'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$pinfo.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()
Write-Output "Build exit code: $($p.ExitCode)"
Write-Output $out
if ($err) { Write-Output "STDERR: $err" }

# Step 3: Verify deploy
Write-Output ""
Write-Output "=== STEP 3: Verify Deploy ==="
$dllPath = 'C:\Users\john_\dev\KSPExternalVesselHistory\GameData\KSPEVH\Plugins\KSPEVH.dll'
$careerPath = 'C:\Users\john_\dev\KSPExternalVesselHistory\GameData\KSPEVH\WebRoot\career.html'
$indexPath = 'C:\Users\john_\dev\KSPExternalVesselHistory\GameData\KSPEVH\WebRoot\index.html'
$portraitPath = 'C:\Users\john_\dev\KSPExternalVesselHistory\GameData\KSPEVH\WebRoot\img\no-portrait.svg'

if (Test-Path $dllPath) {
  $dllInfo = Get-Item $dllPath
  $dllDate = $dllInfo.LastWriteTime.ToString('yyyy-MM-dd')
  $dllSize = [math]::Round($dllInfo.Length / 1KB, 2)
  Write-Output "KSPEVH.dll: exists, modified $dllDate, $dllSize KB"
} else {
  Write-Output "KSPEVH.dll: NOT FOUND"
}

if (Test-Path $careerPath) {
  $careerInfo = Get-Item $careerPath
  $careerSize = [math]::Round($careerInfo.Length / 1KB, 1)
  Write-Output "career.html: exists, $careerSize KB"
} else {
  Write-Output "career.html: NOT FOUND"
}

if (Test-Path $indexPath) {
  $indexInfo = Get-Item $indexPath
  $indexDate = $indexInfo.LastWriteTime.ToString('yyyy-MM-dd')
  Write-Output "index.html: exists, modified $indexDate"
} else {
  Write-Output "index.html: NOT FOUND"
}

if (Test-Path $portraitPath) {
  Write-Output "no-portrait.svg: exists"
} else {
  Write-Output "no-portrait.svg: NOT FOUND"
}

# Step 4: git status
Write-Output ""
Write-Output "=== STEP 4: Git Status ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = '-C C:\Users\john_\dev\KSPExternalVesselHistory status'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$p.WaitForExit()
Write-Output $out

# Step 5: git add -A
Write-Output ""
Write-Output "=== STEP 5: Git Add -A ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = '-C C:\Users\john_\dev\KSPExternalVesselHistory add -A'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$p.WaitForExit()
if ($out) { Write-Output $out }
Write-Output "Files staged"

# Step 6: git commit with multi-line message
Write-Output ""
Write-Output "=== STEP 6: Git Commit ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = @(
  '-C', 'C:\Users\john_\dev\KSPExternalVesselHistory',
  'commit',
  '-m', 'Promote career page to WebRoot, wire to live plugin endpoints',
  '-m', 'Replaces prototypes/career-cards.html with WebRoot/career.html, served
by the plugin at http://localhost:8091/career.html alongside the
existing test console.

What''s wired:
  * Roster: GET /kerbals.json on load (and on RELOAD button click)
  * Portraits: <img src="/kerbal/<name>/portrait.png"> — server handles
    fallback to the bundled silhouette so <img> never errors
  * Back of card: lazy-fetched from GET /kerbal/<name> on first flip,
    cached in-memory thereafter
  * Header save + branch from GET /health, polled every 5s

Card front shows: portrait, name, last event type, total event count,
current in-game UT. Card back shows: vessels served with arrival/
departure UT and reasons, total mission days summed from vesselsServed,
status (ACTIVE / KIA / RECOVERED / UNASSIGNED) derived from
vesselsServed open/close state, branch-at-last-event, snapshot data
summary.

Empty state: "NO KERBALS TRACKED — fly a crewed mission and they''ll
show up here." Plugin unreachable: "UNABLE TO REACH PLUGIN" with the
fetch error message.

Test console (index.html) gains a CAREER link in the header for
navigation.

The prototype file is removed — its design lives on in the production
page. For design iteration without KSP, scripts/dev-mock-server.js
already returns mock /kerbals.json and serves the page from WebRoot/.

README + CHANGELOG updated with the new page section and route.',
  '-m', 'Co-Authored-By: Claude Opus 4.7 <noreply@anthropic.com>'
)
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()
Write-Output "Commit exit code: $($p.ExitCode)"
Write-Output $out
if ($err) { Write-Output $err }

# Step 7: Capture commit SHA
Write-Output ""
Write-Output "=== STEP 7: Get Commit SHA ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = '-C C:\Users\john_\dev\KSPExternalVesselHistory log -1 --pretty=format:%H'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$sha = $p.StandardOutput.ReadToEnd()
$p.WaitForExit()
Write-Output "Commit SHA: $($sha.Trim())"

# Step 8: git push
Write-Output ""
Write-Output "=== STEP 8: Git Push ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = '-C C:\Users\john_\dev\KSPExternalVesselHistory push origin main'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()
Write-Output "Push exit code: $($p.ExitCode)"
Write-Output $out
if ($err) { Write-Output $err }

Write-Output ""
Write-Output "=== WORKFLOW COMPLETE ==="
