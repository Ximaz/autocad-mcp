@echo off
rem autocad-mcp uninstaller (PKG-02), installed with the plugin. Double-click it: Windows asks
rem for administrator rights. It removes the folder that contains it. The logs stay.
setlocal
for %%I in ("%~dp0.") do set "BUNDLE=%%~fI" & set "NAME=%%~nxI"

rem Not an administrator yet (high or system integrity level): start again as one. "elevated"
rem stops a loop if that fails.
whoami /groups | findstr /c:"S-1-16-12288" /c:"S-1-16-16384" >nul
if errorlevel 1 (
    if "%~1"=="elevated" goto :not_admin
    set "SELF=%~f0"
    powershell -NoProfile -Command "Start-Process -FilePath $env:SELF -ArgumentList elevated -Verb RunAs"
    if errorlevel 1 goto :not_admin
    exit /b 0
)

rem It deletes its own folder, so it checks that this is the plugin's folder.
if /i not "%NAME%"=="AutocadMcp.bundle" goto :wrong_folder
if not exist "%BUNDLE%\PackageContents.xml" goto :wrong_folder
call :refuse_if_running acad.exe AutoCAD || goto :failed
call :refuse_if_running AutocadMcp.Server.exe OpenCode || goto :failed

echo Removing "%BUNDLE%"...
cd /d "%TEMP%"
rem (goto) ends the script before the rest of the line deletes its folder, so cmd never looks
rem for its next line.
(goto) 2>nul & rd /s /q "%BUNDLE%" & (if exist "%BUNDLE%" (echo Some files could not be removed. Close AutoCAD and OpenCode, then try again.) else (echo autocad-mcp is uninstalled. Each user's logs stay in %%LOCALAPPDATA%%\autocad-mcp\logs.)) & pause

:refuse_if_running
tasklist /fi "imagename eq %1" /nh | find /i "%1" >nul
if errorlevel 1 exit /b 0
echo Close %2 first, then try again.
exit /b 1

:wrong_folder
echo uninstall.cmd only works in the AutocadMcp.bundle folder where install.cmd put it.
goto :failed
:not_admin
echo Administrator rights are needed. Right-click uninstall.cmd and choose "Run as administrator".
:failed
echo autocad-mcp was not uninstalled.
pause
exit /b 1
