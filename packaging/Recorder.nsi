Unicode true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 16
!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh
!include nsDialogs.nsh
!include FileFunc.nsh
Var DesktopChoice
Var StartupChoice
Var DesktopBox
Var StartupBox
Var PreviousDir
Var OwnDesktopLink
Var AudioChoice
Var VideoChoice
Var AiChoice
Var AudioBox
Var VideoBox
Var AiBox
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
!define MUI_WELCOMEPAGE_TEXT "${MODEL_NOTE}$\r$\n$\r$\n可选择安装位置、桌面快捷方式和开机自启动。"
!insertmacro MUI_PAGE_WELCOME
!define MUI_DIRECTORYPAGE_TEXT_TOP "选择安装文件夹。已有录音和设置保留在原位置。"
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE ValidateDestination
!insertmacro MUI_PAGE_DIRECTORY
Page custom OptionsPage SaveOptions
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
!macroend

!macro CheckUnlocked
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
    ReadRegStr $PreviousDir HKCU "${ARP}" "InstallLocation"
    ClearErrors
    ReadRegDWORD $OwnDesktopLink HKCU "${ARP}" "DesktopShortcut"
    IfErrors 0 +2
    StrCpy $OwnDesktopLink -1
    StrCpy $DesktopChoice ${BST_CHECKED}
    StrCpy $StartupChoice ${BST_CHECKED}
    StrCpy $AudioChoice 0
    StrCpy $VideoChoice 0
    StrCpy $AiChoice 0
    ${If} $PreviousDir != ""
        ${If} $OwnDesktopLink == 0
            StrCpy $DesktopChoice ${BST_UNCHECKED}
        ${EndIf}
        ReadRegStr $0 HKCU "${RUN}" "${APP}"
        ${If} $0 == ""
            StrCpy $StartupChoice ${BST_UNCHECKED}
        ${EndIf}
    ${EndIf}
    ${GetParameters} $0
    ${GetOptions} $0 "/DESKTOP=" $1
    ${If} $1 == "0"
    ${OrIf} $1 == "1"
        StrCpy $DesktopChoice $1
    ${EndIf}
    ${GetOptions} $0 "/AUTOSTART=" $1
    ${If} $1 == "0"
    ${OrIf} $1 == "1"
        StrCpy $StartupChoice $1
    ${EndIf}
FunctionEnd

Function ValidateDestination
    ${If} $INSTDIR != $PreviousDir
    ${AndIf} ${FileExists} "$INSTDIR\*.*"
        MessageBox MB_ICONEXCLAMATION|MB_OK "请选择空文件夹，以免覆盖已有文件。" /SD IDOK
        SetErrorLevel 2
        Abort
    ${EndIf}
    !insertmacro CheckUnlocked
    SetErrorLevel 0
FunctionEnd

Function OptionsPage
    !insertmacro MUI_HEADER_TEXT "安装选项" "选择快捷方式和登录后的启动方式。"
    nsDialogs::Create 1018
    Pop $0
    ${If} $0 == error
        Abort
    ${EndIf}
    ${NSD_CreateLabel} 0 5u 100% 13u "安装位置"
    Pop $0
    ${NSD_CreateLabel} 0 20u 100% 28u "$INSTDIR"
    Pop $0
    ${NSD_CreateCheckbox} 0 53u 100% 16u "创建桌面快捷方式（CallJot）"
    Pop $DesktopBox
    ${NSD_SetState} $DesktopBox $DesktopChoice
    ${NSD_CreateCheckbox} 0 81u 100% 16u "开机自启动至托盘"
    Pop $StartupBox
    ${NSD_SetState} $StartupBox $StartupChoice
    ${NSD_CreateLabel} 0 103u 100% 15u "可选插件 · 首次打开后确认下载，可全部跳过"
    Pop $0
    ${NSD_CreateCheckbox} 0 122u 34% 16u "音频播放器"
    Pop $AudioBox
    ${NSD_SetState} $AudioBox $AudioChoice
    ${NSD_CreateCheckbox} 35% 122u 34% 16u "视频播放器"
    Pop $VideoBox
    ${NSD_SetState} $VideoBox $VideoChoice
    ${NSD_CreateCheckbox} 70% 122u 30% 16u "AI 转写"
    Pop $AiBox
    ${NSD_SetState} $AiBox $AiChoice
    GetFunctionAddress $1 SaveOptions
    nsDialogs::OnBack $1
    nsDialogs::Show
