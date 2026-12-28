# make-msix.ps1 — build an installable MSIX from the staged loose package
# (issue #7: the README always pointed here; the script itself lives in the
# repo now). Prereqs on the build PC: .NET SDK + the Windows 10/11 SDK on
# PATH (makeappx.exe, signtool.exe — both ship with Visual Studio "Individual
# components > Windows SDK"). Self-signing (-Sign) is dev distribution:
# recipients must run msix\trust-cert.bat once, or enable Developer Mode.
param(
    [string]$Version = "1.3.0.0",
    [switch]$Sign
)
$ErrorActionPreference = 'Stop'
$root  = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stage = Join-Path $root 'msix-package\staging'
$build = Join-Path $root 'msix-package\build'
$man   = Join-Path $stage 'AppxManifest.xml'
$exe   = Join-Path $root 'Published\MyDynamicIsland.exe'

if (-not (Test-Path $man))  { throw "staging manifest missing: $man" }
if (-not (Test-Path $exe))  {
    Write-Host 'Published exe not found — running publish-app.bat first…'
    & (Join-Path $root 'publish-app.bat')
    if (-not (Test-Path $exe)) { throw "still no $exe" }
}

# fresh payload + honest version stamp
Copy-Item $exe (Join-Path $stage 'MyDynamicIsland.exe') -Force
[xml]$x = Get-Content $man
$x.Package.Identity.Version = $Version
$x.Save($man)

# assets already live under staging\assets (committed per issue #7)
New-Item -ItemType Directory -Force $build | Out-Null
$out = Join-Path $build 'MyDynamicIsland.msix'
Remove-Item $out -ErrorAction SilentlyContinue

$makeappx = (Get-Command makeappx.exe -ErrorAction SilentlyContinue)
while (-not $makeappx) {
    # Windows SDK installs do not always edit PATH — look in the kit folder
    $cand = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter makeappx.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\makeappx\.exe$' } | Sort-Object FullName -Descending | Select-Object -First 1
    if ($cand) { $makeappx = $cand.FullName; break }
    throw "makeappx.exe not found — install the Windows 10/11 SDK (check 'Deploy tools' in VS)."
}
$makeappxExe = if ($makeappx -is [string]) { $makeappx } else { $makeappx.Source }
& $makeappxExe pack /d $stage /p $out /nv
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed ($LASTEXITCODE)" }

if ($Sign) {
    $pfx = Join-Path $root 'msix-package\mdi-dev.pfx'
    $cer = Join-Path $root 'msix-package\mdi-dev.cer'
    if (-not (Test-Path $pfx)) {
        Write-Host 'Creating the self-signed dev cert (CN=Dynamic Island Dev)…'
        $cert = New-SelfSignedCertificate -Subject 'CN=Dynamic Island Dev' -Type CodeSigningCert `
                -CertStoreLocation Cert:\CurrentUser\My -HashAlgorithm SHA256 -KeyExportPolicy Exportable
        Export-Certificate -Cert $cert -FilePath $cer | Out-Null
        Export-PfxCertificate -Cert $cert -FilePath $pfx `
            -Password (ConvertTo-SecureString 'dynamic-island' -AsPlainText -Force) | Out-Null
    }
    $signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue)
    if (-not $signtool) {
        $cand = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } | Sort-Object FullName -Descending | Select-Object -First 1
        if (-not $cand) { throw 'signtool.exe not found — install the Windows SDK.' }
        $signtool = $cand.FullName
    } else { $signtool = $signtool.Source }
    & $signtool sign /fd SHA256 /f $pfx /p dynamic-island /tr http://timestamp.digicert.com /td SHA256 $out
    if ($LASTEXITCODE -ne 0) { throw 'signtool failed' }
    Write-Host 'Signed (self). Each target PC: run msix\trust-cert.bat ONCE, then open the .msix.'
}
Write-Host "✓ $out"
Write-Host '  Install locally:  Add-AppxPackage that file (after cert trust, or Developer Mode).'
