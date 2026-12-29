@echo off
rem Layer 4 (TST-07): the headless tests, in the Core Console of AutoCAD 2026, in English, then in
rem French if AutoCAD has that language. Run it as administrator, from the extracted kit. AutoCAD
rem can stay open: Core Console is a program of its own.
rem Core Console only loads .NET code from trusted folders, like Program Files: the DLLs are
rem copied there for the run, then removed. Each language writes results-<language>.json and
rem console-<language>.log next to this file. The exit code is 0 only if every test passed.
setlocal
set "acad=C:\Program Files\Autodesk\AutoCAD 2026"
rem run-tests.scr loads the DLLs from this folder.
set "tests=C:\Program Files\autocad-mcp-tests"
set "here=%~dp0"

net session >nul 2>&1
if errorlevel 1 (
    echo Run run-tests.cmd as administrator: it copies the tests to "%tests%".
    exit /b 2
)
if not exist "%acad%\accoreconsole.exe" (
    echo AutoCAD 2026 isn't installed in "%acad%".
    exit /b 2
)

if exist "%tests%" rmdir /s /q "%tests%"
mkdir "%tests%"
copy /y "%here%AutocadMcp.*.dll" "%tests%" >nul
if errorlevel 1 (
    echo Could not copy the DLLs to "%tests%".
    exit /b 2
)

set "status=0"
call :run en-US
rem Each installed language has its resources in its own folder.
if exist "%acad%\fr-FR\acadres.dll" call :run fr-FR

rmdir /s /q "%tests%"
rmdir /s /q "%TEMP%\autocad-mcp-tests" 2>nul
echo.
if "%status%"=="0" (echo All the tests passed.) else (echo Some tests failed.)
exit /b %status%

:run
set "AUTOCAD_MCP_TESTS_RESULTS=%here%results-%1.json"
if exist "%AUTOCAD_MCP_TESTS_RESULTS%" del "%AUTOCAD_MCP_TESTS_RESULTS%"
echo.
echo Tests in %1:
"%acad%\accoreconsole.exe" /s "%here%run-tests.scr" /product ACAD /l %1 >"%here%console-%1.log" 2>&1
powershell -NoProfile -Command "$r = Get-Content -Raw -LiteralPath $env:AUTOCAD_MCP_TESTS_RESULTS | ConvertFrom-Json; foreach ($t in $r.results) { if ($t.passed) { '  ok    ' + $t.name } else { '  FAIL  ' + $t.name + ': ' + $t.message } }; $failed = @($r.results | Where-Object { -not $_.passed }).Count; if (-not $r.finished) { '  FAIL  The script stopped early: see console-%1.log'; $failed++ }; exit [int]($failed -gt 0)"
if errorlevel 1 set "status=1"
exit /b 0
