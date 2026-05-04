$p = 'C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program\GameData\KSPEVH\Plugins\Newtonsoft.Json.dll'

Write-Output "DLL Path: $p"
Write-Output "Exists: $(Test-Path $p)"
Write-Output ""

if (Test-Path $p) {
    $info = Get-Item $p
    $sizeKB = [math]::Round($info.Length / 1KB, 1)
    $sizeMB = [math]::Round($info.Length / 1MB, 2)
    
    Write-Output "File size: $sizeKB KB ($sizeMB MB)"
    Write-Output ""
    
    $vinfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($p)
    Write-Output "FileVersion: $($vinfo.FileVersion)"
    Write-Output "ProductVersion: $($vinfo.ProductVersion)"
    Write-Output "ProductName: $($vinfo.ProductName)"
    Write-Output ""
    Write-Output "Expected: net45 build (695.3 KB)"
    Write-Output "Status: $( if ($sizeKB -eq 695.3) { 'PASS' } else { 'FAIL - size is ' + $sizeKB + ' KB' } )"
}
