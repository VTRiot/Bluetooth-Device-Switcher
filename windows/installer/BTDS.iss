#ifndef BuildDir
  #define BuildDir "..\build"
#endif
#define AppVersion "1.0.2"
#define FileVersion "1.0.2.2"

[Setup]
AppId=BTDS.BluetoothDeviceSwitcher
AppName=Bluetooth Device Switcher
AppVersion={#AppVersion}
VersionInfoVersion={#FileVersion}
VersionInfoProductTextVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\BTDS
DefaultGroupName=BTDS
PrivilegesRequired=lowest
MinVersion=10.0.17763
SetupIconFile=..\Assets\BTDS.ico
UninstallDisplayIcon={app}\BTDS.exe
OutputDir={#BuildDir}\installer
OutputBaseFilename=BTDS-Setup-{#AppVersion}
WizardStyle=modern

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#BuildDir}\BTDS.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\BTDS.exe.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "First-Setup.html"; DestDir: "{app}"; Flags: ignoreversion
Source: "Android-Download.png"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\zxing.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\ZXing.Net.LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\Measure-BluetoothAudio.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\NativeBluetoothDisconnect.cs"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\WindowsAudioOutput.cs"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\BluetoothDevicePairing\BluetoothDevicePairing.zip"; DestDir: "{app}\BluetoothDevicePairing"; Flags: ignoreversion
Source: "{#BuildDir}\BluetoothDevicePairing\official-release\BluetoothDevicePairing.exe"; DestDir: "{app}\BluetoothDevicePairing\official-release"; Flags: ignoreversion
Source: "{#BuildDir}\BluetoothDevicePairing\LICENSE.txt"; DestDir: "{app}\BluetoothDevicePairing"; Flags: ignoreversion

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: "startup"; Description: "{cm:StartInTray}"

[CustomMessages]
japanese.StartInTray=サインイン時に BTDS をタスクトレイで起動する
english.StartInTray=Start BTDS in the notification area at sign-in
japanese.FirstSetup=BTDS の初回設定ガイドを開く
english.FirstSetup=Open the BTDS first setup guide (Japanese)
japanese.LaunchBTDS=BTDS を開く
english.LaunchBTDS=Open BTDS

[Icons]
Name: "{autoprograms}\BTDS"; Filename: "{app}\BTDS.exe"; IconFilename: "{app}\BTDS.exe"
Name: "{autoprograms}\{cm:FirstSetup}"; Filename: "{app}\First-Setup.html"; IconFilename: "{app}\BTDS.exe"
Name: "{autodesktop}\BTDS"; Filename: "{app}\BTDS.exe"; IconFilename: "{app}\BTDS.exe"; Tasks: desktopicon
Name: "{userstartup}\BTDS"; Filename: "{app}\BTDS.exe"; Parameters: "--tray"; IconFilename: "{app}\BTDS.exe"; Tasks: startup

[Run]
Filename: "{app}\BTDS.exe"; Description: "{cm:LaunchBTDS}"; Flags: postinstall nowait skipifsilent
Filename: "{app}\First-Setup.html"; Description: "{cm:FirstSetup}"; Flags: postinstall shellexec skipifsilent

[InstallDelete]
Type: files; Name: "{userstartup}\BTDS.lnk"; Tasks: not startup

[UninstallDelete]
Type: files; Name: "{userstartup}\BTDS.lnk"

[Code]
var
  InitializedStartupTask: Boolean;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID <> wpSelectTasks) or InitializedStartupTask then
    Exit;
  InitializedStartupTask := True;
  if RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\BTDS.BluetoothDeviceSwitcher_is1') then
  begin
    if FileExists(ExpandConstant('{userstartup}\BTDS.lnk')) then
      WizardSelectTasks('startup')
    else
      WizardSelectTasks('!startup');
  end;
end;
