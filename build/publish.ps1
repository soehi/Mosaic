param([string]$Configuration = 'Release', [switch]$UseV2Feed)
$ErrorActionPreference = 'Stop'
$mosaicRoot = Split-Path $PSScriptRoot -Parent
Push-Location $mosaicRoot
try {
    $mosaicRestoreArgs = @()
    if ($UseV2Feed) { $mosaicRestoreArgs = @('--configfile', (Join-Path $PSScriptRoot 'NuGet-v2.config')) }
    dotnet restore Mosaic.sln --locked-mode -m:1 @mosaicRestoreArgs
    if ($LASTEXITCODE) { throw 'Restore failed.' }
    dotnet restore src/Mosaic.Desktop -r win-x64 -p:SelfContained=true --no-dependencies --locked-mode -m:1 @mosaicRestoreArgs
    if ($LASTEXITCODE) { throw 'Self-contained runtime restore failed.' }
    # PowerShell 5.1 cannot parse release-content.ps1 on a zh-CN host (UTF-8 without BOM);
    # the tracked python port runs the identical checks and rewrites the manifest.
    & python -I (Join-Path $mosaicRoot 'scripts/release_content_verify.py')
    if ($LASTEXITCODE) { throw 'Release content verification failed.' }
    dotnet publish src/Mosaic.Desktop -c $Configuration -r win-x64 --self-contained true -p:MosaicPublishedBuild=true --no-restore -m:1 -o artifacts/local-run
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    # Ship the repo license and the third-party notices with the published payload so the
    # MSI carries them into the install folder. Both files are generated/updated at release time.
    Copy-Item (Join-Path $mosaicRoot 'LICENSE') (Join-Path $mosaicRoot 'artifacts/local-run/LICENSE') -Force
    Copy-Item (Join-Path $mosaicRoot 'THIRD_PARTY_NOTICES.md') (Join-Path $mosaicRoot 'artifacts/local-run/THIRD_PARTY_NOTICES.md') -Force
    # PowerShell 5.1 cannot parse release-content.ps1 on a zh-CN host (UTF-8 without BOM);
    # the tracked python port already runs the identical checks and rewrites the manifest.
    & python -I (Join-Path $mosaicRoot 'scripts/release_content_verify.py')
    if ($LASTEXITCODE) { throw 'Release content verification failed.' }
} finally { Pop-Location }
