param([string]$Compiler, [string]$PortableFolder, [switch]$SharedRuntime, [switch]$Both)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if ($Both -and ($SharedRuntime -or $PortableFolder)) { throw 'Use -Both without -SharedRuntime or -PortableFolder.' }

function Build-Edition([bool]$SharedRuntime, [string]$PortableFolder) {
    $edition = if ($SharedRuntime) { 'CallJot-Slim' } else { 'CallJot' }
    if (!$PortableFolder) { $PortableFolder = if ($SharedRuntime) { 'CallJot-Slim-win-x64' } else { 'CallJot-Core-win-x64' } }
    $stage = Join-Path (Join-Path $root 'artifacts') $PortableFolder
    if (Test-Path (Join-Path $stage 'Models\ggml-base.bin')) {
        throw 'Use a fresh -PortableFolder. The old directory contains a local model.'
    }
    $payload = Join-Path $temp $edition
    $standalone = (!$SharedRuntime).ToString().ToLowerInvariant()
    dotnet publish $project -c Release -r win-x64 --self-contained $standalone -p:PublishSingleFile=false -p:PublishTrimmed=false -p:CopyOutputSymbolsToPublishDirectory=false -o $payload
    if ($LASTEXITCODE) { throw 'Publish failed' }
    # Windows ML is included by the umbrella SDK. Neither window capture nor any plugin uses it.
    foreach ($name in 'onnxruntime.dll','DirectML.dll','Microsoft.Windows.AI.MachineLearning.dll') {
        $unneeded = Join-Path $payload $name
        if (Test-Path $unneeded) { Remove-Item -LiteralPath $unneeded }
    }
    [IO.File]::WriteAllLines((Join-Path $payload 'plugins.sha256'), $hashes, [Text.Encoding]::ASCII)
    $removal = Join-Path $temp 'remove.nsh'
    # Only uninstall shipped files, even if the user saved recordings in the program folder.
    $lines = foreach ($file in Get-ChildItem -LiteralPath $payload -File -Recurse) {
        'Delete "$INSTDIR\' + $file.FullName.Substring($payload.Length + 1).Replace('$', '$$') + '"'
    }
    $lines += foreach ($directory in Get-ChildItem -LiteralPath $payload -Directory -Recurse | Sort-Object FullName -Descending) {
        'RMDir "$INSTDIR\' + $directory.FullName.Substring($payload.Length + 1).Replace('$', '$$') + '"'
    }
    [IO.File]::WriteAllLines($removal, $lines, [Text.UTF8Encoding]::new($true))
    & $Compiler '/V2' '/INPUTCHARSET' 'UTF8' "/DEDITION=$edition" "/DPUBLISH=$payload" "/DREMOVAL=$removal" (Join-Path $PSScriptRoot 'Recorder.nsi')
    if ($LASTEXITCODE) { throw 'Installer compilation failed' }
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    Copy-Item -Path (Join-Path $payload '*') -Destination $stage -Recurse -Force
    $zip = Join-Path $root "artifacts\$edition-win-x64.zip"
    tar.exe -a -cf $zip -C $payload .
    if ($LASTEXITCODE) { throw 'Portable ZIP creation failed' }
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ('recorder-build-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path (Join-Path $root 'artifacts') -Force | Out-Null
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    if (!$Compiler) {
        $archive = Join-Path $temp 'nsis.7z'
        $url = 'https://github.com/electron-userland/electron-builder-binaries/releases/download/nsis-3.0.4.1/nsis-3.0.4.1.7z'
        curl.exe --fail --silent --show-error --location --proto '=https' --retry 2 --connect-timeout 15 --max-time 150 --output $archive $url
        if ($LASTEXITCODE) { throw 'Unable to download NSIS' }
        $hash = [Convert]::ToBase64String([Security.Cryptography.SHA512]::Create().ComputeHash([IO.File]::ReadAllBytes($archive)))
        if ($hash -ne 'VKMiizYdmNdJOWpRGz4trl4lD++BvYP2irAXpMilheUP0pc93iKlWAoP843Vlraj8YG19CVn0j+dCo/hURz9+Q==') {
            throw 'NSIS checksum mismatch'
        }
        tar.exe -xf $archive -C $temp
        if ($LASTEXITCODE) { throw 'Unable to unpack NSIS' }
        $Compiler = Join-Path $temp 'makensis.exe'
    }
    $Compiler = (Resolve-Path $Compiler).Path
    $project = Join-Path $root 'src\CallJot\CallJot.csproj'
    $hashes = @()
    $plugins = @()
    $capabilities = @{ AudioPlayer='audio.playback'; VideoPlayer='video.playback'; AI='ai.transcription'; StatusAdapter='call.signal'; TextCleanup='transcript.process'; Notion='notes.notion'; FeishuNotes='notes.feishu' }
    foreach ($id in 'AudioPlayer','VideoPlayer','AI','StatusAdapter','TextCleanup','Notion','FeishuNotes') {
        $dir = Join-Path $root "plugins\$id"
        $name = "CallJot.$id"
        dotnet build (Join-Path $dir "$name.csproj") -c Release
        if ($LASTEXITCODE) { throw "Failed to build $name" }
        $bin = Join-Path $dir 'bin\Release\net10.0-windows10.0.19041.0\win-x64'
        $module = Join-Path $temp $id
        New-Item -ItemType Directory -Path $module | Out-Null
        Copy-Item (Join-Path $bin "$name.dll") $module
        $pluginVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $module "$name.dll")).Version.ToString(3)
        $metadata = [ordered]@{ Name = "$name.zip"; PluginVersion = $pluginVersion; ApiMin = 1; ApiMax = 1;
            Architecture = 'x64'; MinimumHost = '1.6.0'; Capability = $capabilities[$id] }
        $plugins += $metadata
        [IO.File]::WriteAllText((Join-Path $module 'plugin.json'), ($metadata | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
        Copy-Item (Join-Path $root 'LICENSE') $module
        if ($id -eq 'AI') {
            Copy-Item (Join-Path $bin 'Whisper.net.dll') $module
            Copy-Item (Join-Path $bin 'Microsoft.Extensions.AI.Abstractions.dll') $module
            Copy-Item (Join-Path $bin 'Models') $module -Recurse
            New-Item -ItemType Directory -Path (Join-Path $module 'runtimes') | Out-Null
            Copy-Item (Join-Path $bin 'runtimes\win-x64') (Join-Path $module 'runtimes') -Recurse
        }
        $archive = Join-Path $root "artifacts\$name.zip"
        # ZIP entry order, metadata and timestamps must be identical for both installers.
        Add-Type -AssemblyName System.IO.Compression
        $stream = [IO.File]::Create($archive)
        try {
            $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
            try {
                foreach ($file in Get-ChildItem $module -File -Recurse | Sort-Object FullName) {
                    $entry = $zip.CreateEntry($file.FullName.Substring($module.Length + 1).Replace('\','/'))
                    $entry.LastWriteTime = [DateTimeOffset]::new(2025,1,1,0,0,0,[TimeSpan]::Zero)
                    $target = $entry.Open()
                    try {
                        $src = $file.OpenRead()
                        try { $src.CopyTo($target) } finally { $src.Dispose() }
                    } finally { $target.Dispose() }
                }
            } finally { $zip.Dispose() }
        } finally { $stream.Dispose() }
        $digest = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes($archive))).Replace('-','')
        $hashes += "$digest  $name.zip"
    }
    [IO.File]::WriteAllText((Join-Path $root 'artifacts\plugin-metadata.json'), ($plugins | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    if ($Both) {
        Build-Edition $true ''
        Build-Edition $false ''
    } else {
        Build-Edition $SharedRuntime.IsPresent $PortableFolder
    }
} finally {
    Remove-Item -LiteralPath $temp -Force -Recurse
}
