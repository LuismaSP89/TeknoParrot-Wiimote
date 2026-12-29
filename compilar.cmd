@echo off
rem Compila TPWiimote y deja todo listo en la carpeta "dist".
rem Necesita el SDK de .NET 8 (dotnet en el PATH, o DOTNET_EXE=ruta\dotnet.exe, o una copia en ..\tools) y el csc de .NET Framework.
setlocal
cd /d "%~dp0"
set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1
if not defined DOTNET_EXE set "DOTNET_EXE=%~dp0..\tools\dotnet-sdk-8.0.428\dotnet.exe"
if not exist "%DOTNET_EXE%" set "DOTNET_EXE=dotnet"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

"%DOTNET_EXE%" build src\Hook\TPWiimote.Hook.csproj -c Release -v q -clp:NoSummary || exit /b 1
"%DOTNET_EXE%" build src\Tool\TPWiimote.csproj -c Release -v q -clp:NoSummary || exit /b 1

if not exist dist mkdir dist
"%CSC%" -nologo -target:winexe -platform:anycpu -optimize+ -out:dist\TeknoParrotWiimote.exe src\Launcher\Launcher.cs || exit /b 1
copy /y src\Hook\bin\Release\net8.0\TPWiimote.Hook.dll dist\ >nul || exit /b 1
copy /y src\Tool\bin\Release\net8.0\win-x64\TPWiimote.exe dist\ >nul || exit /b 1
copy /y src\Tool\bin\Release\net8.0\win-x64\TPWiimote.dll dist\ >nul || exit /b 1
copy /y src\Tool\bin\Release\net8.0\win-x64\TPWiimote.runtimeconfig.json dist\ >nul || exit /b 1
if exist LEEME.txt copy /y LEEME.txt dist\ >nul
echo Listo: %~dp0dist
