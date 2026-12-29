[Setup]
AppId=Oddworks.Strata.CompiledLauncher
AppName=Strata Windows
AppVersion=1.0.0
AppPublisher=Oddworks
DefaultDirName={localappdata}\Programs\Oddworks\Strata Windows
DefaultGroupName=Strata Windows
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\..\out
OutputBaseFilename=Strata-Setup
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\Strata Launcher.exe
CloseApplications=yes
RestartApplications=no
DisableProgramGroupPage=yes
[Files]
Source: "..\..\out\Strata Launcher.exe"; DestDir: "{app}"; Flags: ignoreversion
[Icons]
Name: "{group}\Strata Windows"; Filename: "{app}\Strata Launcher.exe"
Name: "{autodesktop}\Strata Windows"; Filename: "{app}\Strata Launcher.exe"; Tasks: desktopicon
[Tasks]
Name: desktopicon; Description: "Create a desktop shortcut"
[Run]
Filename: "{app}\Strata Launcher.exe"; Description: "Open Strata"; Flags: nowait postinstall skipifsilent
