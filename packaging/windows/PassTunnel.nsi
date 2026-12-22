; The installer for Windows, docs/WINDOWS_INSTALLER.md. It has the windows, unpacks, and makes the shortcut and the entry in "Installed apps".
; Everything that can fail half-way is done, and undone, by PassTunnel.Setup.exe. scripts/build-windows-installer.ps1 calls this with:
;   /DVERSION=X.Y.Z  /DPAYLOAD=FOLDER  /DOUTPUT=FILE  /DICON=FILE  /DSIZE=KIB  and perhaps  /DSIGN=COMMAND
; Silent: /S [/USER=DOMAIN\alice] [/LOG=C:\path\setup.log], and /S [/FORGET] [/LOG=...] for the uninstaller.

Unicode true
ManifestDPIAware true
; What Windows 10 and 11 use themselves. Without it, NSIS takes the font of Windows XP.
SetFont "Segoe UI" 9
RequestExecutionLevel admin
CRCCheck force
SetCompressor /SOLID lzma
SetCompressorDictSize 64

!include MUI2.nsh
!include LogicLib.nsh
!include FileFunc.nsh
!include x64.nsh

!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\PassTunnel"

Name "PassTunnel"
OutFile "${OUTPUT}"
BrandingText "PassTunnel ${VERSION}"
; Not a choice: the service trusts only a folder that administrators alone can change.
InstallDir "$PROGRAMFILES64\PassTunnel"
ShowInstDetails hide
ShowUninstDetails hide

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "PassTunnel"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "FileDescription" "PassTunnel installer"
VIAddVersionKey "LegalCopyright" "MIT License"

!ifdef SIGN
  !uninstfinalize '${SIGN} "%1"' = 0
!endif

; For PassTunnel.Setup.exe
Var Options
Var Code
Var Message
Var FinishText
Var Forgets
Var ForgetBox

; ---------------------------------------------------------------- the windows

!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"
!define MUI_ABORTWARNING
; The app icon, made by make-pictures.swift. In its own size: the rest of the page is as white as the picture.
!define PICTURES "${__FILEDIR__}\pictures"
!define MUI_WELCOMEFINISHPAGE_BITMAP "${PICTURES}\page-100.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH NoStretchNoCropNoAlign
!define MUI_CUSTOMFUNCTION_GUIINIT ChoosePicture

!define MUI_WELCOMEPAGE_TITLE "Install PassTunnel ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "PassTunnel connects your VPN and works out the one-time code for it.$\r$\n$\r$\nThis installs the app, a Windows service that connects for it, a network adapter named PassTunnel, and OpenVPN for PassTunnel's own use. An OpenVPN that you have already is not changed.$\r$\n$\r$\nIf PassTunnel is connected now, the connection ends. Your profiles stay."
!insertmacro MUI_PAGE_WELCOME

!define MUI_INSTFILESPAGE_FINISHHEADER_TEXT "PassTunnel is installed"
!define MUI_INSTFILESPAGE_FINISHHEADER_SUBTEXT " "
!define MUI_INSTFILESPAGE_ABORTHEADER_TEXT "PassTunnel was not installed"
!define MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT "The details say what happened."
!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_TITLE "PassTunnel ${VERSION} is installed"
!define MUI_FINISHPAGE_TEXT "$FinishText"
!define MUI_FINISHPAGE_TEXT_LARGE
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Start PassTunnel"
!define MUI_FINISHPAGE_RUN_FUNCTION StartApp
!insertmacro MUI_PAGE_FINISH

UninstPage custom un.AskPage un.AskPageLeave
; MUI takes back the texts of the finished page by itself, but not these.
!undef MUI_INSTFILESPAGE_ABORTHEADER_TEXT
!undef MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT
!define MUI_INSTFILESPAGE_FINISHHEADER_TEXT "PassTunnel is removed"
!define MUI_INSTFILESPAGE_FINISHHEADER_SUBTEXT " "
!define MUI_INSTFILESPAGE_ABORTHEADER_TEXT "PassTunnel was not removed completely"
!define MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT "The details say what is left."
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; ---------------------------------------------------------------- for both

