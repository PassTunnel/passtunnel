; A window like the installer's that installs nothing, for issue #408. build.ps1 makes it as a 64-bit and as 32-bit programs:
;   /DOUTPUT=FILE /DPICTURE=FILE /DICON=FILE  and perhaps  /DTARGET64  /DNO_NX  /DBARE
; It writes each step to steps.txt in the temporary folder that Start-probe.exe gives it.
Unicode true
!ifdef TARGET64
  Target amd64-unicode
!endif
ManifestDPIAware true
SetFont "Segoe UI" 9
; The installer asks for administrator rights. This must not.
RequestExecutionLevel user
CRCCheck force
SetCompressor /SOLID lzma
SetCompressorDictSize 64
!ifdef NO_NX
  ; Only to learn what differs. Not a way to ship anything.
  PEDllCharacteristics 0 0x100
!endif

Name "PassTunnel start probe"
OutFile "${OUTPUT}"
InstallDir "$TEMP\nothing"
Icon "${ICON}"

!macro STEP TEXT
  FileOpen $R9 "$TEMP\steps.txt" a
  FileSeek $R9 0 END
  FileWrite $R9 "${TEXT}$\r$\n"
  FileClose $R9
!macroend

!ifdef BARE
  ; No plug-in at all
  Page instfiles
  Function .onGUIInit
    !insertmacro STEP "gui-init"
  FunctionEnd
  AutoCloseWindow false
!else
  !include MUI2.nsh
  !include LogicLib.nsh
  !define MUI_ICON "${ICON}"
  !define MUI_WELCOMEFINISHPAGE_BITMAP "${PICTURE}"
  !define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH NoStretchNoCropNoAlign
  !define MUI_CUSTOMFUNCTION_GUIINIT GuiInit
  !define MUI_WELCOMEPAGE_TITLE "PassTunnel start probe"
  !define MUI_WELCOMEPAGE_TEXT "This only shows that the window opens. It closes by itself and installs nothing."
  !define MUI_PAGE_CUSTOMFUNCTION_SHOW PageShown
  !insertmacro MUI_PAGE_WELCOME
  !insertmacro MUI_PAGE_INSTFILES
  !insertmacro MUI_LANGUAGE "English"

  Function GuiInit
    !insertmacro STEP "gui-init"
    System::Call 'user32::GetDpiForSystem() i .r0'
    !insertmacro STEP "gui-init-dpi"
  FunctionEnd
  Function PageShown
    !insertmacro STEP "page"
  FunctionEnd
!endif

Function .onInit
  !insertmacro STEP "init"
!ifndef BARE
  ; The calls of OPEN_TOOLS in PassTunnel.nsi, in the same order, with a folder that needs no rights
  StrCpy $4 "$TEMP\tools"
  StrCpy $2 "D:P(A;OICI;FA;;;WD)"
  System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w r2, i 1, *p .r1, p 0) i .r0'
  !insertmacro STEP "system-first-call $0"
  !ifdef TARGET64
    ; SECURITY_ATTRIBUTES: a pointer is 8 bytes and starts at a multiple of 8.
    System::Call '*(i 24, i 0, p r1, i 0, i 0) p .r3'
  !else
    System::Call '*(i 12, p r1, i 0) p .r3'
  !endif
  System::Call 'kernel32::CreateDirectoryW(w r4, p r3) i .r0 ?e'
  Pop $5
  !insertmacro STEP "system-folder $0 $5"
  System::Free $3
  System::Call 'kernel32::LocalFree(p r1)'
  StrCpy $4 "$TEMP\tools\lock"
  System::Call 'kernel32::CreateFileW(w r4, i 0x40000000, i 0, p 0, i 2, i 0x04000000, p 0) p .r6 ?e'
  Pop $5
  !insertmacro STEP "system-lock $5"
  System::Call 'kernel32::CloseHandle(p r6)'
  !insertmacro STEP "system-done"
  nsExec::Exec '"$EXEDIR\control-64.exe" exit'
  Pop $0
  !insertmacro STEP "child-program $0"
!endif
FunctionEnd

Section
SectionEnd