FunctionEnd

Function SaveOptions
    ${NSD_GetState} $DesktopBox $DesktopChoice
    ${NSD_GetState} $StartupBox $StartupChoice
    ${NSD_GetState} $AudioBox $AudioChoice
    ${NSD_GetState} $VideoBox $VideoChoice
    ${NSD_GetState} $AiBox $AiChoice
FunctionEnd

Function un.onInit
    !insertmacro Prepare
    !insertmacro CheckUnlocked
FunctionEnd

Section "安装"
    Call ValidateDestination
    SetOutPath "$INSTDIR"
    File /r "${PUBLISH}\*"
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    CreateShortcut "$SMPROGRAMS\${TITLE}.lnk" "$INSTDIR\${EXE}"
    ${If} $DesktopChoice == ${BST_CHECKED}
        ClearErrors
        CreateShortcut "$DESKTOP\CallJot.lnk" "$INSTDIR\${EXE}"
        IfErrors 0 +3
        MessageBox MB_ICONEXCLAMATION|MB_OK "未能创建桌面快捷方式，请检查桌面权限。" /SD IDOK
        StrCpy $DesktopChoice 0
    ${ElseIf} $OwnDesktopLink == 1
        Delete "$DESKTOP\CallJot.lnk"
    ${EndIf}
    WriteRegDWORD HKCU "${ARP}" "DesktopShortcut" $DesktopChoice
    ${If} $AudioChoice == 1
    ${OrIf} $VideoChoice == 1
    ${OrIf} $AiChoice == 1
        WriteRegStr HKCU "${ARP}" "RequestedPlugins" "$AudioChoice$VideoChoice$AiChoice"
    ${ElseIfNot} ${Silent}
        DeleteRegValue HKCU "${ARP}" "RequestedPlugins"
    ${EndIf}
    ReadRegStr $1 HKCU "${RUN}" "${APP}"
    ${If} $StartupChoice == ${BST_CHECKED}
        WriteRegStr HKCU "${RUN}" "${APP}" '${STARTUP}'
    ${ElseIf} $1 == '"$PreviousDir\${EXE}" --tray'
    ${OrIf} $1 == '"$PreviousDir\${APP}.exe" --tray'
    ${OrIf} $1 == '${STARTUP}'
        DeleteRegValue HKCU "${RUN}" "${APP}"
    ${EndIf}
    ${If} $PreviousDir == "$INSTDIR"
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
    WriteRegStr HKCU "${ARP}" "DisplayVersion" "1.7.0"
    WriteRegStr HKCU "${ARP}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${ARP}" "DisplayIcon" "$INSTDIR\${EXE}"
    WriteRegStr HKCU "${ARP}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegDWORD HKCU "${ARP}" "NoModify" 1
    WriteRegDWORD HKCU "${ARP}" "NoRepair" 1
SectionEnd

Section "Uninstall"
    ReadRegStr $PreviousDir HKCU "${ARP}" "InstallLocation"
    ${If} $PreviousDir == $INSTDIR
    ReadRegStr $0 HKCU "${RUN}" "${APP}"
    ${If} $0 == '${STARTUP}'
        DeleteRegValue HKCU "${RUN}" "${APP}"
    ${EndIf}
    ReadRegDWORD $OwnDesktopLink HKCU "${ARP}" "DesktopShortcut"
    ${If} $OwnDesktopLink == 1
        Delete "$DESKTOP\CallJot.lnk"
    ${EndIf}
    DeleteRegKey HKCU "${ARP}"
    Delete "$SMPROGRAMS\${TITLE}.lnk"
    ${EndIf}
    !include "${REMOVAL}"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
