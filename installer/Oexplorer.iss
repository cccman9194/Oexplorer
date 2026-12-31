#define MyAppName "Oexplorer"
#define MyAppVersion "1.0.3"
#define MyAppPublisher "Oexplorer"
#define MyAppExeName "Oexplorer.exe"

[Setup]
AppId={{8C9E5A3F-4D21-4B6C-9F32-2E1A8D7B0101}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UsePreviousTasks=no
ChangesAssociations=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..
OutputBaseFilename=OexplorerSetup
SetupIconFile=..\src\Oexplorer.App\Assets\Oexplorer.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
korean.TaskDesktop=바탕 화면에 Oexplorer 바로가기 만들기
korean.GroupIcons=추가 아이콘:
korean.GroupShell=Windows 탐색기 통합 (안전한 사용자 단위 설정):
korean.TaskContextMenu=폴더/드라이브 우클릭 메뉴에 'Oexplorer로 열기' 추가
korean.TaskDefaultExplorer=Oexplorer를 Windows 기본 파일 탐색기로 지정 (폴더 · 드라이브 · 크롬 '폴더 열기' · Win+E)
korean.CtxOpen=Oexplorer로 열기
korean.CtxOpenHere=여기서 Oexplorer 열기
korean.UninstallLabel=Oexplorer 제거
korean.LaunchApp=Oexplorer 실행

english.TaskDesktop=Create a desktop shortcut for Oexplorer
english.GroupIcons=Additional icons:
english.GroupShell=Windows Explorer Integration (Safe Per-User HKCU):
english.TaskContextMenu=Add 'Open with Oexplorer' to folder and drive context menus
english.TaskDefaultExplorer=Set Oexplorer as default Windows File Explorer (Folders, Drives, Chrome 'Show in folder', Win+E)
english.CtxOpen=Open with Oexplorer
english.CtxOpenHere=Open Oexplorer here
english.UninstallLabel=Uninstall Oexplorer
english.LaunchApp=Launch Oexplorer

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:GroupIcons}"
Name: "contextmenu"; Description: "{cm:TaskContextMenu}"; GroupDescription: "{cm:GroupShell}"
Name: "defaultexplorer"; Description: "{cm:TaskDefaultExplorer}"; GroupDescription: "{cm:GroupShell}"; Flags: unchecked

[Files]
Source: "..\publish\win-x64\Oexplorer.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\restore_windows_explorer.reg"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallLabel}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; 우클릭 메뉴 등록
Root: HKCU; Subkey: "Software\Classes\Directory\shell\Oexplorer"; ValueType: string; ValueName: ""; ValueData: "{cm:CtxOpen}"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\Oexplorer"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\Oexplorer\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\Oexplorer"; ValueType: string; ValueName: ""; ValueData: "{cm:CtxOpenHere}"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\Oexplorer"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\Oexplorer\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%V"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\Drive\shell\Oexplorer"; ValueType: string; ValueName: ""; ValueData: "{cm:CtxOpen}"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Drive\shell\Oexplorer"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Drive\shell\Oexplorer\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" %1"; Tasks: contextmenu

; 선택 옵션: Oexplorer를 Windows 기본 파일 탐색기로 지정 (안전한 HKCU 단위)
Root: HKCU; Subkey: "Software\Classes\Directory\shell"; ValueType: string; ValueName: ""; ValueData: "open"; Tasks: defaultexplorer
Root: HKCU; Subkey: "Software\Classes\Directory\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey; Tasks: defaultexplorer
Root: HKCU; Subkey: "Software\Classes\Directory\shell\open\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: ""; Tasks: defaultexplorer

Root: HKCU; Subkey: "Software\Classes\Drive\shell"; ValueType: string; ValueName: ""; ValueData: "open"; Tasks: defaultexplorer
Root: HKCU; Subkey: "Software\Classes\Drive\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" %1"; Flags: uninsdeletekey; Tasks: defaultexplorer
Root: HKCU; Subkey: "Software\Classes\Drive\shell\open\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: ""; Tasks: defaultexplorer

Root: HKCU; Subkey: "Software\Classes\CLSID\{{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletekey; Tasks: defaultexplorer
Root: HKCU; Subkey: "Software\Classes\CLSID\{{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: ""; Tasks: defaultexplorer

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Classes\Directory\shell', '');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\shell\open');
    RegDeleteValue(HKCU, 'Software\Classes\Drive\shell', '');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Drive\shell\open');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}');
  end;
end;
