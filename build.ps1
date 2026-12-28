param(
    [Parameter(Mandatory)][string]$GamePath,
    [string]$AnalyzerPath,
    [string]$DotNet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$game = (Resolve-Path -LiteralPath $GamePath).Path
$exe = Get-Item -LiteralPath (Join-Path $game 'EscapeFromTarkov.exe')
if ($exe.VersionInfo.FilePrivatePart -ne 48982) { throw 'Expected SPT 5.0.x client build 48982.' }
foreach ($ref in 'interop/Assembly-CSharp.dll','core/BepInEx.Unity.IL2CPP.dll','plugins/sptushonka/SPTushonka.Reflection.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $game "BepInEx/$ref"))) { throw "Missing SPT reference $ref" }
}
$options = @('-c','Release','--nologo',"-p:GameDir=$game",'-p:UseSharedCompilation=false')
if ($AnalyzerPath) {
    $a = (Resolve-Path -LiteralPath $AnalyzerPath).Path
    $options += "-p:SPTAnalyzer=$a"
}
& $DotNet build (Join-Path $PSScriptRoot 'SharperItemIcons.csproj') @options
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
Write-Output (Join-Path $PSScriptRoot 'bin/Release/net10.0/Codex.SharperItemIcons.dll')
