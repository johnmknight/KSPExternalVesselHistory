Set-Location 'C:\Users\john_\dev\KSPExternalVesselHistory'

$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = 'add -A'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$pinfo.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p = [System.Diagnostics.Process]::Start($pinfo)
$p.WaitForExit()
Write-Output "Git add exit code: $($p.ExitCode)"

$pinfo2 = New-Object System.Diagnostics.ProcessStartInfo
$pinfo2.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo2.Arguments = 'commit -F C:\Users\john_\dev\KSPExternalVesselHistory\commit_msg.txt'
$pinfo2.RedirectStandardOutput = $true
$pinfo2.RedirectStandardError = $true
$pinfo2.UseShellExecute = $false
$pinfo2.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p2 = [System.Diagnostics.Process]::Start($pinfo2)
$out2 = $p2.StandardOutput.ReadToEnd()
$err2 = $p2.StandardError.ReadToEnd()
$p2.WaitForExit()
Write-Output "Git commit exit code: $($p2.ExitCode)"
Write-Output $out2
if ($err2) { Write-Output "STDERR: $err2" }

$pinfo3 = New-Object System.Diagnostics.ProcessStartInfo
$pinfo3.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo3.Arguments = 'rev-parse HEAD'
$pinfo3.RedirectStandardOutput = $true
$pinfo3.RedirectStandardError = $true
$pinfo3.UseShellExecute = $false
$pinfo3.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$p3 = [System.Diagnostics.Process]::Start($pinfo3)
$sha = $p3.StandardOutput.ReadToEnd().Trim()
$p3.WaitForExit()
Write-Output "Commit SHA: $sha"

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
Write-Output "Git push exit code: $($p4.ExitCode)"
Write-Output $out4
if ($err4) { Write-Output "STDERR: $err4" }
