# Publishes the packaged build on GitHub Releases, where installed copies look for updates.
$ErrorActionPreference = 'Stop'
$number = [int](Get-Content "$PSScriptRoot\build-number.txt")
$files = "$PSScriptRoot\dist\ControlCenter-Setup.exe", "$PSScriptRoot\dist\update.json"
$update = Get-Content $files[1] -Raw | ConvertFrom-Json
if ($update.Build -ne $number -or $update.Sha256 -ne (Get-FileHash $files[0] -Algorithm SHA256).Hash) { throw 'dist is out of date. Run package.ps1 first.' }
if (git -C $PSScriptRoot status --porcelain) { throw 'Commit your changes first, so the release matches the source.' }
$commit = git -C $PSScriptRoot rev-parse HEAD
gh release create "build-$number" $files --repo SpaceJamp/Control-Center --target $commit --title "Build $number" --generate-notes
if ($LASTEXITCODE) { throw 'Publishing failed. Is the commit pushed?' }
