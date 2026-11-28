#ifndef MyAppVersion
  #define MyAppVersion "1.1.1"
#endif
#define LrxAppMutex "Local\LRXCore_SingleInstance_Mutex_v1"

[Setup]
AppId={{8F4C2B7E-6D31-4E5B-9A1C-4E7D8B2A91F3}
AppName=LRX Core
AppVersion={#MyAppVersion}
AppVerName=LRX Core v{#MyAppVersion}
AppPublisher=Mericsdc
AppPublisherURL=https://github.com/Mericsdc/LRXCore
AppSupportURL=https://github.com/Mericsdc/LRXCore/issues
AppUpdatesURL=https://github.com/Mericsdc/LRXCore/releases
DefaultDirName={autopf}\LRX Core
DefaultGroupName=LRX Core
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=LRXCore-Setup-{#MyAppVersion}
SetupIconFile=..\Assets\app_icon.ico
UninstallDisplayIcon={app}\LRXCore.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ChangesAssociations=yes
AppMutex={#LrxAppMutex}
CloseApplications=force
CloseApplicationsFilter=*.exe
SetupLogging=yes

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\LRX Core"; Filename: "{app}\LRXCore.exe"; IconFilename: "{app}\LRXCore.exe"
Name: "{group}\LRX Core Kaldır"; Filename: "{uninstallexe}"
Name: "{autodesktop}\LRX Core"; Filename: "{app}\LRXCore.exe"; IconFilename: "{app}\LRXCore.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\LRXCore.exe"; Description: "{cm:LaunchProgram,LRX Core}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\LRXCore.exe"; Flags: nowait skipifnotsilent

[Code]
function InitializeSetup(): Boolean;
var
  Attempt: Integer;
begin
  Result := True;
  if not WizardSilent or not CheckForMutexes('{#LrxAppMutex}') then
    Exit;

  { Earlier LRX Core versions launch silent Setup before releasing the application mutex.
    InitializeSetup runs before Inno's AppMutex check. Leave that check in place after the wait. }
  Log('Waiting for LRX Core to exit before upgrading.');
  for Attempt := 1 to 150 do
  begin
    Sleep(200);
    if not CheckForMutexes('{#LrxAppMutex}') then
    begin
      Log('LRX Core exited. Continuing the upgrade.');
      Exit;
    end;
  end;
  Log('Timed out waiting for LRX Core. Applying the normal running-application check.');
end;
