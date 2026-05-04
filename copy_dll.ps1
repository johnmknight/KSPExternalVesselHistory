$src = 'C:\Users\john_\.nuget\packages\newtonsoft.json\13.0.3\lib\net45\Newtonsoft.Json.dll'
$dst = 'C:\Users\john_\dev\KSPExternalVesselHistory\lib\Newtonsoft.Json.dll'

Write-Output "Source: $src"
Write-Output "Destination: $dst"
Write-Output "Source exists: $(Test-Path $src)"

# Copy the file
Copy-Item $src $dst -Force -Verbose

Write-Output ""
Write-Output "Destination exists: $(Test-Path $dst)"
if (Test-Path $dst) {
    $info = Get-Item $dst
    $sizeKB = [math]::Round($info.Length / 1KB, 1)
    Write-Output "Size: ${sizeKB}KB"
    Write-Output "Full path: $($info.FullName)"
}
