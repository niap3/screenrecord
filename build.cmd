@echo off
rem Builds ScreenRecord.exe with the .NET Framework compiler that ships with
rem Windows (no SDK needed; the .NET 10 SDK's compiler won't start on Windows
rem 11 21H2). The first build downloads ScreenRecorderLib 7.0.1 (MIT) from NuGet.
setlocal
set HERE=%~dp0
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%HERE%ScreenRecorderLib.dll" (
  echo Downloading ScreenRecorderLib 7.0.1 from nuget.org...
  powershell -NoProfile -Command "$z='%TEMP%\screenrecorderlib.7.0.1.zip'; Invoke-WebRequest 'https://www.nuget.org/api/v2/package/ScreenRecorderLib/7.0.1' -OutFile $z; Add-Type -AssemblyName System.IO.Compression.FileSystem; $a=[IO.Compression.ZipFile]::OpenRead($z); $e=$a.GetEntry('build/x64/ScreenRecorderLib.dll'); [IO.Compression.ZipFileExtensions]::ExtractToFile($e,'%HERE%ScreenRecorderLib.dll',$true); $a.Dispose(); Remove-Item $z" || exit /b 1
)
"%CSC%" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /out:"%HERE%ScreenRecord.exe" /r:"%HERE%ScreenRecorderLib.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll "%HERE%src\Program.cs"
