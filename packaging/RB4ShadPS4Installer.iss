#define MyAppName "RB4 shadPS4 Installer"
#ifndef MyAppVersion
  #define MyAppVersion "0.8.34"
#endif
#define MyAppExeName "RB4ShadPS4Installer.exe"

[Setup]
AppId={{E54D51E1-43B9-49F1-A53D-96D8EEEC35B9}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher=RB4 shadPS4 Installer contributors
DefaultDirName={localappdata}\Programs\RB4 shadPS4 Installer
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\release-v{#MyAppVersion}
OutputBaseFilename=RB4ShadPS4Installer-Setup-v{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\Assets\app.ico
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductName={#MyAppName}
VersionInfoDescription=Windows installer for {#MyAppName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut for RB4 shadPS4 Installer"; GroupDescription: "Additional shortcuts:"; Flags: unchecked
Name: "launcherdesktopicon"; Description: "Create a desktop shortcut for Rock Band 4 Launcher"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "..\publish-v{#MyAppVersion}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Rock Band 4 Launcher"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--launcher"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
Name: "{autodesktop}\Rock Band 4 Launcher"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--launcher"; Tasks: launcherdesktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
