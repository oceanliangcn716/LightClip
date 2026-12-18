Unicode true
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor /FINAL zlib
Name "轻剪 LAN"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\LightClip LAN"
Icon "..\assets\LightClip.ico"
UninstallIcon "..\assets\LightClip.ico"
AutoCloseWindow true
ShowInstDetails nevershow
!include "LogicLib.nsh"
!include "x64.nsh"
!include "MUI2.nsh"
!define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\LightClipLAN"
!define RUN "Software\Microsoft\Windows\CurrentVersion\Run"
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

!macro RequireClosed
  retry:
    System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\LightClip.Windows.v2") p.r0'
    ${If} $0 != 0
      System::Call 'kernel32::CloseHandle(p r0)'
    ${Else}
      FindWindow $0 "" "LightClip group message window"
      StrCmp $0 0 ready
    ${EndIf}
    MessageBox MB_RETRYCANCEL|MB_ICONINFORMATION "请从系统托盘退出正在运行的轻剪，再点「重试」。" /SD IDCANCEL IDRETRY retry
    Abort
  ready:
!macroend

Function .onInit
  !if "${ARCH}" == "arm64"
    ${IfNot} ${IsNativeARM64}
      MessageBox MB_ICONSTOP "此安装包适用于 ARM64 电脑，请使用 Windows x64 版。" /SD IDOK
      Abort
    ${EndIf}
  !else
    ${IfNot} ${RunningX64}
      MessageBox MB_ICONSTOP "轻剪需要 64 位 Windows。" /SD IDOK
      Abort
    ${EndIf}
  !endif
  !insertmacro RequireClosed
FunctionEnd

Function un.onInit
  !insertmacro RequireClosed
FunctionEnd

Section
  SetShellVarContext current
  SetRegView 64
  ClearErrors
  CreateDirectory "$INSTDIR"
  IfErrors failed
  GetTempFileName $1 "$INSTDIR"
  IfErrors failed
  Delete "$1"
  IfErrors failed
  SetOutPath "$1"
  IfErrors failed
  File /r "${PAYLOAD}/*"
  IfErrors failed
  IfFileExists "$1\LightClip.exe" 0 failed
  IfFileExists "$1\LightClipCore.exe" 0 failed
  IfFileExists "$1\LightClip.dll" 0 failed
  IfFileExists "$1\coreclr.dll" 0 failed
  SetOutPath "$INSTDIR"
  IfErrors failed
  IfFileExists "$INSTDIR\app\*.*" 0 activate
  Rename "$INSTDIR\app" "$1.prior"
  IfErrors failed
  activate:
  Rename "$1" "$INSTDIR\app"
  IfErrors 0 installed
  Rename "$1.prior" "$INSTDIR\app"
  failed:
    MessageBox MB_ICONSTOP "轻剪安装未完成，请退出旧版本并检查安装目录权限。" /SD IDOK
    Abort
  installed:
  StrCpy $2 "$1.prior"
  !include "${CLEANUP}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "${ARP}" "DisplayName" "轻剪 LAN"
  WriteRegStr HKCU "${ARP}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${ARP}" "DisplayIcon" "$INSTDIR\app\LightClip.exe"
  WriteRegStr HKCU "${ARP}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${ARP}" "NoModify" 1
  WriteRegDWORD HKCU "${ARP}" "NoRepair" 1
  SetOutPath "$INSTDIR\app"
  CreateShortcut "$SMPROGRAMS\轻剪 LAN.lnk" "$INSTDIR\app\LightClip.exe"
  ClearErrors
  Exec '"$INSTDIR\app\LightClip.exe"'
  IfErrors 0 done
    MessageBox MB_ICONEXCLAMATION "已安装轻剪，请在开始菜单中打开「轻剪 LAN」完成设置。" /SD IDOK
  done:
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  SetRegView 64
  ReadRegStr $0 HKCU "${RUN}" "LightClip"
  ${If} $0 == '"$INSTDIR\app\LightClip.exe" --background'
    DeleteRegValue HKCU "${RUN}" "LightClip"
  ${EndIf}
  DeleteRegKey HKCU "${ARP}"
  Delete "$SMPROGRAMS\轻剪 LAN.lnk"
  StrCpy $2 "$INSTDIR\app"
  !include "${CLEANUP}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
