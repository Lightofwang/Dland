; DLAND Windows x64 Installer Script (Inno Setup 6)
; Per-user installation (zero UAC elevation required) with clean uninstaller.

; Default fallback for local manual ISCC runs; release CI overrides via /DMyAppVersion=<ver>.
#ifndef MyAppVersion
  #define MyAppVersion "0.3.0"
#endif

#ifndef MyExePath
  #define MyExePath "..\target\release\DLAND.exe"
#endif

#ifndef MyOutputDir
  #define MyOutputDir "..\dist"
#endif

#ifndef MyOutputBaseFilename
  #define MyOutputBaseFilename "DLAND-" + MyAppVersion + "-win-x64-setup"
#endif

[Setup]
AppId={{9F3B27F1-4D8C-4D9A-9D84-3A61E841D7A2}
AppName=DLAND
AppVersion={#MyAppVersion}
AppVerName=DLAND {#MyAppVersion}
AppPublisher=Lightofwang
AppPublisherURL=https://github.com/Lightofwang/Dland
AppSupportURL=https://github.com/Lightofwang/Dland/issues
DefaultDirName={autopf}\DLAND
DefaultGroupName=DLAND
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir={#MyOutputDir}
OutputBaseFilename={#MyOutputBaseFilename}
SetupIconFile=app.ico
UninstallDisplayIcon={app}\DLAND.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "Start DLAND automatically when Windows starts"; GroupDescription: "Startup:"

[Files]
Source: "{#MyExePath}"; DestDir: "{app}"; DestName: "DLAND.exe"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\DLAND"; Filename: "{app}\DLAND.exe"; IconFilename: "{app}\DLAND.exe"
Name: "{autodesktop}\DLAND"; Filename: "{app}\DLAND.exe"; IconFilename: "{app}\DLAND.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DLAND"; ValueData: """{app}\DLAND.exe"" --autostart"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\DLAND.exe"; Description: "{cm:LaunchProgram,DLAND}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'DLAND');
  end;
end;
