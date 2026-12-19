$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$folder = Join-Path (Split-Path $PSScriptRoot) 'artifacts'
$files = @()
$pluginDigests = @{}
function Get-ReleaseDigest([string]$file) {
    $stream = [IO.File]::OpenRead($file)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
}
foreach ($id in 'AI','AudioPlayer','VideoPlayer','StatusAdapter','TextCleanup','Notion','FeishuNotes') {
    $name = "CallJot.$id.zip"
    $path = Join-Path $folder $name
    $pluginDigests[$name] = Get-ReleaseDigest $path
    $files += $name
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $names = $zip.Entries | ForEach-Object { $_.FullName.Replace('\','/').TrimStart('./') }
        if ($names -notcontains "CallJot.$id.dll" -or $names -notcontains 'plugin.json' -or $names -contains 'CallJot.exe' -or $names -contains 'CallJot.Contracts.dll') { throw "Invalid plugin $name" }
        if ($id -eq 'AI' -and ($names -notcontains 'Whisper.net.dll' -or $names -notcontains 'runtimes/win-x64/whisper.dll')) { throw 'Missing AI runtime' }
    } finally { $zip.Dispose() }
}
foreach ($edition in 'CallJot','CallJot-Slim') {
    $files += "$edition-Setup-win-x64.exe", "$edition-win-x64.zip"
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $folder "$edition-win-x64.zip"))
    try {
        $names = $zip.Entries | ForEach-Object { $_.FullName.Replace('\','/').TrimStart('./') }
        foreach ($name in 'CallJot.exe','LICENSE','CallJot.pri','CallJot.Contracts.dll','Detection/weixin.rules.json','Detection/qq.rules.json','plugins.sha256') {
            if ($names -notcontains $name) { throw "Missing $name in $edition" }
        }
        if ($names -match '(^|/)(CallJot\.(AI|AudioPlayer|VideoPlayer|StatusAdapter|TextCleanup|Notion|FeishuNotes)\.dll|whisper.*\.dll|ggml.*\.(dll|bin)|settings.json|.*\.(wav|mp3|mp4|wmv|opus|flac))$') { throw "Unexpected payload in $edition" }
        if (($names -contains 'coreclr.dll') -ne ($edition -eq 'CallJot')) { throw 'Runtime profile mismatch' }
        $entry = $zip.Entries | Where-Object Name -eq 'plugins.sha256'
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        foreach ($name in $pluginDigests.Keys) {
            if (!$manifest.ToLowerInvariant().Contains("$($pluginDigests[$name])  $($name.ToLowerInvariant())")) { throw "Plugin mismatch $edition $name" }
        }
    } finally { $zip.Dispose() }
}
$lines = foreach ($name in $files) { "$(Get-ReleaseDigest (Join-Path $folder $name))  $name" }
[IO.File]::WriteAllLines((Join-Path $folder 'SHA256SUMS'), $lines, [Text.Encoding]::ASCII)
$lines
