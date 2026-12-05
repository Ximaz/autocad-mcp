@echo off
rem autocad-mcp installer (PKG-02). Double-click it: Windows asks for administrator rights,
rem because the plugin goes to Program Files, where only administrators can change it.
setlocal
set "SOURCE=%~dp0AutocadMcp.bundle"
set "BUNDLE=%ProgramW6432%\Autodesk\ApplicationPlugins\AutocadMcp.bundle"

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

if not exist "%SOURCE%\PackageContents.xml" (
    echo AutocadMcp.bundle must be next to install.cmd. Extract the whole zip, then try again.
    goto :failed
)
call :refuse_if_running acad.exe AutoCAD || goto :failed
call :refuse_if_running AutocadMcp.Server.exe OpenCode || goto :failed

rem An upgrade replaces the whole folder, so no file of the old version stays.
if exist "%BUNDLE%" (
    echo Removing the installed version...
    rd /s /q "%BUNDLE%"
    if exist "%BUNDLE%" (
        echo Could not remove "%BUNDLE%".
        goto :failed
    )
)

rem A copy, never a move: the copied files get the permissions of Program Files, where only
rem administrators can change them. A moved folder would keep its old permissions.
echo Installing in "%BUNDLE%"...
robocopy "%SOURCE%" "%BUNDLE%" /e /njh /njs /nfl /ndl /np >nul
if errorlevel 8 (
    echo Copying the files failed.
    goto :failed
)

rem Files from a downloaded zip carry Windows' "downloaded from the internet" mark.
powershell -NoProfile -Command "Get-ChildItem -LiteralPath $env:BUNDLE -Recurse -File | Unblock-File"
if errorlevel 1 echo Note: the "downloaded from the internet" mark could not be removed.

echo.
echo autocad-mcp is installed. AutoCAD loads it when it starts.
echo.
echo For OpenCode, the configuration template is:
echo     %BUNDLE%\opencode.jsonc
echo Its first lines say how to use it. Your OpenCode settings were not changed.
echo.
echo To uninstall: close AutoCAD and OpenCode, then run uninstall.cmd in:
echo     %BUNDLE%
echo.
echo The extracted autocad-mcp folder is removed when you press a key.
pause

rem Only what the zip contained, then the folder itself if it is the zip's and is empty.
cd /d "%TEMP%"
rd /s /q "%SOURCE%"
del "%~dp0THIRD-PARTY-NOTICES.txt" "%~dp0SHA256SUMS" 2>nul
for %%I in ("%~dp0.") do set "FOLDER=%%~fI" & set "NAME=%%~nxI"
if /i not "%NAME%"=="autocad-mcp" set "FOLDER="
rem (goto) ends the script, and its variables, before the rest of the line deletes the script.
rem So that line uses the values as they were when it was read.
(goto) 2>nul & del "%~f0" & if not "%FOLDER%"=="" rd "%FOLDER%" 2>nul

:refuse_if_running
tasklist /fi "imagename eq %1" /nh | find /i "%1" >nul
if errorlevel 1 exit /b 0
echo Close %2 first, then try again.
exit /b 1

:not_admin
echo Administrator rights are needed. Right-click install.cmd and choose "Run as administrator".
:failed
echo autocad-mcp was not installed.
pause
exit /b 1
