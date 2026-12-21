#define AppVersion GetVersionNumbersString("..\dist\Shima.exe")
[Setup]
AppId=Miruku-H.Shima
AppName=Shima
AppVersion={#AppVersion}
AppPublisher=Miruku-H
AppPublisherURL=https://shima.miruku.tech/
DefaultDirName={localappdata}\Programs\Shima
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=Shima-Setup
SetupIconFile=..\src\Shima.App\app.ico
UninstallDisplayIcon={app}\Shima.exe
VersionInfoVersion={#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
RestartApplications=no
UsePreviousTasks=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
en.Startup=Launch Shima when I sign in
zh.Startup=登录 Windows 时启动 Shima
en.ClearSettings=Also delete Shima settings? The portable app shares these settings. Choose No to keep them.
zh.ClearSettings=同时删除 Shima 设置吗？免安装版也使用这些设置。选择“否”即可保留。
en.StartConflict=A different Shima startup entry already exists. Manage it in Shima settings.
zh.StartConflict=已有其他路径的 Shima 开机启动项。请在 Shima 设置中管理。

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: "startup"; Description: "{cm:Startup}"; Flags: unchecked

[Files]
Source: "..\dist\Shima.exe"; DestDir: "{app}"; Flags: replacesameversion

[Icons]
Name: "{userprograms}\Shima"; Filename: "{app}\Shima.exe"
Name: "{userdesktop}\Shima"; Filename: "{app}\Shima.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Shima.exe"; Description: "{cm:LaunchProgram,Shima}"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function OwnStartup(Value: String): Boolean;
var
  Exe: String;
begin
  Exe := ExpandConstant('"{app}\Shima.exe"');
  Result := (CompareText(Value, Exe + ' --autostart') = 0) or (CompareText(Value, Exe) = 0);
end;

procedure CurStepChanged(Step: TSetupStep);
var
  Current: String;
begin
  if (Step = ssPostInstall) and WizardIsTaskSelected('startup') then begin
    if RegValueExists(HKCU, RunKey, 'Shima') and
       (not RegQueryStringValue(HKCU, RunKey, 'Shima', Current) or not OwnStartup(Current)) then
      SuppressibleMsgBox(CustomMessage('StartConflict'), mbInformation, MB_OK, IDOK)
    else
      RegWriteStringValue(HKCU, RunKey, 'Shima', ExpandConstant('"{app}\Shima.exe" --autostart'));
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Current, Config: String;
begin
  if Step = usPostUninstall then begin
    if RegQueryStringValue(HKCU, RunKey, 'Shima', Current) and OwnStartup(Current) then
      RegDeleteValue(HKCU, RunKey, 'Shima');
    Config := ExpandConstant('{userappdata}\Shima\config.json');
    if not UninstallSilent and FileExists(Config) then
      if MsgBox(CustomMessage('ClearSettings'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DeleteFile(Config);
  end;
end;
