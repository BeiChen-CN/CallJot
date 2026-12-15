# Runs only in a disposable GitHub-hosted Windows profile, never in the user's account.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Installer rehearsal requires a disposable GitHub-hosted runner.'
}
$root = Split-Path $PSScriptRoot
$app = Join-Path $env:LOCALAPPDATA 'Programs\CallJot'
$reg = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\WeChatCallRecorder'
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
function Read-StartupValue {
    (Get-ItemProperty -LiteralPath $run -Name WeChatCallRecorder -ErrorAction SilentlyContinue).WeChatCallRecorder
}
$shortcut = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'CallJot.lnk'
function Invoke-Setup([string]$Path, [string]$Options = '/S') {
    $process = Start-Process -FilePath $Path -ArgumentList $Options -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "Installer failed with exit code $($process.ExitCode)" }
}
foreach ($name in 'CallJot-Slim','CallJot') {
    if ((Test-Path $app) -or (Test-Path $reg) -or (Read-StartupValue)) { throw 'Existing installation detected' }
    $setup = Join-Path $root "artifacts\$name-Setup-win-x64.exe"
    Invoke-Setup $setup
    if (!(Test-Path "$app\CallJot.exe") -or !(Test-Path "$app\e_sqlite3.dll") -or !(Test-Path $reg)) { throw 'Incomplete installation' }
    if ((Read-StartupValue) -ne ('"' + $app + '\CallJot.exe" --tray')) { throw 'Unexpected sign-in command' }
    if (!(Test-Path $shortcut)) { throw 'Missing English desktop shortcut' }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    if ($link.TargetPath -ne "$app\CallJot.exe") { throw 'Unexpected shortcut target' }
    Remove-ItemProperty -LiteralPath $run -Name WeChatCallRecorder
    $media = Join-Path $app 'upgrade-test.wav'
    [IO.File]::WriteAllText($media, 'fixture')
    Invoke-Setup $setup
    if (Read-StartupValue) { throw 'Reinstall re-enabled startup' }
    Invoke-Setup "$app\Uninstall.exe"
    if ((Test-Path "$app\CallJot.exe") -or (Test-Path $reg) -or [IO.File]::ReadAllText($media) -ne 'fixture') { throw 'Uninstall failed' }
    Remove-Item -LiteralPath $media
    if (!(Get-ChildItem -Force -LiteralPath $app)) { [IO.Directory]::Delete($app) }
    if (Test-Path $shortcut) { throw 'Desktop shortcut remained after uninstall' }
    $custom = Join-Path $env:RUNNER_TEMP 'Custom Folder\CallJot'
    Invoke-Setup $setup "/S /DESKTOP=0 /AUTOSTART=0 /D=$custom"
    if (!(Test-Path "$custom\CallJot.exe") -or (Test-Path $shortcut) -or (Read-StartupValue)) { throw 'Custom install opt-out failed' }
    Invoke-Setup $setup '/S /DESKTOP=1 /AUTOSTART=0'
    if (!(Test-Path $shortcut) -or (Read-StartupValue)) { throw 'Desktop-only selection failed' }
    Invoke-Setup $setup '/S /DESKTOP=0 /AUTOSTART=1'
    if ((Test-Path $shortcut) -or (Read-StartupValue) -ne ('"' + $custom + '\CallJot.exe" --tray')) { throw 'Autostart-only selection failed' }
    Invoke-Setup "$custom\Uninstall.exe"
    if ((Test-Path $shortcut) -or (Read-StartupValue)) { throw 'Uninstall left launch options behind' }
    Write-Output "$name clean install, over-install and uninstall passed"
}
