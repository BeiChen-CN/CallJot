Unicode true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 16
!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh
; Retain the installation and startup identifiers used by previous releases.
!define APP "WeChatCallRecorder"
!define EXE "CallJot.exe"
!define TITLE "声笺 · CallJot"
!define RUN "Software\Microsoft\Windows\CurrentVersion\Run"
!define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP}"
!define STARTUP '"$INSTDIR\${EXE}" --tray'
!if "${EDITION}" == "CallJot-Slim"
    !define PRODUCT "${TITLE} 精简版"
    !define MODEL_NOTE "需要 .NET 10 桌面运行时 (x64)。播放器和 AI 插件单独安装。"
!else
    !define PRODUCT "${TITLE}"
    !define MODEL_NOTE "支持音视频录制。播放器和 AI 插件单独安装。"
!endif
Name "${PRODUCT}"
OutFile "..\artifacts\${EDITION}-Setup-win-x64.exe"
InstallDir "$LOCALAPPDATA\Programs\CallJot"
InstallDirRegKey HKCU "${ARP}" "InstallLocation"
Icon "..\src\CallJot\Assets\CallJot.ico"
UninstallIcon "..\src\CallJot\Assets\CallJot.ico"
ShowInstDetails nevershow
!define MUI_WELCOMEPAGE_TITLE "安装${PRODUCT}"
!define MUI_WELCOMEPAGE_TEXT "${MODEL_NOTE}$\r$\n$\r$\n首次安装默认登录后启动至托盘，可在设置中关闭。录音开始前仍需确认。"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "打开${TITLE}"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

!macro Prepare
    ${IfNot} ${RunningX64}
        MessageBox MB_OK|MB_ICONSTOP "需要 64 位 Windows。" /SD IDOK
        Abort
    ${EndIf}
    SetRegView 64
    SetShellVarContext current
    StrCpy $1 "${EXE}"
    IfFileExists "$INSTDIR\$1" check
    StrCpy $1 "${APP}.exe"
    IfFileExists "$INSTDIR\$1" 0 done
check:
    ClearErrors
    FileOpen $0 "$INSTDIR\$1" a
    IfErrors locked
    FileClose $0
    Goto done
locked:
    MessageBox MB_OK|MB_ICONSTOP "请先从托盘退出${TITLE}。" /SD IDOK
    Abort
done:
!macroend

Function .onInit
    !insertmacro Prepare
FunctionEnd
Function un.onInit
    !insertmacro Prepare
FunctionEnd

Section "安装"
    SetOutPath "$INSTDIR"
    File /r "${PUBLISH}\*"
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    CreateShortcut "$SMPROGRAMS\${TITLE}.lnk" "$INSTDIR\${EXE}"
    ReadRegStr $0 HKCU "${ARP}" "InstallLocation"
    ReadRegStr $1 HKCU "${RUN}" "${APP}"
    ${If} $0 == ""
    ${OrIf} $1 == '"$INSTDIR\${APP}.exe" --tray'
        WriteRegStr HKCU "${RUN}" "${APP}" '${STARTUP}'
    ${EndIf}
    ${If} $0 == "$INSTDIR"
        Delete "$SMPROGRAMS\微信通话录音.lnk"
        Delete "$INSTDIR\${APP}.exe"
        Delete "$INSTDIR\${APP}.dll"
        Delete "$INSTDIR\${APP}.pdb"
        Delete "$INSTDIR\${APP}.pri"
        Delete "$INSTDIR\${APP}.deps.json"
        Delete "$INSTDIR\${APP}.runtimeconfig.json"
        Delete "$INSTDIR\Assets\Recorder.png"
        Delete "$INSTDIR\Assets\Recorder.ico"
    ${EndIf}
    WriteRegStr HKCU "${ARP}" "DisplayName" "${PRODUCT}"
    WriteRegStr HKCU "${ARP}" "DisplayVersion" "1.3.0"
    WriteRegStr HKCU "${ARP}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${ARP}" "DisplayIcon" "$INSTDIR\${EXE}"
    WriteRegStr HKCU "${ARP}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegDWORD HKCU "${ARP}" "NoModify" 1
    WriteRegDWORD HKCU "${ARP}" "NoRepair" 1
SectionEnd

Section "Uninstall"
    ReadRegStr $0 HKCU "${RUN}" "${APP}"
    ${If} $0 == '${STARTUP}'
        DeleteRegValue HKCU "${RUN}" "${APP}"
    ${EndIf}
    DeleteRegKey HKCU "${ARP}"
    Delete "$SMPROGRAMS\${TITLE}.lnk"
    !include "${REMOVAL}"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
