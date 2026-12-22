[Setup]
AppId={{6C0E3B0B-5B0E-4B53-9A55-2F8C5C5B7D11}
AppName=VoxDeck
AppVersion={#Version}
AppPublisher=surlysi
DefaultDirName={autopf}\VoxDeck
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=VoxDeck-Setup-{#Version}
SetupIconFile=..\voxdeck.ico
UninstallDisplayIcon={app}\VoxDeck.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
AppMutex=VoxDeck.SingleInstance

[Tasks]
Name: desktopicon; Description: "Create a desktop shortcut"

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\VoxDeck"; Filename: "{app}\VoxDeck.exe"
Name: "{autodesktop}\VoxDeck"; Filename: "{app}\VoxDeck.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\VoxDeck.exe"; Description: "Open VoxDeck"; Flags: nowait postinstall skipifsilent
