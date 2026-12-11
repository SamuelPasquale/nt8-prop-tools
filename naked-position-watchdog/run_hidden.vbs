' Runs watchdog.ps1 with no window, so a check scheduled every minute never flashes over a full-screen app.
' Usage: wscript.exe run_hidden.vbs Watch|PreOpen|SessionEnd
Dim fso, here, mode
Set fso = CreateObject("Scripting.FileSystemObject")
here = fso.GetParentFolderName(WScript.ScriptFullName)
mode = "Watch"
If WScript.Arguments.Count > 0 Then mode = WScript.Arguments(0)
CreateObject("WScript.Shell").Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -File """ & here & "\watchdog.ps1"" -Mode " & mode, 0, True
