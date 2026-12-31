#define MyAppName "Serial Monitor"
#define MyAppExeName "SerialMonitor.WinUI.exe"
#define MyAppPublisher "Serial Monitor"
#define MyAppVersion "1.10.0"
#define BuildTimestamp GetDateTimeString('yyyymmdd_hhnn', '', '')
#ifndef PortableSourceDir
  #define PortableSourceDir "..\release\SerialMonitorPortable"
#endif

[Setup]
AppId={{BA846EA7-2A2B-46B6-A501-3D79E6C4908B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\SerialMonitor
DisableDirPage=no
UsePreviousAppDir=yes
AlwaysShowDirOnReadyPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=auto
OutputDir=..\release\installer
OutputBaseFilename=SerialMonitorSetup_{#BuildTimestamp}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
SetupLogging=yes
CloseApplications=force
RestartApplications=no
LicenseFile=..\LICENSE
SetupIconFile={#PortableSourceDir}\Assets\AppIcon\SerialMonitor.ico
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PortableSourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; A recursive copy alone would leave previous auto-discovery files enabled.
Type: files; Name: "{app}\agent-plugin\plugins\serial-monitor\mcp.json"; Check: IsBundledMcp('mcp.json', '9202FB03A08221C1ACA6AF3B540D52C907FC35558099DB5F012AC9D413D3ED64', '02D6DE794B2F145435851259F2D45E72BD76B9A72B11884C062D9294CFF1A562')
Type: files; Name: "{app}\agent-plugin\plugins\serial-monitor\.mcp.json"; Check: IsBundledMcp('.mcp.json', '93AA170D88BC1BF51D38D03CAB879A54CC58C8A87AD04B1A87CD7BEB5DDD723A', '9AF2146D48497A22DEFE71B4F2A40E9665C3501DB8F0FE1A9CF9F8A135A174B4')
Type: files; Name: "{app}\agent-plugin\plugins\serial-monitor\mcp.codex.json"; Check: IsBundledMcp('mcp.codex.json', '831BC1C5A22A5377EC51FB3DD48C47DA72EB7F13F6A684A5C26BAF6F8F8C8A17', 'F9989A1A23CB47D9EEEE3CF4B5B8610E287D6D78B8A5F8823694FBE2CF805A76')

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent unchecked

[Code]
function IsBundledMcp(Name, OriginalHash, UnifiedHash: String): Boolean;
var
  Path, Digest: String;
begin
  Result := False;
  Path := ExpandConstant('{app}\agent-plugin\plugins\serial-monitor\') + Name;
  if not FileExists(Path) then Exit;
  try
    Digest := GetSHA256OfFile(Path);
    Result := (CompareText(Digest, OriginalHash) = 0) or (CompareText(Digest, UnifiedHash) = 0);
  except
    Log('Preserving unreadable MCP configuration: ' + Name);
  end;
end;
