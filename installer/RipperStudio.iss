; Inno Setup script for RipperStudio Modern.
; Build:  "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\RipperStudio.iss
; Produces dist\RipperStudioSetup.exe from the self-contained publish in dist\publish.

#define MyAppName "RipperStudio Modern"
#ifndef MyAppVersion
#define MyAppVersion "1.6.3"
#endif
#ifndef MyAppFileVersion
#define MyAppFileVersion "1.6.3.0"
#endif
#define MyAppPublisher "RipperStudio Modern"
#define MyAppExeName "RipperStudio.exe"

[Setup]
AppId={{8607590B-0AE6-4567-91B0-CB6818D8065A}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\RipperStudio Modern
DefaultGroupName=RipperStudio Modern
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\src\RipperStudio.Wpf\app.ico
; The app requests elevation (requireAdministrator), so install per-machine
; into Program Files.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Reliable in-place upgrade: detect & close a running instance (force if needed)
; and don't auto-restart it (the post-install Run step / Start Menu handles that).
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
OutputDir=..\dist
OutputBaseFilename=RipperStudioSetup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#MyAppFileVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Wipe the install folder before copying so an older install is fully replaced
; (no stale/orphaned files left behind). App settings live in %APPDATA%, not here.
Type: filesandordirs; Name: "{app}\*"

[Files]
; The entire self-contained app (exe + .NET runtime).
Source: "..\dist\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
