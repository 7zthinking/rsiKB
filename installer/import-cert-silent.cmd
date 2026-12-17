@echo off
rem ============================================================
rem  KBEA temporary root-CA import (SILENT - no interactive prompt).
rem  Called by the installer only when the user ticks the checkbox.
rem  Imports the PUBLIC root CA into CURRENT USER store - no admin needed.
rem  Remove this file / the issuer section in KBEA.iss once a publicly
rem  trusted code-signing certificate (e.g. SignPath) is in place.
rem  NOTE: keep ASCII-only - cmd.exe reads .cmd as the system ANSI code page.
rem ============================================================
setlocal
set "CER=%~1"
if "%CER%"=="" (
    echo [KBEA] missing certificate path argument 1>&2
    exit /b 2
)
if not exist "%CER%" (
    echo [KBEA] certificate not found: %CER% 1>&2
    exit /b 3
)
certutil -f -user -addstore Root "%CER%"
exit /b %ERRORLEVEL%
