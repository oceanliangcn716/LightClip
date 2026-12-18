[CmdletBinding()]
param(
    [string]$DotNetPath = "dotnet",
    [string]$OutputRoot = (Join-Path $PSScriptRoot "..\..\dist\lan4"),
    [string]$CoreX64 = (Join-Path $PSScriptRoot "..\..\dist\lan4\LightClipCore-amd64.exe"),
    [string]$CoreArm64 = (Join-Path $PSScriptRoot "..\..\dist\lan4\LightClipCore-arm64.exe")
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "LightClip.v2.csproj"
$targets = @(
    @{ Rid = "win-x64"; Platform = "x64"; Name = "LightClip-Windows-x64-1.0.1"; Core = $CoreX64 },
    @{ Rid = "win-arm64"; Platform = "ARM64"; Name = "LightClip-Windows-arm64-1.0.1"; Core = $CoreArm64 }
)

foreach ($target in $targets) {
    if (-not (Test-Path -LiteralPath $target.Core -PathType Leaf)) {
        throw "Missing architecture-matched core: $($target.Core)"
    }

    $output = Join-Path $OutputRoot $target.Name
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    & $DotNetPath publish $project -c Release -r $target.Rid --self-contained true `
        -p:Platform=$($target.Platform) -p:PublishTrimmed=false -o $output
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $($target.Rid)"
    }

    Copy-Item -LiteralPath $target.Core -Destination (Join-Path $output "LightClipCore.exe") -Force
}

Write-Host "Published Windows v2 packages under $OutputRoot"
