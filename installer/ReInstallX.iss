; Built by CI: ISCC /DAppVersion=1.0.0 installer\ReInstallX.iss   (expects ..\publish\ReInstallX.exe)
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{6E0B7C1E-52E1-4E0B-9C5B-2D0C7E2C9A41}
AppName=ReInstallX
AppVersion={#AppVersion}
DefaultDirName={autopf}\ReInstallX
DisableProgramGroupPage=yes
; For the current user by default; no administrator rights needed.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\publish
OutputBaseFilename=ReInstallX-Setup
SetupIconFile=..\src\ReInstallX.App\Assets\ReInstallX.ico
UninstallDisplayIcon={app}\ReInstallX.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Files]
Source: "..\publish\ReInstallX.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\ReInstallX"; Filename: "{app}\ReInstallX.exe"
Name: "{autodesktop}\ReInstallX"; Filename: "{app}\ReInstallX.exe"; Tasks: desktopicon

[Tasks]
Name: desktopicon; Description: "Create a desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\ReInstallX.exe"; Description: "Start ReInstallX"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; The scheduled backup would otherwise point to a program that no longer exists. Backups themselves are never touched.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""ReInstallX scheduled backup"" /F"; Flags: runhidden; RunOnceId: "Schedule"
