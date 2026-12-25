set 
pause
@echo off
REM Sign dist\truedat\essentia_streaming_extractor_music.exe with the Halrad LLC certificate.
REM Run it only after putting a new extractor build in dist\truedat, before make-zips.cmd.
REM build-truedat.cmd does not touch the extractor, so its signature stays good from build to build.
REM
REM Signing rewrites the exe - sign first, then commit it.

setlocal
set "EXE=%~dp0truedat\essentia_streaming_extractor_music.exe"

call "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\Tools\VsDevCmd.bat" >nul || (
  echo VsDevCmd not found - signtool needs it. & exit /b 1
)

if not exist "%EXE%" (
  echo Nothing to sign: "%EXE%" does not exist.
  echo Put the extractor build there first.
  exit /b 1
)

echo.
echo Signing %EXE% ...
signtool.exe sign /a /d "Essentia Music Extractor for TrueDat (x64) - modified and built by HALRAD" /n "Halrad" /du "https://halrad.com/truedat/" /fd sha256 /tr "http://timestamp.sectigo.com" /td sha256 "%EXE%" || (
  echo. & echo SIGNING FAILED. & exit /b 1
)

echo.
echo Verifying ...
signtool.exe verify /pa /v "%EXE%" || (echo. & echo VERIFY FAILED. & exit /b 1)

echo.
echo Hashing the signed bytes ...
certutil -hashfile "%EXE%" SHA256 || (echo. & echo HASHING FAILED. & exit /b 1)

for /f "usebackq delims=" %%t in (`powershell -NoProfile -Command "(Get-AuthenticodeSignature '%EXE%').SignerCertificate.Thumbprint"`) do echo signer:  %%t

echo.
echo Signed. Next: make-zips.cmd, then commit the build.
exit /b 0
