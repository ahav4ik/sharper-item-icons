param([string]$Destination = (Join-Path $PSScriptRoot 'artifacts/release'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$dll = Join-Path $PSScriptRoot 'bin/Release/net10.0/Codex.SharperItemIcons.dll'
$version = [System.Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3)
if ($version -ne '4.0.6') { throw 'Build version 4.0.6 first.' }
[void][IO.Directory]::CreateDirectory($Destination)
$archive = Join-Path $Destination "SharperItemIcons-$version.zip"
$files = [ordered]@{
    'BepInEx/plugins/Codex.SharperItemIcons.dll' = $dll
    'BepInEx/plugins/SharperItemIcons/LICENSE.txt' = Join-Path $PSScriptRoot 'LICENSE'
    'BepInEx/plugins/SharperItemIcons/README.md' = Join-Path $PSScriptRoot 'README-package.md'
}
$buffer = [IO.MemoryStream]::new()
try {
    $zip = [IO.Compression.ZipArchive]::new($buffer,[IO.Compression.ZipArchiveMode]::Create,$true)
    try {
        foreach ($pair in $files.GetEnumerator()) {
            $entry = $zip.CreateEntry($pair.Key,[IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $stream = $entry.Open()
            try {
                $bytes = [IO.File]::ReadAllBytes($pair.Value)
                $stream.Write($bytes,0,$bytes.Length)
            } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    [IO.File]::WriteAllBytes($archive,$buffer.ToArray())
} finally { $buffer.Dispose() }
Get-FileHash -LiteralPath $archive -Algorithm SHA256 | Format-List Path,Hash
