$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\Git\bin\git.exe'
$pinfo.Arguments = 'status --short'
$pinfo.WorkingDirectory = 'C:\Users\john_\dev\KSPExternalVesselHistory'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()
Write-Output $out
if ($err) { Write-Output "STDERR: $err" }
