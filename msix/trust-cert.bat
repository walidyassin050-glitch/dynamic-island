@echo off
rem One-time trust of the self-signed dev certificate (issue #7 flow).
rem Run once per PC BEFORE double-clicking the signed .msix.
certutil -addstore -user Root "%~dp0..\msix-package\mdi-dev.cer"
certutil -addstore -user TrustedPeople "%~dp0..\msix-package\mdi-dev.cer"
echo Done. Now install msix-package\build\MyDynamicIsland.msix by double-clicking it.
pause
