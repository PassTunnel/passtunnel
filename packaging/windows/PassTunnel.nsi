; The installer for Windows, docs/WINDOWS_INSTALLER.md. It has the windows, unpacks, and makes the shortcut and the entry in "Installed apps".
; Everything that can fail half-way is done, and undone, by PassTunnel.Setup.exe. scripts/build-windows-installer.ps1 calls this with:
;   /DVERSION=X.Y.Z[-beta.N]  /DNUMBERS=X.Y.Z  /DPAYLOAD=FOLDER  /DOUTPUT=FILE  /DICON=FILE  /DSIZE=KIB  and perhaps  /DSIGN=COMMAND
; From the app, by PassTunnel.Setup.exe: /UPDATE shows only the progress, and nothing has to be clicked. If it fails, it says why.
; Silent: /S [/USER=DOMAIN\alice], and /S [/FORGET] for the uninstaller.
;
; Whoever starts this chooses the words after it, and an administrator who allows it to start does not see them. So no path comes from there, and a
; name is shown before it is used, as Windows writes it.

; Nothing of this runs as a 32-bit process: the first version did, and crashed on a computer where 64-bit programs start (issue #408).
; NSIS's package has no parts for this. scripts/build-nsis-windows.ps1 makes them.
Unicode true
Target amd64-unicode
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

; For PassTunnel.Setup.exe and what it says. Not below %TEMP%, where programs without administrator rights could change them.
!define TOOLS "$PROGRAMFILES64\PassTunnel.setup"
; What this is about to do, for a crash: PassTunnel.Setup.exe has a log, but is not there at first. The file is beside that log, where administrators
; alone can write. Nothing about the person or the computer goes into it.
!define TRACE_FOLDER "$WINDIR\Logs\PassTunnel"
!define TRACE_FILE "${TRACE_FOLDER}\installer.log"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\PassTunnel"

Name "PassTunnel"
OutFile "${OUTPUT}"
BrandingText "PassTunnel ${VERSION}"
; Not a choice: the service trusts only a folder that administrators alone can change.
InstallDir "$PROGRAMFILES64\PassTunnel"
ShowInstDetails hide
ShowUninstDetails hide

VIProductVersion "${NUMBERS}.0"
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
Var Who
Var WhoText
; 0: not made yet, or taken away
Var Lock
Var Forgets
Var ForgetBox
; Open as long as this runs. Empty: another one has it, or it cannot be written, which stops nothing.
Var Trace
Var IsDone
; Whether it was started with /UPDATE
Var IsUpdate
; 1 when the person has seen $Message already.
Var IsShown
; What the button says that is "Cancel" at first
Var CancelText
MiscButtonText "" "" $CancelText ""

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
!define MUI_WELCOMEPAGE_TEXT "PassTunnel connects your VPN and works out the one-time code for it.$\r$\n$\r$\nThis installs the app, a Windows service that connects for it, a network adapter named PassTunnel, and OpenVPN for PassTunnel's own use. An OpenVPN that you have already is not changed.$\r$\n$\r$\nIf PassTunnel is connected now, the connection ends. Your profiles stay.$WhoText"
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipForUpdate
!insertmacro MUI_PAGE_WELCOME

!define MUI_INSTFILESPAGE_FINISHHEADER_TEXT "PassTunnel is installed"
!define MUI_INSTFILESPAGE_FINISHHEADER_SUBTEXT " "
!define MUI_INSTFILESPAGE_ABORTHEADER_TEXT "PassTunnel was not installed"
!define MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT "The details say what happened. Nothing runs any more, and you can close this window."
!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_TITLE "PassTunnel ${VERSION} is installed"
!define MUI_FINISHPAGE_TEXT "$FinishText"
!define MUI_FINISHPAGE_TEXT_LARGE
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Start PassTunnel"
!define MUI_FINISHPAGE_RUN_FUNCTION StartApp
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipLastForUpdate
!insertmacro MUI_PAGE_FINISH

UninstPage custom un.AskPage un.AskPageLeave
; MUI takes back the texts of the finished page by itself, but not these.
!undef MUI_INSTFILESPAGE_ABORTHEADER_TEXT
!undef MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT
!define MUI_INSTFILESPAGE_FINISHHEADER_TEXT "PassTunnel is removed"
!define MUI_INSTFILESPAGE_FINISHHEADER_SUBTEXT " "
!define MUI_INSTFILESPAGE_ABORTHEADER_TEXT "PassTunnel was not removed completely"
!define MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT "The details say what is left. Nothing runs any more, and you can close this window."
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; ---------------------------------------------------------------- for both

; Windows has the line at once, so it stays when this program is ended.
!macro TRACE TEXT
  FileWrite $Trace "${TEXT}$\r$\n"
!macroend

; Without a plug-in, because that alone can be what fails. It begins anew each time, so it stays short, and goes when all went well.
!macro OPEN_TRACE WHAT
  StrCpy $IsDone 0
  CreateDirectory "${TRACE_FOLDER}"
  FileOpen $Trace "${TRACE_FILE}" w
  ClearErrors
  !insertmacro TRACE "PassTunnel ${VERSION}, ${WHAT}. If it did not end by itself, the last line is what it was doing."
!macroend

!macro CLOSE_TRACE
  ${If} $Trace != ""
  ${AndIf} $IsDone = 1
    FileClose $Trace
    StrCpy $Trace ""
    Delete "${TRACE_FILE}"
  ${EndIf}
!macroend

!macro STOP TEXT
  !insertmacro TRACE "stopped: ${TEXT}"
  MessageBox MB_OK|MB_ICONSTOP "${TEXT}" /SD IDOK
  SetErrorLevel 1
  Quit
!macroend

; Makes the folder for PassTunnel.Setup.exe, which nobody but administrators can even read, and a file in it that is open as long as this runs. So
; there is one installer or uninstaller at a time, and nobody else can pretend that there is one, as with a name that every program can take.
!macro OPEN_TOOLS
  StrCpy $Lock 0
  StrCpy $4 "${TOOLS}"
  StrCpy $2 "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"
  !insertmacro TRACE "the first call of a plug-in"
  System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w r2, i 1, *p .r1, p 0) i .r0'
  ; From here on administrators alone can read the trace too, as the log beside it. 0x80000004: and nothing comes from the folder above.
  System::Call 'advapi32::SetFileSecurityW(w "${TRACE_FOLDER}", i 0x80000004, p r1) i .r0'
  System::Call 'advapi32::SetFileSecurityW(w "${TRACE_FILE}", i 0x80000004, p r1) i .r0'
  ; If others can still read it, there is none. One that is not open is another's.
  ${If} $0 = 0
  ${AndIf} $Trace != ""
    FileClose $Trace
    StrCpy $Trace ""
    Delete "${TRACE_FILE}"
  ${EndIf}
  !insertmacro TRACE "making the folder for the helper"
  ; SECURITY_ATTRIBUTES of a 64-bit program: the address has 8 bytes and begins at a multiple of 8.
  System::Call '*(i 24, i 0, p r1, i 0, i 0) p .r3'
  System::Call 'kernel32::CreateDirectoryW(w r4, p r3) i .r0 ?e'
  Pop $5
  System::Free $3
  System::Call 'kernel32::LocalFree(p r1)'
  ; 183: it is there. Only administrators can have made it.
  ${If} $0 = 0
  ${AndIf} $5 <> 183
    !insertmacro STOP "The folder ${TOOLS} cannot be made (error $5)."
  ${EndIf}
  !insertmacro TRACE "locking it"
  ; To write, shared with nobody, and gone when it is closed
  StrCpy $4 "${TOOLS}\lock"
  System::Call 'kernel32::CreateFileW(w r4, i 0x40000000, i 0, p 0, i 2, i 0x04000000, p 0) p .r6 ?e'
  Pop $5
  ${If} $6 = -1
    ${If} $5 = 32
      !insertmacro STOP "PassTunnel is being installed or removed already."
    ${EndIf}
    !insertmacro STOP "The folder ${TOOLS} cannot be used (error $5)."
  ${EndIf}
  StrCpy $Lock $6
  ; Left by one that was ended. Its PassTunnel.Setup.exe can still be at work.
  Delete "${TOOLS}\result.txt"
  Delete "${TOOLS}\PassTunnel.Setup.exe"
  ${If} ${FileExists} "${TOOLS}\PassTunnel.Setup.exe"
    !insertmacro STOP "PassTunnel is being installed or removed already."
  ${EndIf}
  SetOutPath "${TOOLS}"
  !insertmacro TRACE "putting the helper there"
