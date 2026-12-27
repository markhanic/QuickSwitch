# Builds QuickSwitch.exe with the C# compiler included in Windows. Exit QuickSwitch first if it runs from this folder.
param([string]$Out = "$PSScriptRoot\QuickSwitch.exe")
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$PSScriptRoot\QuickSwitch.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    "/out:$Out" "$PSScriptRoot\QuickSwitch.cs"
exit $LASTEXITCODE
