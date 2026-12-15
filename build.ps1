# Builds DualEcho.exe with the C# compiler that ships with Windows (no SDK needed).
$fx = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$here = $PSScriptRoot
& "$fx\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ `
    "/out:$here\DualEcho.exe" "/win32icon:$here\DualEcho.ico" `
    "/r:$fx\WPF\PresentationFramework.dll" "/r:$fx\WPF\PresentationCore.dll" "/r:$fx\WPF\WindowsBase.dll" `
    "/r:$fx\System.Xaml.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    "/resource:$here\Ui.xaml,DualEcho.Ui.xaml" "/resource:$here\Tray.xaml,DualEcho.Tray.xaml" `
    "$here\Audio.cs" "$here\App.cs"
exit $LASTEXITCODE
