Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
Name "ChatGptBridge Desktop"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\ChatGptBridgeLocal"
RequestExecutionLevel user
ShowInstDetails show
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_LANGUAGE "Korean"
Function .onInit
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeDesktop" "InstallLocation"
  StrCmp $0 "" +3
  StrCmp $0 "$INSTDIR" +2
  Abort
  ReadRegStr $1 HKCR "chatgptbridge\shell\open\command" ""
  StrCmp $1 "" allowed_protocol
  StrCmp $1 '$\"$INSTDIR\ChatGptBridge.Local.exe$\" --open' allowed_protocol
  MessageBox MB_OK|MB_ICONSTOP "chatgptbridge URI가 다른 프로그램에 등록되어 있습니다." /SD IDOK
  SetErrorLevel 2
  Abort
allowed_protocol:
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\ChatGptBridgeLocalInstaller") p .r0 ?e'
  Pop $1
  ${If} $1 = 183
    MessageBox MB_ICONSTOP "다른 LocalPilot 설치가 진행 중입니다."
    Abort
  ${EndIf}
  ; Never terminate processes. Payload file access fails if the app remains running.
  MessageBox MB_OKCANCEL|MB_ICONINFORMATION "기존 ChatGptBridge Local의 트레이 메뉴에서 종료한 뒤 설치하세요.$\r$\n기존 ChatGptBridge 0.2는 교체하지 않습니다.$\r$\n이 빌드는 미서명 파일럿입니다." /SD IDOK IDOK +2
  Abort
FunctionEnd
Section
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD}\*"
  CreateDirectory "$SMPROGRAMS\ChatGptBridge Local"
  CreateShortcut "$SMPROGRAMS\ChatGptBridge Local\ChatGptBridge Local.lnk" "$INSTDIR\ChatGptBridge.Local.exe"
  CreateShortcut "$DESKTOP\ChatGptBridge Local.lnk" "$INSTDIR\ChatGptBridge.Local.exe"
  ; One common payload. No employee ticket or device key is embedded in the installer.
  WriteRegStr HKCU "Software\Classes\chatgptbridge" "" "URL:ChatGptBridge employee activation"
  WriteRegStr HKCU "Software\Classes\chatgptbridge" "URL Protocol" ""
  WriteRegStr HKCU "Software\Classes\chatgptbridge\DefaultIcon" "" '$\"$INSTDIR\ChatGptBridge.Local.exe$\",0'
  WriteRegStr HKCU "Software\Classes\chatgptbridge\shell\open\command" "" '$\"$INSTDIR\ChatGptBridge.Local.exe$\" --open'
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeDesktop" "DisplayName" "ChatGptBridge Desktop"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeDesktop" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeDesktop" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
SectionEnd

Section "Uninstall"
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeDesktop" "InstallLocation"
  StrCpy $4 $0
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
  ReadRegStr $0 HKCU "Software\Classes\chatgptbridge\shell\open\command" ""
  StrCmp $0 '$\"$4\ChatGptBridge.Local.exe$\" --open' 0 +2
  DeleteRegKey HKCU "Software\Classes\chatgptbridge"
  Delete "$DESKTOP\ChatGptBridge Local.lnk"
  Delete "$SMPROGRAMS\ChatGptBridge Local\ChatGptBridge Local.lnk"
  RMDir "$SMPROGRAMS\ChatGptBridge Local"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\ChatGptBridgeDesktop"
  RMDir "$INSTDIR"
SectionEnd