; One installer or uninstaller at a time. The mutex goes with the process.
!macro ONE_AT_A_TIME
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Global\PassTunnel.Setup") p .r1 ?e'
  Pop $0
  ${If} $0 = 183
    MessageBox MB_OK|MB_ICONSTOP "PassTunnel is being installed or removed already." /SD IDOK
    SetErrorLevel 1
    Quit
  ${EndIf}
!macroend

!macro READ_LOG_OPTION
  ClearErrors
  ${GetOptions} $R0 "/LOG=" $R1
  ${IfNot} ${Errors}
    StrCpy $Options '$Options --log "$R1"'
  ${EndIf}
!macroend

; The exit code goes to $Code, and what the person has to know to $Message.
!macro RUN_SETUP COMMAND
  Delete "$PLUGINSDIR\result.txt"
  nsExec::ExecToLog '"$PLUGINSDIR\PassTunnel.Setup.exe" ${COMMAND}$Options --result "$PLUGINSDIR\result.txt"'
  Pop $Code
  ; A word when it could not be started at all.
  ${If} $Code == "error"
  ${OrIf} $Code == "timeout"
    StrCpy $Code 1
  ${EndIf}
  StrCpy $Message "PassTunnel.Setup.exe ended with $Code."
  ${If} ${FileExists} "$PLUGINSDIR\result.txt"
    FileOpen $0 "$PLUGINSDIR\result.txt" r
    FileReadUTF16LE $0 $Message
    FileClose $0
  ${EndIf}
!macroend

!macro FAIL
  SetDetailsView show
  MessageBox MB_OK|MB_ICONSTOP "$Message" /SD IDOK
  SetErrorLevel $Code
  ${If} ${Silent}
    Quit
  ${EndIf}
  Abort
!macroend

; ---------------------------------------------------------------- the installer

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "PassTunnel needs a 64-bit Windows." /SD IDOK
    SetErrorLevel 24
    Quit
  ${EndIf}
  SetRegView 64
  !insertmacro ONE_AT_A_TIME
  ; Whatever /D= says.
  StrCpy $INSTDIR "$PROGRAMFILES64\PassTunnel"
  StrCpy $Options ""
  ${GetParameters} $R0
  !insertmacro READ_LOG_OPTION
  ClearErrors
  ${GetOptions} $R0 "/USER=" $R1
  ${IfNot} ${Errors}
    StrCpy $Options '$Options --user "$R1"'
  ${EndIf}
FunctionEnd

; Puts the picture for this scale of Windows in the place of the one for 100%.
!macro PICTURE PERCENT
  File "/oname=$PLUGINSDIR\modern-wizard.bmp" "${PICTURES}\page-${PERCENT}.bmp"
!macroend

Function ChoosePicture
  System::Call 'user32::GetDpiForSystem() i .r0'
  ${If} $0 >= 192
    !insertmacro PICTURE 200
  ${ElseIf} $0 >= 168
    !insertmacro PICTURE 175
  ${ElseIf} $0 >= 144
    !insertmacro PICTURE 150
  ${ElseIf} $0 >= 120
    !insertmacro PICTURE 125
  ${EndIf}
FunctionEnd