!macroend

!macro CLOSE_TOOLS
  ${If} $Lock <> 0
    ; The folder a program runs in cannot be deleted.
    SetOutPath "$WINDIR"
    Delete "${TOOLS}\result.txt"
    ; A virus scanner can still look at a program that has just ended.
    ${For} $0 1 20
      Delete "${TOOLS}\PassTunnel.Setup.exe"
      ${IfNot} ${FileExists} "${TOOLS}\PassTunnel.Setup.exe"
        ${ExitFor}
      ${EndIf}
      Sleep 250
    ${Next}
    System::Call 'kernel32::CloseHandle(p $Lock)'
    StrCpy $Lock 0
    ${For} $0 1 20
      RMDir "${TOOLS}"
      ${IfNot} ${FileExists} "${TOOLS}\*.*"
        ${ExitFor}
      ${EndIf}
      Sleep 250
    ${Next}
  ${EndIf}
  !insertmacro CLOSE_TRACE
!macroend

; The exit code goes to $Code, and what the person has to know to $Message.
!macro RUN_SETUP HOW WORDS
  Delete "${TOOLS}\result.txt"
  nsExec::${HOW} '"${TOOLS}\PassTunnel.Setup.exe" ${WORDS}'
  Pop $Code
  ; A word when it could not be started at all.
  ${If} $Code == "error"
  ${OrIf} $Code == "timeout"
    StrCpy $Code 1
  ${EndIf}
  !insertmacro TRACE "the helper ended with $Code"
  StrCpy $Message "PassTunnel.Setup.exe ended with $Code. A virus scanner may have blocked or removed a part of PassTunnel. Download the installer again from github.com/PassTunnel/passtunnel and run it."
  ${If} ${FileExists} "${TOOLS}\result.txt"
    FileOpen $0 "${TOOLS}\result.txt" r
    FileReadUTF16LE $0 $Message
    FileClose $0
  ${EndIf}
