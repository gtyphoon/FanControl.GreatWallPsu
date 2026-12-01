# Build the GreatWall GW-EPS750SC FanControl plugin.
#
# Default: dotnet SDK -> netstandard2.0 assembly (loads in both the .NET 10 and
# the .NET Framework 4.8 builds of FanControl).
# Fallback: csc.exe from .NET Framework (only if the dotnet SDK is missing).
#
# The compile-time reference FanControl.Plugins.dll is NOT shipped with this repo.
# Copy it from your FanControl install into src\sdk\ once. This script also looks for it at
# ..\..\_fancontrol_sdk\app\ before giving up.
#
# Usage:  pwsh -File build.ps1
#         pwsh -File build.ps1 -Deploy -PluginsDir "C:\Program Files\FanControl\Plugins"

param(
    [string]$Root = $PSScriptRoot,
    [string]$Sdk  = '',            # 目录（含 FanControl.Plugins.dll），留空自动找
    [string]$PluginsDir = '',      # -Deploy 必填
    [switch]$Deploy
)

$ErrorActionPreference = 'Stop'
$out   = Join-Path $Root 'FanControl.GreatWallPsu.dll'
$built = Join-Path $Root 'src\bin\Release\FanControl.GreatWallPsu.dll'

# ---- 找 FanControl.Plugins.dll ----
if (-not $Sdk) {
    $candidates = @(
        (Join-Path $Root 'src\sdk'),
        (Resolve-Path (Join-Path $Root '..\_fancontrol_sdk\app') -ErrorAction SilentlyContinue),
        'C:\Program Files\FanControl',
        'C:\Program Files (x86)\FanControl'
    ) | Where-Object { $_ -and (Test-Path (Join-Path $_ 'FanControl.Plugins.dll')) } | Select-Object -First 1

    if (-not $candidates) {
        throw @"
找不到 FanControl.Plugins.dll。
请从你的 FanControl 安装目录把它复制到：
    $(Join-Path $Root 'src\sdk')\FanControl.Plugins.dll
然后用 -Sdk 指定其它目录也行。
"@
    }
    $Sdk = $candidates
}
"using SDK: $Sdk"

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnet) {
    Push-Location (Join-Path $Root 'src')
    try {
        # 末尾带反斜杠，csproj 里是 $(FanControlSdkDir)FanControl.Plugins.dll 的直接拼接
        & dotnet build -c Release -v m "-p:FanControlSdkDir=$($Sdk.TrimEnd('\'))\"
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }
    } finally { Pop-Location }
    Copy-Item $built $out -Force
}
else {
    $csc = @(
        'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
        'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $csc) { throw 'neither dotnet SDK nor csc.exe found' }

    # FanControl.Plugins.dll targets netstandard2.0 -> need the netstandard facade
    $facade = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\Facades\netstandard.dll'
    $refs = @((Join-Path $Sdk 'FanControl.Plugins.dll'))
    if (Test-Path $facade) { $refs += $facade }

    $argList = @('/nologo', '/target:library', '/platform:anycpu', '/optimize+', '/langversion:7.3', "/out:$out")
    foreach ($r in $refs) { $argList += "/reference:$r" }
    $argList += (Join-Path $Root 'src\GreatWallPsuPlugin.cs')

    & $csc @argList
    if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
}

"build ok: $out  ($((Get-Item $out).Length) bytes)"

if ($Deploy) {
    if (-not $PluginsDir) { throw '-Deploy 需要同时给 -PluginsDir "<FanControl 的 Plugins 目录>"' }
    if (-not (Test-Path $PluginsDir)) { throw "Plugins dir not found: $PluginsDir" }
    # 清掉早期错误命名的旧副本，避免同一插件被加载两次
    Remove-Item (Join-Path $PluginsDir 'GreatWallPsuPlugin.dll') -Force -ErrorAction SilentlyContinue
    Copy-Item $out (Join-Path $PluginsDir 'FanControl.GreatWallPsu.dll') -Force
    "deployed to: $PluginsDir"

    # FanControl 界面里「安装插件」只接受 zip，且要求包内文件名形如 FanControl.<名字>.dll
    $zip   = Join-Path $Root 'FanControl.GreatWallPsu.zip'
    $stage = Join-Path $env:TEMP 'fczip'
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory $stage | Out-Null
    Copy-Item $out $stage
    Compress-Archive -Path (Join-Path $stage 'FanControl.GreatWallPsu.dll') -DestinationPath $zip -Force
    "zip: $zip"
}