Section "PassTunnel"
  SetShellVarContext all
  InitPluginsDir
  ; Only administrators can write there, so nobody else can have put anything in it.
  RMDir /r "$INSTDIR.new"
  SetOutPath "$INSTDIR.new"
  File /r "${PAYLOAD}\*.*"
  WriteUninstaller "$INSTDIR.new\Uninstall.exe"
  ; A program that runs, and the folder it runs in, cannot be moved.
  SetOutPath "$PLUGINSDIR"
  File "${PAYLOAD}\PassTunnel.Setup.exe"

  !insertmacro RUN_SETUP "install ${VERSION}"
  ${If} $Code != 0
  ${AndIf} $Code != 10
    RMDir /r "$INSTDIR.new"
    !insertmacro FAIL
  ${EndIf}
  ${If} $Code == 10
    StrCpy $FinishText "One more step: sign out of Windows and in again before you connect for the first time. Windows notices only then that you may use the PassTunnel service. Locking the screen is not enough.$\r$\n$\r$\nYou can start PassTunnel and add your profile now."
  ${Else}
    StrCpy $FinishText "PassTunnel is ready."
  ${EndIf}

  ; The shortcut starts the app in the folder that is set here.
  SetOutPath "$INSTDIR"
  CreateShortCut "$SMPROGRAMS\PassTunnel.lnk" "$INSTDIR\PassTunnel.exe"
  SetOutPath "$PLUGINSDIR"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayName" "PassTunnel"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\PassTunnel.exe"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "Publisher" "PassTunnel"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "URLInfoAbout" "https://github.com/PassTunnel/passtunnel"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINSTALL_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "EstimatedSize" ${SIZE}
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoRepair" 1
  SetErrorLevel 0
SectionEnd

; Not as the administrator this installer runs as.
Function StartApp
  nsExec::Exec '"$PLUGINSDIR\PassTunnel.Setup.exe" start'
  Pop $0
FunctionEnd

; ---------------------------------------------------------------- the uninstaller

Function un.onInit
  SetRegView 64
  !insertmacro ONE_AT_A_TIME
  StrCpy $INSTDIR "$PROGRAMFILES64\PassTunnel"
  StrCpy $Options ""
  StrCpy $Forgets 0
  ${GetParameters} $R0
  !insertmacro READ_LOG_OPTION
  ClearErrors
  ${GetOptions} $R0 "/FORGET" $R1
  ${IfNot} ${Errors}
    StrCpy $Forgets 1
  ${EndIf}
FunctionEnd

Function un.AskPage
  !insertmacro MUI_HEADER_TEXT "Remove PassTunnel" "The app, its Windows service, its network adapter and its OpenVPN go."
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  ${NSD_CreateLabel} 0 0 100% 36u "If PassTunnel is connected, the connection ends.$\r$\n$\r$\nYour profiles stay on this PC, in case you install PassTunnel again."
  Pop $0
  ${NSD_CreateCheckbox} 0 44u 100% 12u "&Also delete my profiles and passwords"
  Pop $ForgetBox
  ${If} $Forgets = 1
    ${NSD_Check} $ForgetBox
  ${EndIf}
  ${NSD_CreateLabel} 12u 60u -12u 24u "This cannot be undone. The profiles of other users of this PC stay in any case."
  Pop $0
  GetDlgItem $0 $HWNDPARENT 1
  SendMessage $0 ${WM_SETTEXT} 0 "STR:&Remove"
  nsDialogs::Show
FunctionEnd

Function un.AskPageLeave
  ${NSD_GetState} $ForgetBox $0
  ${If} $0 = ${BST_CHECKED}
    StrCpy $Forgets 1
  ${Else}
    StrCpy $Forgets 0
  ${EndIf}
FunctionEnd

Section "Uninstall"
  SetShellVarContext all
  ${If} $Forgets = 1
    StrCpy $Options "$Options --forget"
  ${EndIf}
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  CopyFiles /SILENT "$INSTDIR\PassTunnel.Setup.exe" "$PLUGINSDIR"
  !insertmacro RUN_SETUP "uninstall"
  ${If} $Code != 0
    !insertmacro FAIL
  ${EndIf}
  Delete "$SMPROGRAMS\PassTunnel.lnk"
  DeleteRegKey HKLM "${UNINSTALL_KEY}"
  SetErrorLevel 0
SectionEnd