!macroend

; Again as long as another program has files open (25) and the person wants to try it once more. Nothing was changed then.
!macro RUN_SETUP_AGAIN HOW WORDS
  ${Do}
    !insertmacro RUN_SETUP ${HOW} '${WORDS}'
    StrCpy $IsShown 0
    ${If} $Code != 25
    ${OrIf} ${Silent}
    ${OrIf} $IsUpdate = 1
      ${ExitDo}
    ${EndIf}
    StrCpy $IsShown 1
    SetDetailsView show
    ${If} ${Cmd} `MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$Message" /SD IDCANCEL IDCANCEL`
      ${ExitDo}
    ${EndIf}
  ${Loop}
!macroend

!macro FAIL
  SetDetailsView show
  ${If} $IsShown = 0
    MessageBox MB_OK|MB_ICONSTOP "$Message" /SD IDOK
  ${EndIf}
  SetErrorLevel $Code
  ${If} ${Silent}
  ${OrIf} $IsUpdate = 1
    !insertmacro CLOSE_TOOLS
    Quit
  ${EndIf}
  ; The only button that works then. "Cancel" would sound as if something still ran. NSIS writes the button anew when the section has ended.
  StrCpy $CancelText "&Close"
  Abort
!macroend

; ---------------------------------------------------------------- the installer

Function .onInit
  StrCpy $CancelText "Cancel"
  !insertmacro OPEN_TRACE "installer"
  SetRegView 64
  !insertmacro OPEN_TOOLS
  File "${PAYLOAD}\PassTunnel.Setup.exe"
  ; Whatever /D= says.
  StrCpy $INSTDIR "$PROGRAMFILES64\PassTunnel"
  StrCpy $Options ""
  StrCpy $Who ""
  StrCpy $WhoText ""
  StrCpy $IsUpdate 0
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/UPDATE" $R1
  ${IfNot} ${Errors}
    StrCpy $IsUpdate 1
    SetAutoClose true
    StrCpy $Options " --update"
    ${If} ${Silent}
      ; The service has started it. No app is closed, and nobody is told anything.
      StrCpy $Options "$Options --silent"
    ${EndIf}
    ClearErrors
    ${GetOptions} $R0 "/ENDS" $R1
    ${IfNot} ${Errors}
      StrCpy $Options "$Options --ends-connection"
    ${EndIf}
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/USER=" $R1
  ${IfNot} ${Errors}
    !insertmacro TRACE "asking the helper who is named"
    Call FindUser
  ${EndIf}
  !insertmacro TRACE "going to the first page, or without windows to the files"
FunctionEnd

; Takes the name in $R1, which is never shown: who knows what it says. $Who and $WhoText have the user as Windows writes it.
Function FindUser
  Call IsPlain
  ${If} $IsUpdate = 1
    ; No page would show whom it lets connect.
    StrCpy $Code 2
    StrCpy $Message "/USER= does not go with /UPDATE."
  ${ElseIf} $0 = 0
    StrCpy $Code 2
    StrCpy $Message "The name after /USER= has characters that no user name has."
  ${Else}
    !insertmacro RUN_SETUP Exec 'name "$R1"'
  ${EndIf}
  ${If} $Code != 0
    MessageBox MB_OK|MB_ICONSTOP "$Message" /SD IDOK
    SetErrorLevel $Code
    !insertmacro CLOSE_TOOLS
    Quit
  ${EndIf}
  StrCpy $Who $Message
  StrCpy $Options ' --user "$Who"'
  StrCpy $WhoText "$\r$\n$\r$\nWhoever started this installer wants $Who to be allowed to connect. Cancel if that is not right."
FunctionEnd

