PassTunnel start probe

1. Unpack the zip file into a new folder.
2. Start Start-probe.exe with a normal double-click, not as administrator. It is not signed, so Windows may ask first.
3. Small windows open and close by themselves for about a minute. Leave them alone.
4. Windows then asks for administrator rights, because the installer runs with them. The same windows come once more. "No" is fine
   too, but then the log says nothing about the case of the installer.
5. Send back Start-probe-log.txt, which is then beside Start-probe.exe. It can be read with any editor first.

Nothing is installed and no setting is changed. Leave the security software as it is. The programs are unpacked into a temporary folder,
and for the second part into a new one below "Program Files" that only administrators can open. Both are deleted at the end.
The log has the version of Windows and the names, versions, companies and addresses of the program files that were loaded. It has no names of
users, computers or folders. Afterwards everything can be deleted.

What is started:
  control-64.exe       a small 64-bit program
  shell-64.exe         the 64-bit installer window
  control-32.exe       a small 32-bit program
  bare-32.exe          the 32-bit installer window without any plug-in
  shell-32.exe         the 32-bit installer window, as in the installer that crashed
  shell-32-no-nx.exe   the same without the mark for data execution prevention. Only to compare
