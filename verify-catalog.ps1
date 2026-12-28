# Regression guard for the SPT 5 Check crash in 4.0.0. Does not run the game or load the plugin.
param(
    [Parameter(Mandatory)][string]$GamePath,
    [string]$PluginPath = (Join-Path $PSScriptRoot 'bin/Release/net10.0/Codex.SharperItemIcons.dll')
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $GamePath 'BepInEx/core/Mono.Cecil.dll')
$module = [Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $PluginPath).Path)
try {
    $calls = foreach ($type in $module.GetTypes()) {
        foreach ($method in $type.Methods) {
            if (!$method.HasBody) { continue }
            foreach ($step in $method.Body.Instructions) {
                if ($step.Operand -is [Mono.Cecil.MethodReference]) {
                    [pscustomobject]@{ Method=$method.Name; Call=$step.Operand.FullName }
                }
            }
        }
    }
    $unsafe = @($calls | Where-Object {
        $_.Call -match 'Il2CppSystem\.Object::ToString\(\)|ItemTemplate::get_ParentId\(\)' -or
        ($_.Method -eq 'AppendTemplateRevision' -and $_.Call -match 'StringBuilder::Append\(System.Object\)')
    })
    if ($unsafe.Count) { throw "Unsafe catalog conversion(s) in $($module.Assembly.Name.Version): $($unsafe.Method -join ', ')" }
    $typed = $calls | Where-Object { $_.Method -eq 'IdText' -and $_.Call -eq 'System.String EFT.MongoID::op_Implicit(EFT.MongoID)' }
    $parent = $calls | Where-Object { $_.Method -eq 'AppendTemplateRevision' -and $_.Call -match 'ItemTemplate::get_Parent\(\)' }
    if (!$typed -or !$parent) { throw 'Missing typed catalog ID or parent lookup.' }
    $blits = @($calls | Where-Object { $_.Call -match 'UnityEngine.Graphics::Blit' })
    if ($blits.Count -eq 0 -or @($blits | Where-Object {
        $_.Call -ne 'System.Void UnityEngine.Graphics::Blit(UnityEngine.Texture,UnityEngine.RenderTexture)'
    }).Count) { throw 'Expected the native two-argument Blit overload on build 48982.' }
    foreach ($provider in 'NormalizeCapture','DecodeImage') {
        if (!($calls | Where-Object { $_.Method -eq $provider -and $_.Call -match '::CreateModelSprite\(' })) {
            throw "Missing shared display size calculation in $provider."
        }
    }
    Write-Output "Catalog IL regression check passed for $($module.Assembly.Name.Version)"
} finally {
    $module.Dispose()
}

