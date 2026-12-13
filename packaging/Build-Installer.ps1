param([string]$Compiler, [string]$PortableFolder, [switch]$Lite)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$edition = if ($Lite) { 'CallJot-Lite' } else { 'CallJot' }
if (!$PortableFolder) { $PortableFolder = "$edition-win-x64" }
$stage = Join-Path (Join-Path $root 'artifacts') $PortableFolder
$includeModel = !$Lite
if ($Lite -and (Test-Path (Join-Path $stage 'Models\ggml-base.bin'))) {
    throw 'The Lite output directory already contains a model. Choose a fresh -PortableFolder.'
}
$temp = Join-Path ([IO.Path]::GetTempPath()) ('recorder-build-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path (Join-Path $root 'artifacts') -Force | Out-Null
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    if (!$Compiler) {
        $archive = Join-Path $temp 'nsis.7z'
        $url = 'https://github.com/electron-userland/electron-builder-binaries/releases/download/nsis-3.0.4.1/nsis-3.0.4.1.7z'
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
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
    $payload = Join-Path $temp 'publish'
    dotnet publish $project -c Release -r win-x64 --self-contained true "-p:IncludeWhisperModel=$includeModel" -p:PublishSingleFile=false -p:PublishTrimmed=false -p:CopyOutputSymbolsToPublishDirectory=false -o $payload
    if ($LASTEXITCODE) { throw 'Publish failed' }
    if ((Test-Path (Join-Path $payload 'Models\ggml-base.bin')) -ne $includeModel) {
        throw 'Unexpected Whisper model contents in publish output.'
    }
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
} finally {
    Remove-Item -LiteralPath $temp -Force -Recurse
}
