Unicode true
!include "MUI2.nsh"
Name "ChatGptBridge Router"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\ChatGptBridgePersonalRouter"
RequestExecutionLevel user
ShowInstDetails show
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_LANGUAGE "Korean"
Function .onInit
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeRouter" "InstallLocation"
  StrCmp $0 "" +3
  StrCmp $0 "$INSTDIR" +2
  Abort
  MessageBox MB_OKCANCEL|MB_ICONINFORMATION "Router 역할 PC에만 설치합니다.$\r$\n기존 0.2 및 LocalPilot Router/Tunnel을 변경하지 않습니다.$\r$\nPersonal Router가 실행 중이면 먼저 중지하세요.$\r$\n공개 HTTPS 운영 설정은 설치 후 별도로 수행합니다." /SD IDOK IDOK +2
  Abort
FunctionEnd
Section
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD}\*"
  CreateDirectory "$SMPROGRAMS\ChatGptBridge Personal"
  CreateShortcut "$SMPROGRAMS\ChatGptBridge Personal\Router 운영 안내.lnk" "$INSTDIR\docs\NEW-PC-SETUP.ko.md"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeRouter" "DisplayName" "ChatGptBridge Router"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeRouter" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeRouter" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
SectionEnd

Section "Uninstall"
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeRouter" "InstallLocation"
  System::Call 'kernel32::GetLongPathNameW(w r0, w .r1, i ${NSIS_MAX_STRLEN}) i .r3'
  IntCmp $3 1 0 invalid_uninstall_path 0
  IntCmp $3 ${NSIS_MAX_STRLEN} invalid_uninstall_path 0 invalid_uninstall_path
  System::Call 'kernel32::GetLongPathNameW(w "$INSTDIR", w .r2, i ${NSIS_MAX_STRLEN}) i .r3'
  IntCmp $3 1 0 invalid_uninstall_path 0
  IntCmp $3 ${NSIS_MAX_STRLEN} invalid_uninstall_path 0 invalid_uninstall_path
  StrCmp $1 "" invalid_uninstall_path
  StrCmpS $1 $2 verified_uninstall_path
invalid_uninstall_path:
  SetErrorLevel 2
  Abort
verified_uninstall_path:
  StrCpy $INSTDIR $2
  !include "${UNINSTALL}"
  Delete "$INSTDIR\Uninstall.exe"
  Delete "$SMPROGRAMS\ChatGptBridge Personal\Router 운영 안내.lnk"
  RMDir "$SMPROGRAMS\ChatGptBridge Personal"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeRouter"
  RMDir "$INSTDIR"
SectionEnd
