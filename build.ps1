$pinfo = New-Object System.Diagnostics.ProcessStartInfo
$pinfo.FileName = 'C:\Program Files\dotnet\dotnet.exe'
$pinfo.Arguments = 'build C:\Users\john_\dev\KSPExternalVesselHistory\src\KSPEVH\KSPEVH.csproj -c Release --nologo'
$pinfo.RedirectStandardOutput = $true
$pinfo.RedirectStandardError = $true
$pinfo.UseShellExecute = $false

$p = [System.Diagnostics.Process]::Start($pinfo)
$out = $p.StandardOutput.ReadToEnd()
$err = $p.StandardError.ReadToEnd()
$p.WaitForExit()

Write-Output $out
if ($err) { Write-Output "STDERR: $err" }
Write-Output "EXIT CODE: $($p.ExitCode)"
