#define MyAppName "DAC Control Center"
#define MyAppVersion "9.10.0"
#define MyAppPublisher "DAC Control Center"
#define MyAppExeName "DAC Control Center.exe"

[Setup]
AppId={{6A2A72C9-8C65-4A89-A23D-5E18A8C09A70}
AppName={#MyAppName}
; Matches the single-instance mutex in App.xaml.cs, so setup asks to close a running copy.
AppMutex=DACControlCenter.SingleInstance
AppVersion={#MyAppVersion}
VersionInfoVersion=9.10.0.0
VersionInfoProductTextVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\DAC Control Center
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
PrivilegesRequired=admin
OutputDir=Output
OutputBaseFilename=DAC-Control-Center-Setup-{#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\Assets\DAC-Control-Center.ico

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{cmd}"; Parameters: "/C reg delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v ""DAC Control Center"" /f"; Flags: runhidden; RunOnceId: "RemoveDACControlCenterStartup"

[Code]
// Uninstall leaves settings and headphone profiles by default, so a reinstall keeps them.
// An interactive uninstall asks whether to delete them as well.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  SettingsDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    SettingsDir := ExpandConstant('{localappdata}\DAC Control Center');
    if DirExists(SettingsDir) and (not UninstallSilent) then
      if MsgBox('Also delete your DAC Control Center settings and headphone profiles?' + #13#10#13#10 +
                'Choose No to keep them for a later reinstall.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(SettingsDir, True, True, True);
  end;
end;
