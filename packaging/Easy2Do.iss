; Windows installer for Easy2Do (Inno Setup 6). To make a new version, from the repo root:
;   1. Raise AppVersion below.
;   2. dotnet publish Easy2Do.Desktop/Easy2Do.Desktop.csproj -c Release -r win-x64 --self-contained true -p:DebugType=none -o publish/win-x64
;   3. ISCC.exe packaging/Easy2Do.iss
; The installer is written to publish/.

#define AppVersion "2.3"
#define AppExe "Easy2Do.Desktop.exe"

[Setup]
; Never change AppId: it is what makes a new version replace the installed one.
AppId={{F86482C8-B7C9-4AC4-A06D-45736100BA09}
AppName=Easy2Do
AppVersion={#AppVersion}
AppPublisher=DrNormR
DefaultDirName={autopf}\Easy2Do
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
SetupIconFile=..\Easy2Do\Assets\post-it-green.ico
UninstallDisplayIcon={app}\{#AppExe}
OutputDir=..\publish
OutputBaseFilename=Easy2Do-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; Ask to close a running Easy2Do, since its files can't be replaced while it is open.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Easy2Do"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\Easy2Do"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,Easy2Do}"; Flags: nowait postinstall skipifsilent
