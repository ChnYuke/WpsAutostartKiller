@echo off
setlocal

rem ============================================================
rem  WpsAutostartKiller - one click build  (repo layout, v2.0.0)
rem  Only needs the .NET Framework 4.x compiler shipped with Windows.
rem  Notes are kept ASCII on purpose: cmd.exe parses .cmd in the OEM
rem  codepage, so non-ASCII text inside a UTF-8 saved script breaks it.
rem
rem  Layout expected by this script:
rem     src\WpsAutostartKiller.cs     <- compiled (main)
rem     src\ProcessGuard.cs           <- compiled (main, v2.0)
rem     src\UiExtras.cs               <- compiled (main, v2.0)
rem     src\WpsProcessGuard.cs        <- compiled (guard exe, v2.0)
rem     src\WpsLaunchGuard.cs         <- must exist (compiled at runtime by the app)
rem     assets\wps.ico                <- copied into the main exe as its icon
rem     dist\WpsAutostartKiller.exe   <- output 1
rem     dist\WpsProcessGuard.exe      <- output 2 (no icon, System.dll only)
rem     dist\SHA256SUMS.txt           <- output 3 (two lines: HASH  NAME)
rem
rem  Full console output is tee'd into <workspace>\build\build.log so QA can
rem  assert on it even when the window scrolls away.
rem ============================================================

set "HERE=%~dp0"
set "ROOT=%~dp0.."
set "OUTDIR=%ROOT%\dist"
set "OUTEXE=%OUTDIR%\WpsAutostartKiller.exe"
set "GUARDEXE=%OUTDIR%\WpsProcessGuard.exe"
set "ICON=%ROOT%\assets\wps.ico"
set "SUMS=%OUTDIR%\SHA256SUMS.txt"
set "LOG=%~dp0..\..\..\build\build.log"

if exist "%LOG%" del /q "%LOG%" >nul 2>&1
for %%P in ("%LOG%") do if not exist "%%~dpP" mkdir "%%~dpP" >nul 2>&1

call :build > "%LOG%" 2>&1
set "RC=%ERRORLEVEL%"
type "%LOG%"
echo.
echo build log: "%LOG%"
exit /b %RC%


rem ============================================================
rem  :build  -  real work, everything above is just logging
rem ============================================================
:build
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERROR] csc.exe not found. Please install .NET Framework 4.x
    exit /b 1
)
echo [1/6] compiler: "%CSC%"

if not exist "%HERE%WpsAutostartKiller.cs" (
    echo [ERROR] missing src\WpsAutostartKiller.cs
    exit /b 1
)
if not exist "%HERE%ProcessGuard.cs" (
    echo [ERROR] missing src\ProcessGuard.cs  ^(v2.0 process-guard manager^)
    exit /b 1
)
if not exist "%HERE%UiExtras.cs" (
    echo [ERROR] missing src\UiExtras.cs  ^(v2.0 dialogs^)
    exit /b 1
)
if not exist "%HERE%WpsProcessGuard.cs" (
    echo [ERROR] missing src\WpsProcessGuard.cs  ^(v2.0 guard daemon^)
    exit /b 1
)
if not exist "%HERE%WpsLaunchGuard.cs" (
    echo [ERROR] missing src\WpsLaunchGuard.cs
    exit /b 1
)

if exist "%ICON%" (echo [2/6] icon: "%ICON%") else (echo [2/6] [WARN] missing assets\wps.ico - the exe will have no icon)

if not exist "%OUTDIR%" mkdir "%OUTDIR%"
if exist "%OUTEXE%" del /q "%OUTEXE%"
if exist "%GUARDEXE%" del /q "%GUARDEXE%"
if exist "%SUMS%" del /q "%SUMS%"

echo [3/6] compiling main exe  ^(3 sources + icon^)
if not exist "%ICON%" goto main_noicon
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll /r:System.ServiceProcess.dll ^
  /win32icon:"%ICON%" /out:"%OUTEXE%" ^
  "%HERE%WpsAutostartKiller.cs" "%HERE%ProcessGuard.cs" "%HERE%UiExtras.cs"
if errorlevel 1 goto fail
goto main_done

:main_noicon
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll /r:System.ServiceProcess.dll ^
  /out:"%OUTEXE%" ^
  "%HERE%WpsAutostartKiller.cs" "%HERE%ProcessGuard.cs" "%HERE%UiExtras.cs"
if errorlevel 1 goto fail

:main_done
if not exist "%OUTEXE%" (
    echo [FAILED] no main exe produced
    exit /b 1
)

echo [4/6] compiling guard exe  ^(1 source, no icon, System.dll only^)
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /r:System.dll /r:System.Core.dll ^
  /out:"%GUARDEXE%" "%HERE%WpsProcessGuard.cs"
if errorlevel 1 goto fail
if not exist "%GUARDEXE%" (
    echo [FAILED] no guard exe produced
    exit /b 1
)

echo [5/6] SHA256SUMS.txt  ^(uppercase hash + two spaces + filename^)
rem  Do NOT use Get-FileHash here: this build is often launched from a shell whose
rem  PSModulePath points at PowerShell 7 modules, so Windows PowerShell 5.1 cannot
rem  autoload Microsoft.PowerShell.Utility and the cmdlet disappears. Pure .NET only.
rem  Paths go through the environment so no quoting games are needed.
set "PSModulePath=%WINDIR%\System32\WindowsPowerShell\v1.0\Modules"
set "SUMS_A=%OUTEXE%"
set "SUMS_B=%GUARDEXE%"
set "SUMS_OUT=%SUMS%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; $lines=@(); foreach($p in @($env:SUMS_A,$env:SUMS_B)){ $sha=[System.Security.Cryptography.SHA256]::Create(); $fs=[IO.File]::OpenRead($p); try { $b=$sha.ComputeHash($fs); $h=''; for($i=0;$i -lt $b.Length;$i++){ $h=$h+$b[$i].ToString('X2') } } finally { $fs.Dispose(); $sha.Dispose() }; $lines=$lines+($h+'  '+[IO.Path]::GetFileName($p)) }; $enc=[System.Text.UTF8Encoding]::new($false); [IO.File]::WriteAllLines($env:SUMS_OUT,$lines,$enc)"
if errorlevel 1 goto fail
if not exist "%SUMS%" (
    echo [FAILED] no SHA256SUMS.txt produced
    exit /b 1
)

echo [6/6] BUILD OK
if not exist "%OUTEXE%" (
    echo [FAILED] main exe missing after successful compile
    exit /b 1
)
if not exist "%GUARDEXE%" (
    echo [FAILED] guard exe missing after successful compile
    exit /b 1
)
for %%F in ("%OUTEXE%") do echo     main : %%~fF  ^(%%~zF bytes^)
for %%F in ("%GUARDEXE%") do echo     guard: %%~fF  ^(%%~zF bytes^)
echo.
echo SHA256SUMS.txt:
type "%SUMS%"
echo.
echo selftest : "%OUTEXE%" --selftest
echo guard    : "%GUARDEXE%" --selftest
echo commit   : dist\SHA256SUMS.txt together with both exes
exit /b 0

:fail
echo.
echo [FAILED] compile error  ^(see the csc message above^)
rem  Never leave a half-built dist behind: exit code 0 must mean "all products ready".
if exist "%OUTEXE%" del /q "%OUTEXE%" >nul 2>&1
if exist "%GUARDEXE%" del /q "%GUARDEXE%" >nul 2>&1
if exist "%SUMS%" del /q "%SUMS%" >nul 2>&1
echo cleaned partial outputs in dist
exit /b 1
