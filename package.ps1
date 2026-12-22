# Builds dist\ControlCenter.zip: the app plus this PC's own copy of the .NET runtime, so the laptop needs nothing installed.
$ErrorActionPreference = 'Stop'
$numberFile = Join-Path $PSScriptRoot 'build-number.txt'
$number = 1 + (Get-Content $numberFile)
Set-Content $numberFile $number
$out = Join-Path $PSScriptRoot 'dist\ControlCenter'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish "$PSScriptRoot\src\ControlCenter" -c Release -p:Portable=true -p:DebugType=none -o $out
if ($LASTEXITCODE) { throw 'Build failed' }

$dotnet = Split-Path (Get-Command dotnet).Source
$version = Get-ChildItem "$dotnet\shared\Microsoft.WindowsDesktop.App" -Directory -Filter '10.0.*' | Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty Name
foreach ($part in "host\fxr\$version", "shared\Microsoft.NETCore.App\$version", "shared\Microsoft.WindowsDesktop.App\$version") {
    $target = Join-Path "$out\dotnet" (Split-Path $part)
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item "$dotnet\$part" $target -Recurse
}
Copy-Item "$dotnet\LICENSE.txt", "$dotnet\ThirdPartyNotices.txt" "$out\dotnet"
Copy-Item "$PSScriptRoot\LICENSE" "$out\LICENSE.txt"
Compress-Archive $out "$PSScriptRoot\dist\ControlCenter.zip" -Force
"Packaged build $number"
