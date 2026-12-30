Target amd64-unicode
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor /SOLID lzma
!include MUI2.nsh
!include LogicLib.nsh
!include WinVer.nsh

Name "Rewind Cat"
OutFile "build\RewindCat-win-x64.exe"
InstallDir "$LOCALAPPDATA\Programs\Reelback"
BrandingText "Rewind Cat ${version}"
VIProductVersion "${version}.0"
VIAddVersionKey "ProductName" "Rewind Cat"
VIAddVersionKey "FileDescription" "Rewind Cat Setup"
VIAddVersionKey "FileVersion" "${version}"
VIAddVersionKey "LegalCopyright" "Rewind Cat"
!define MUI_ICON "Art\Reelback.ico"
!define MUI_UNICON "Art\Reelback.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "build\wizard.bmp"
!define MUI_WELCOMEPAGE_TITLE "Install Rewind Cat"
!define MUI_WELCOMEPAGE_TEXT "Save what just happened. One shortcut saves a replay of your windows and audio. Clips and speech recognition stay on your PC.$\r$\n$\r$\nSetup installs Rewind Cat ${version} for your account and the Microsoft Visual C++ runtime if needed.$\r$\n$\r$\nAlready have Rewind Cat? Setup updates it in place and keeps your settings and saved clips."
!define MUI_FINISHPAGE_RUN "$INSTDIR\Rewind Cat.exe"
!define MUI_FINISHPAGE_TEXT "Rewind Cat ${version} is ready. Open it to set up replay or continue with your existing settings."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

!define uninstall "Software\Microsoft\Windows\CurrentVersion\Uninstall\Reelback"
!define webview "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"

!macro CheckClosed
  ; An update can start Setup just before the app releases its event.
  StrCpy $1 20
  checkApp:
  System::Call 'kernel32::OpenEventW(i 0x100000, i 0, w "Local\Reelback.Open") p.r0'
  ${If} $0 != 0
    System::Call 'kernel32::CloseHandle(p r0)'
    ${If} $1 > 0
      IntOp $1 $1 - 1
      Sleep 100
      Goto checkApp
    ${EndIf}
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Quit Rewind Cat in the system tray, then choose Retry." /SD IDCANCEL IDRETRY checkApp
    Abort
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "Rewind Cat needs 64-bit Windows 10 or 11." /SD IDOK
    Abort
  ${EndIf}
  SetRegView 32
  ReadRegStr $0 HKLM "${webview}" "pv"
  ReadRegStr $1 HKCU "${webview}" "pv"
  SetRegView 64
  ${If} $0 == ""
  ${AndIf} $1 == ""
    MessageBox MB_OK|MB_ICONINFORMATION "Rewind Cat needs the Microsoft Edge WebView2 Runtime to open its library. If it is missing, install the x64 Evergreen Runtime from Microsoft before opening Rewind Cat." /SD IDOK
  ${EndIf}
FunctionEnd

Section "Rewind Cat"
  !insertmacro CheckClosed
  SetRegView 64
  ${IfNot} ${FileExists} "$SYSDIR\vcruntime140_1.dll"
  ${OrIfNot} ${FileExists} "$SYSDIR\vcomp140.dll"
  ${OrIfNot} ${FileExists} "$SYSDIR\msvcp140.dll"
    InitPluginsDir
    File /oname=$PLUGINSDIR\VC_redist.x64.exe "build\deps\VC_redist.x64.exe"
    ExecWait '"$PLUGINSDIR\VC_redist.x64.exe" /install /passive /norestart' $0
    ${If} $0 != 0
    ${AndIf} $0 != 3010
    ${AndIf} $0 != 1638
      MessageBox MB_OK|MB_ICONEXCLAMATION "Install Microsoft Visual C++ 2022 Redistributable (x64) to enable local transcripts." /SD IDOK
    ${EndIf}
  ${EndIf}
  SetOutPath "$INSTDIR"
  File /r "build\win-x64\*"
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Reelback"
  ${If} $0 == '"$INSTDIR\Reelback.exe" --login'
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Reelback" '"$INSTDIR\Rewind Cat.exe" --login'
  ${EndIf}
  Delete "$INSTDIR\Reelback.exe"
  Delete "$INSTDIR\Reelback.dll"
  Delete "$INSTDIR\Reelback.deps.json"
  Delete "$INSTDIR\Reelback.runtimeconfig.json"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  Delete "$SMPROGRAMS\Reelback.lnk"
  CreateShortcut "$SMPROGRAMS\Rewind Cat.lnk" "$INSTDIR\Rewind Cat.exe"
  WriteRegStr HKCU "${uninstall}" "DisplayName" "Rewind Cat"
  WriteRegStr HKCU "${uninstall}" "DisplayVersion" "${version}"
  WriteRegStr HKCU "${uninstall}" "DisplayIcon" "$INSTDIR\Rewind Cat.exe"
  WriteRegStr HKCU "${uninstall}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${uninstall}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${uninstall}" "NoModify" 1
  WriteRegDWORD HKCU "${uninstall}" "NoRepair" 1
SectionEnd

Function un.onInit
  !insertmacro CheckClosed
FunctionEnd

Section "Uninstall"
  SetRegView 64
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Reelback"
  DeleteRegKey HKCU "${uninstall}"
  Delete "$SMPROGRAMS\Rewind Cat.lnk"
  !include "build\remove.nsh"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
