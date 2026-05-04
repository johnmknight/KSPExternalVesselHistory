cd 'C:\Users\john_\dev\KSPExternalVesselHistory'

# Build
Start-Process -FilePath 'C:\Program Files\dotnet\dotnet.exe' `
  -ArgumentList 'build','src\KSPEVH\KSPEVH.csproj','-c','Release','--nologo' `
  -Wait -NoNewWindow `
  -RedirectStandardOutput 'build-out.txt' `
  -RedirectStandardError 'build-err.txt'

Write-Output "Build completed"
Get-Content 'build-out.txt'
Get-Content 'build-err.txt' -ErrorAction SilentlyContinue

# Verify DLL
if (Test-Path 'GameData\KSPEVH\Plugins\KSPEVH.dll') {
  $dll = Get-Item 'GameData\KSPEVH\Plugins\KSPEVH.dll'
  Write-Output "DLL size: $(($dll.Length/1KB).ToString('0.0')) KB"
  Write-Output "DLL date: $($dll.LastWriteTime.ToString('yyyy-MM-dd'))"
}

# Verify files
@('GameData\KSPEVH\WebRoot\career.html',
  'GameData\KSPEVH\WebRoot\index.html',
  'GameData\KSPEVH\WebRoot\img\no-portrait.svg') | ForEach-Object {
  if (Test-Path $_) {
    $f = Get-Item $_
    Write-Output "$_ exists ($(($f.Length/1KB).ToString('0.0')) KB)"
  } else {
    Write-Output "$_ MISSING"
  }
}

# Git add & commit
Start-Process -FilePath 'C:\Program Files\Git\bin\git.exe' `
  -ArgumentList '-C','C:\Users\john_\dev\KSPExternalVesselHistory','add','-A' `
  -Wait -NoNewWindow `
  -RedirectStandardOutput 'add-out.txt' `
  -RedirectStandardError 'add-err.txt'

Get-Content 'add-out.txt' -ErrorAction SilentlyContinue
Get-Content 'add-err.txt' -ErrorAction SilentlyContinue

# Multi-line commit message via temp file
$msgFile = 'commit-msg.txt'
@'
Promote career page to WebRoot, wire to live plugin endpoints

Replaces prototypes/career-cards.html with WebRoot/career.html, served
by the plugin at http://localhost:8091/career.html alongside the
existing test console.

What's wired:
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

Empty state: "NO KERBALS TRACKED — fly a crewed mission and they'll
show up here." Plugin unreachable: "UNABLE TO REACH PLUGIN" with the
fetch error message.

Test console (index.html) gains a CAREER link in the header for
navigation.

The prototype file is removed — its design lives on in the production
page. For design iteration without KSP, scripts/dev-mock-server.js
already returns mock /kerbals.json and serves the page from WebRoot/.

README + CHANGELOG updated with the new page section and route.

Co-Authored-By: Claude Opus 4.7 <noreply@anthropic.com>
'@ | Out-File $msgFile -Encoding UTF8

Start-Process -FilePath 'C:\Program Files\Git\bin\git.exe' `
  -ArgumentList '-C','C:\Users\john_\dev\KSPExternalVesselHistory','commit','-F',$msgFile `
  -Wait -NoNewWindow `
  -RedirectStandardOutput 'commit-out.txt' `
  -RedirectStandardError 'commit-err.txt'

Write-Output "Commit output:"
Get-Content 'commit-out.txt'
Get-Content 'commit-err.txt' -ErrorAction SilentlyContinue

# Get SHA
Start-Process -FilePath 'C:\Program Files\Git\bin\git.exe' `
  -ArgumentList '-C','C:\Users\john_\dev\KSPExternalVesselHistory','log','-1','--pretty=format:%H' `
  -Wait -NoNewWindow `
  -RedirectStandardOutput 'sha.txt' `
  -RedirectStandardError $null

$sha = (Get-Content 'sha.txt').Trim()
Write-Output "Commit SHA: $sha"

# Push
Start-Process -FilePath 'C:\Program Files\Git\bin\git.exe' `
  -ArgumentList '-C','C:\Users\john_\dev\KSPExternalVesselHistory','push','origin','main' `
  -Wait -NoNewWindow `
  -RedirectStandardOutput 'push-out.txt' `
  -RedirectStandardError 'push-err.txt'

Write-Output "Push output:"
Get-Content 'push-out.txt'
Get-Content 'push-err.txt' -ErrorAction SilentlyContinue

# Cleanup
Remove-Item 'build-out.txt','build-err.txt','add-out.txt','add-err.txt','commit-out.txt','commit-err.txt','sha.txt','commit-msg.txt' -ErrorAction SilentlyContinue
