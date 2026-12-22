# Builds dist\ControlCenter-Setup.exe: the app plus this PC's own copy of the .NET runtime, so the laptop needs nothing installed.
# Also signs it for the updater, if this PC has the signing key.
$ErrorActionPreference = 'Stop'
$numberFile = Join-Path $PSScriptRoot 'build-number.txt'
$number = 1 + (Get-Content $numberFile)
Set-Content $numberFile $number
$dist = Join-Path $PSScriptRoot 'dist'
$out = Join-Path $dist 'ControlCenter'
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

$info = Join-Path $dist 'version.cs'
Set-Content $info "[assembly: System.Reflection.AssemblyVersion(`"0.1.$number.0`")]"
function Build-Setup([string]$file, [string[]]$more) {
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize "/out:$file" "/win32icon:$PSScriptRoot\src\ControlCenter\icon.ico" `
        /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:Microsoft.CSharp.dll $more $info "$PSScriptRoot\installer\Setup.cs"
    if ($LASTEXITCODE) { throw 'Installer build failed' }
}
$admin = "/win32manifest:$PSScriptRoot\installer\setup.manifest"
Build-Setup "$out\Uninstall.exe" $admin
$zip = Join-Path $dist 'app.zip'
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem, System.Core
[IO.Compression.ZipFile]::CreateFromDirectory($out, $zip)
$setup = Join-Path $dist 'ControlCenter-Setup.exe'
Build-Setup $setup $admin, "/resource:$zip,app.zip"

# The key never leaves this PC: Windows holds it and won't export it. If it's lost, make a new one, put its public half in Updater.cs, and install that build by hand once.
$manifest = Join-Path $dist 'update.json'
if (Test-Path $manifest) { Remove-Item $manifest }
$keyName = 'ControlCenterNativeUpdates'
if ([Security.Cryptography.CngKey]::Exists($keyName)) {
    $key = [Security.Cryptography.CngKey]::Open($keyName)
    $public = ($key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob) | ForEach-Object { $_.ToString('X2') }) -join ''
    if (-not (Get-Content "$PSScriptRoot\src\ControlCenter\Updater.cs" -Raw).Contains($public)) { throw "This PC's signing key isn't the one the app trusts." }
    $size = (Get-Item $setup).Length
    $hash = (Get-FileHash $setup -Algorithm SHA256).Hash
    $signer = New-Object Security.Cryptography.ECDsaCng $key
    $signer.HashAlgorithm = [Security.Cryptography.CngAlgorithm]::Sha256
    $signature = [Convert]::ToBase64String($signer.SignData([Text.Encoding]::UTF8.GetBytes("ControlCenterNative update`n$number`n$size`n$hash")))
    [IO.File]::WriteAllText($manifest, (@{ Build = $number; Size = $size; Sha256 = $hash; Signature = $signature } | ConvertTo-Json))
    "Packaged and signed build $number"
} else { "Packaged build $number. This PC has no signing key, so it can't be published as an update." }
