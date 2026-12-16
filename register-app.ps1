#=== My Dynamic Island - re-register the staged loose package (identity restored) ===
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
if(-not $root){$root=(Get-Location).Path}
$srcExe=Join-Path $root 'Published\MyDynamicIsland.exe'
$pkg=Join-Path $root 'msix-package\staging'
$man=Join-Path $pkg 'AppxManifest.xml'
if(-not(Test-Path $srcExe)){Write-Host "run the dotnet publish line first" -ForegroundColor Red;Read-Host "Enter";exit 1}
if(-not(Test-Path $man)){Write-Host "staging manifest vanished - paste me: dir msix-package\staging | %% Name" -ForegroundColor Red;Read-Host "Enter";exit 1}
# NOTE: the old XPath said /[local-name()='VisualElements'] (no '*') — Select-Xml
# threw on every run, which killed the app below and then died with an empty
# exe name. The Executable attribute lives on Application/VisualElements, and
# the copy target is that file name under the staging root.
$exeName=(Select-Xml -Path $man -XPath "//*[local-name()='Application']/*[local-name()='VisualElements']/@Executable").Node.Value
if(-not $exeName){Write-Host 'could not read Executable from the manifest (is VisualElements under Application?)' -ForegroundColor Red;Read-Host 'Enter';exit 1}
$exeCheck=Join-Path $pkg $exeName
if(-not(Test-Path $exeCheck)){Write-Host "payload name from manifest: $exeName - but $exeCheck is missing; check AppxManifest paths" -ForegroundColor Red;Read-Host 'Enter';exit 1}
Write-Host "[1/3] Updating package payload ($exeName) from Published..." -ForegroundColor Gray
Get-Process MyDynamicIsland -EA SilentlyContinue|Stop-Process;Start-Sleep -m 600
Copy-Item $srcExe (Join-Path $pkg $exeName) -Force
Write-Host "[2/3] Registering loose package..." -ForegroundColor Gray
try{Add-AppxPackage -Register $man -DisableDevelopmentMode -ErrorAction Stop}
catch{Write-Host "REGISTER FAILED:" -ForegroundColor Red;Write-Host $_.Exception.Message -ForegroundColor Red;if($_.Exception.Message -like '*de developer*'* -or $_ -like '*DevelopmentMode*'){Write-Host "(usually Developer Mode is off: Settings > System > For developers)" -ForegroundColor Yellow};Read-Host "Enter";exit 1}
$pf=(Get-AppxPackage|?{$_.Name -like '*DynamicIsland*'}).PackageFamilyName
Write-Host "[3/3] Launching the registered app..." -ForegroundColor Gray
if($pf){Start-Process explorer.exe ('shell:AppsFolder\'+$pf+'!'+'App') }
Write-Host "DONE - tile + notifications back. Future: publish, then re-run me." -ForegroundColor Green
Read-Host "Enter to close"
