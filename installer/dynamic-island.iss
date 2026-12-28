; dynamic-island.iss - Inno Setup 6 script (issue #6: installer with an
; Apps & features entry, version, uninstall). Flow:
;   1) publish-app.bat
;   2) ISCC.exe installer\dynamic-island.iss
;   3) real OV certificate later (unsigned-first per the issue's own advice).

#define MyAppName "My Dynamic Island"
#define MyAppVersion "1.3.0"
#define MyAppPublisher "walidyassin050-glitch"
#define MyAppURL "https://github.com/walidyassin050-glitch/dynamic-island"

[Setup]
AppId={{8F4E3A52-7C1B-4E0D-9A6D-4D594E4949530}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
UninstallDisplayIcon={app}\MyDynamicIsland.exe
OutputDir=out
OutputBaseFilename=dynamic-island-setup-{#MyAppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startup"; Description: "Start the island at Windows sign-in"; GroupDescription: "Behavior:"; Flags: unchecked

[Files]
Source: "..\Published\MyDynamicIsland.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\MyDynamicIsland.exe"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"

[Registry]
; mirrors StartupManager.cs (quoted path, HKCU Run) - only when checked
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "MyDynamicIsland"; \
    ValueData: """{app}\MyDynamicIsland.exe"""; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\MyDynamicIsland.exe"; Description: "Launch {#MyAppName}"; \
    Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "taskkill"; Parameters: "/im MyDynamicIsland.exe /f"; \
    Flags: runhidden; RunOnceId: "killisland"
