param(
    [string]$Output = "artifacts/linux-x64",
    [string]$Architecture = "linux-x64",
    [string]$Version = "",
    [switch]$FrameworkDependent
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "src/Mosaic.Server/Mosaic.Server.csproj"
$outputPath = [IO.Path]::GetFullPath((Join-Path $root $Output))
if (Test-Path -LiteralPath $outputPath) { Remove-Item -Recurse -Force -LiteralPath $outputPath }
New-Item -ItemType Directory -Force -Path $outputPath | Out-Null
$arguments = @("publish", $project, "-c", "Release", "-r", $Architecture, "-o", $outputPath, "--self-contained", (-not $FrameworkDependent).ToString().ToLowerInvariant(), "-p:UseAppHost=true")
if ($Version) { $arguments += "-p:Version=$Version" }
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败，退出码 $LASTEXITCODE" }
$archive = "$outputPath.tar.gz"
$sums = Join-Path (Split-Path $archive -Parent) "SHA256SUMS"
if (Test-Path -LiteralPath $archive) { Remove-Item -Force -LiteralPath $archive }
if (Test-Path -LiteralPath $sums) { Remove-Item -Force -LiteralPath $sums }
& tar -czf $archive -C $outputPath .
if ($LASTEXITCODE -ne 0) { throw "tar.gz 打包失败。" }
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
Set-Content -LiteralPath $sums -Value "$hash  $([IO.Path]::GetFileName($archive))" -Encoding ascii -NoNewline
Push-Location (Split-Path $archive -Parent)
try {
    & sha256sum -c (Split-Path $sums -Leaf)
    if ($LASTEXITCODE -ne 0) { throw "SHA256SUMS 验证失败，请安装 Git for Windows 提供的 sha256sum。" }
} finally { Pop-Location }
Write-Host "已发布并校验：$archive"
Write-Host "校验清单：$sums"