; $0 = 1 if $R1 has no quote, which would end it in the command, no backslash at the end, which would keep it from ending there, and no control
; character. PassTunnel.Setup.exe looks at it again.
Function IsPlain
  StrCpy $0 0
  StrLen $1 $R1
  StrCpy $2 $R1 1 -1
  ${If} $1 = 0
  ${OrIf} $1 > 512
  ${OrIf} $2 == "\"
    Return
  ${EndIf}
  IntOp $1 $1 - 1
  ${For} $3 0 $1
    StrCpy $2 $R1 1 $3
    ${If} $2 == '"'
      Return
    ${EndIf}
    ${For} $4 1 31
      IntFmt $5 "%c" $4
      ${If} $2 == $5
        Return
      ${EndIf}
    ${Next}
  ${Next}
  StrCpy $0 1
FunctionEnd

; The person has said yes in the app, and to Windows.
Function SkipForUpdate
  ${If} $IsUpdate = 1
    ; Whoever started this may have no window that could bring it to the front.
    BringToFront
    Abort
  ${EndIf}
FunctionEnd

; Unless there is something to say. The app opens again by itself.
Function SkipLastForUpdate
  ${If} $IsUpdate = 1
  ${AndIf} $Code <> 11
  ${AndIf} $Code <> 12
    Abort
  ${EndIf}
FunctionEnd

; Not called when there are no windows.
Function .onGUIEnd
  !insertmacro CLOSE_TOOLS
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
  !insertmacro TRACE "unpacking the files"
  SetShellVarContext all
  InitPluginsDir
  ; Only administrators can write there, so nobody else can have put anything in it.
  RMDir /r "$INSTDIR.new"
  SetOutPath "$INSTDIR.new"
  File /r "${PAYLOAD}\*.*"
  WriteUninstaller "$INSTDIR.new\Uninstall.exe"
  ; The folder a program runs in cannot be moved.
  SetOutPath "${TOOLS}"

  ${If} $Who != ""
  ${AndIfNot} ${Silent}
    ; The first page has shown it.
    StrCpy $Options "$Options --confirmed"
  ${EndIf}
  !insertmacro TRACE "the helper installs, which is in setup.log"
  !insertmacro RUN_SETUP_AGAIN ExecToLog 'install ${VERSION}$Options'
  ${If} $Code != 0
  ${AndIf} $Code != 11
  ${AndIf} $Code != 12
    RMDir /r "$INSTDIR.new"
    !insertmacro FAIL
  ${EndIf}
  ; Nobody may connect yet, or Windows wants a restart first.
  ${If} $Code == 11
  ${OrIf} $Code == 12
    StrCpy $FinishText "$Message"
  ${Else}
    StrCpy $FinishText "PassTunnel is ready."
  ${EndIf}

  !insertmacro TRACE "making the shortcut and the entry"
  ; The shortcut starts the app in the folder that is set here.
  SetOutPath "$INSTDIR"
  CreateShortCut "$SMPROGRAMS\PassTunnel.lnk" "$INSTDIR\PassTunnel.exe"
  SetOutPath "${TOOLS}"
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
  !insertmacro TRACE "installed"
  StrCpy $IsDone 1
  ${If} ${Silent}
    !insertmacro CLOSE_TOOLS
  ${EndIf}
  SetErrorLevel 0
SectionEnd

; Not as the administrator this installer runs as. If that cannot be, not at all.
Function StartApp
  !insertmacro RUN_SETUP Exec 'start'
  ${If} $Code != 0
    MessageBox MB_OK|MB_ICONINFORMATION "PassTunnel could not be started from here. It is in the Start menu."
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------- the uninstaller

Function un.onInit
  StrCpy $CancelText "Cancel"
  !insertmacro OPEN_TRACE "uninstaller"
  SetRegView 64
  !insertmacro OPEN_TOOLS
  StrCpy $INSTDIR "$PROGRAMFILES64\PassTunnel"
  CopyFiles /SILENT "$INSTDIR\PassTunnel.Setup.exe" "${TOOLS}"
  StrCpy $Options ""
  StrCpy $Forgets 0
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/FORGET" $R1
  ${IfNot} ${Errors}
    StrCpy $Forgets 1
  ${EndIf}
  !insertmacro TRACE "going to the first page, or without windows to the helper"
FunctionEnd

Function un.onGUIEnd
  !insertmacro CLOSE_TOOLS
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
    StrCpy $Options " --forget"
  ${EndIf}
  !insertmacro TRACE "the helper uninstalls, which is in setup.log"
  !insertmacro RUN_SETUP_AGAIN ExecToLog 'uninstall$Options'
  ${If} $Code != 0
    !insertmacro FAIL
  ${EndIf}
  Delete "$SMPROGRAMS\PassTunnel.lnk"
  DeleteRegKey HKLM "${UNINSTALL_KEY}"
  !insertmacro TRACE "uninstalled"
  StrCpy $IsDone 1
  ${If} ${Silent}
    !insertmacro CLOSE_TOOLS
  ${EndIf}
  SetErrorLevel 0
SectionEnd
