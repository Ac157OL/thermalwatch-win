param([string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src/ThermalWatch.csproj'
$dist = Join-Path $root 'dist'
$portable = Join-Path $dist 'portable'
$archive = Join-Path $dist 'ThermalWatch-win-x64.zip'
$source = Join-Path $dist 'ThermalWatch-source.zip'
if (Test-Path -LiteralPath $portable) {
    $oldOutput = Get-Item -LiteralPath $portable
    if ($oldOutput.FullName -ne (Join-Path (Resolve-Path -LiteralPath $dist).Path 'portable') -or
        ($oldOutput.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected portable output path' }
    Remove-Item -LiteralPath $oldOutput.FullName -Recurse -Force
}
& $Dotnet restore $project -r win-x64 -p:SelfContained=true --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'NuGet restore failed' }
& $Dotnet publish $project -c Release -r win-x64 --self-contained true --no-restore -o $portable
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
Copy-Item -LiteralPath (Join-Path $root 'README.md'),(Join-Path $root 'THIRD-PARTY-NOTICES.md'),(Join-Path $root 'VALIDATION.md'),(Join-Path $root 'LICENSE') -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $root 'DESIGN.md'),(Join-Path $root 'HardwareMonitor-Integration.md') -Destination $portable -Force
$portableDocs = Join-Path $portable 'docs'
New-Item -ItemType Directory -Path $portableDocs | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'docs/dashboard-demo.png') -Destination $portableDocs
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Verify-Portable.ps1') -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $root 'licenses') -Destination $portable -Recurse -Force
& tar.exe -a -c -f $archive -C $portable .
if ($LASTEXITCODE -ne 0) { throw 'ZIP creation failed' }
Get-FileHash -LiteralPath $archive -Algorithm SHA256
$sourceFiles = @(
    '.gitignore', '.github/workflows/windows.yml', 'LICENSE', 'README.md', 'VALIDATION.md', 'THIRD-PARTY-NOTICES.md',
    'HardwareMonitor-Integration.md', 'DESIGN.md', 'docs/dashboard-demo.png',
    'licenses', 'scripts', 'src/web', 'src/ThermalWatch.csproj', 'src/packages.lock.json',
    'tests/ThermalWatch.Checks.csproj'
)
$sourceFiles += @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter '*.cs' -File | ForEach-Object { 'src/' + $_.Name })
$sourceFiles += @(Get-ChildItem -LiteralPath (Join-Path $root 'tests') -Filter '*.cs' -File | ForEach-Object { 'tests/' + $_.Name })
& tar.exe -a -c -f $source -C $root @sourceFiles
if ($LASTEXITCODE -ne 0) { throw 'Source ZIP creation failed' }
Get-FileHash -LiteralPath $source -Algorithm SHA256
