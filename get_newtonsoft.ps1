# Find and list Newtonsoft.Json DLLs by framework version
$basePath = 'C:\Users\john_\.nuget\packages\newtonsoft.json\13.0.3\lib'

Write-Output "Searching for Newtonsoft.Json.dll files in: $basePath"
Write-Output ""

$dlls = Get-ChildItem $basePath -Recurse -Filter 'Newtonsoft.Json.dll'

if ($dlls.Count -gt 0) {
    Write-Output "Found $($dlls.Count) DLL(s):"
    foreach ($dll in $dlls) {
        $size = [math]::Round($dll.Length / 1KB, 1)
        $dir = $dll.Directory.Name
        Write-Output "  Framework: $dir | Size: ${size}KB | Path: $($dll.FullName)"
    }
} else {
    Write-Output "No DLLs found!"
    Write-Output ""
    Write-Output "Directory structure:"
    Get-ChildItem $basePath -Recurse | Select-Object FullName
}
