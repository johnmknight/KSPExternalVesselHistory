Set-Location 'C:\Users\john_\dev\KSPExternalVesselHistory'

# Build
Write-Output "=== Building ==="
$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\dotnet\dotnet.exe'
$pinfo.Arguments = 'build src\KSPEVH\KSPEVH.csproj -c Release --nologo'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$pinfo.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()
Write-Output "BUILD EXIT CODE: $($p.ExitCode)"
if ($out) { Write-Output $out }
if ($err) { Write-Output "STDERR: $err" }

if ($p.ExitCode -ne 0) {
    Write-Output "Build failed!"
    exit 1
}

Write-Output "`n=== Git Add ==="
$pinfo2 = New-Object System.Diagnostics.ProcessStartInfo
$pinfo2.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo2.Arguments = 'add -A'
$pinfo2.RedirectStandardOutput = $true
$pinfo2.RedirectStandardError = $true
$pinfo2.UseShellExecute = $false
$pinfo2.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p2 = [System.Diagnostics.Process]::Start($pinfo2)
$out2 = $p2.StandardOutput.ReadToEnd()
$err2 = $p2.StandardError.ReadToEnd()
$p2.WaitForExit()
Write-Output "GIT ADD EXIT CODE: $($p2.ExitCode)"

Write-Output "`n=== Git Commit ==="
$pinfo3 = New-Object System.Diagnostics.ProcessStartInfo
$pinfo3.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo3.Arguments = @('commit', '-F', 'C:\Users\john_\dev\commit_msg.txt')
$pinfo3.RedirectStandardOutput = $true
$pinfo3.RedirectStandardError = $true
$pinfo3.UseShellExecute = $false
$pinfo3.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p3 = [System.Diagnostics.Process]::Start($pinfo3)
$out3 = $p3.StandardOutput.ReadToEnd()
$err3 = $p3.StandardError.ReadToEnd()
$p3.WaitForExit()
Write-Output "GIT COMMIT EXIT CODE: $($p3.ExitCode)"
if ($out3) { Write-Output $out3 }
if ($err3) { Write-Output "STDERR: $err3" }

Write-Output "`n=== Git Push ==="
$pinfo4 = New-Object System.Diagnostics.ProcessStartInfo
$pinfo4.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo4.Arguments = 'push origin main'
$pinfo4.RedirectStandardOutput = $true
$pinfo4.RedirectStandardError = $true
$pinfo4.UseShellExecute = $false
$pinfo4.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p4 = [System.Diagnostics.Process]::Start($pinfo4)
$out4 = $p4.StandardOutput.ReadToEnd()
$err4 = $p4.StandardError.ReadToEnd()
$p4.WaitForExit()
Write-Output "GIT PUSH EXIT CODE: $($p4.ExitCode)"
if ($out4) { Write-Output $out4 }
if ($err4) { Write-Output "STDERR: $err4" }

Write-Output "`n=== Getting commit SHA ==="
$pinfo5 = New-Object System.Diagnostics.ProcessStartInfo
$pinfo5.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo5.Arguments = 'rev-parse HEAD'
$pinfo5.RedirectStandardOutput = $true
$pinfo5.RedirectStandardError = $true
$pinfo5.UseShellExecute = $false
$pinfo5.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p5 = [System.Diagnostics.Process]::Start($pinfo5)
$sha = $p5.StandardOutput.ReadToEnd().Trim()
$p5.WaitForExit()
Write-Output "COMMIT SHA: $sha"
