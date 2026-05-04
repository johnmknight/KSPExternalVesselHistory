# Find Newtonsoft.Json net45 DLL in NuGet cache
$searchPaths = @(
    'C:\Users\john_\.nuget\packages\newtonsoft.json\13.0.3\lib',
    'C:\Users\john_\.dotnet\NuGetFallbackFolder\newtonsoft.json\13.0.3\lib',
    "$env:USERPROFILE\.nuget\packages\newtonsoft.json\13.0.3\lib"
)

foreach ($path in $searchPaths) {
    if (Test-Path $path) {
        Write-Output "Found at: $path"
        Get-ChildItem $path -Recurse -Filter '*.dll' | Select-Object FullName, @{N='SizeKB';E={[math]::Round($_.Length/1KB,1)}}
        exit 0
    }
}

# If not found, show what NuGet packages directory exists
Write-Output "Cache paths tested (none found):"
$searchPaths | ForEach-Object { Write-Output "  $_" }

# Check if .nuget exists at all
if (Test-Path 'C:\Users\john_\.nuget') {
    Write-Output "`nContents of C:\Users\john_\.nuget:"
    Get-ChildItem 'C:\Users\john_\.nuget' | Select-Object Name
} else {
    Write-Output "`nC:\Users\john_\.nuget does not exist"
}
