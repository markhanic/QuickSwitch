# Makes the files for a release in the dist folder: the setup and the portable zip.
$dist = "$PSScriptRoot\dist"
$portable = "$dist\portable"
New-Item -ItemType Directory -Force $portable | Out-Null
& "$PSScriptRoot\build.ps1" -Out "$portable\QuickSwitch.exe"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$PSScriptRoot\LICENSE" "$portable\LICENSE.txt" -Force
Copy-Item "$portable\QuickSwitch.exe" "$dist\QuickSwitch-Setup.exe" -Force
Compress-Archive -Path "$portable\QuickSwitch.exe", "$portable\LICENSE.txt" -DestinationPath "$dist\QuickSwitch-portable.zip" -Force
Get-FileHash "$dist\QuickSwitch-Setup.exe", "$dist\QuickSwitch-portable.zip" | ForEach-Object { "$($_.Hash.ToLower())  $(Split-Path $_.Path -Leaf)" }
