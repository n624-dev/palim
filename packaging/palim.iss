#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef PublishDir
  #error PublishDir is required
#endif
#ifndef OutputDir
  #error OutputDir is required
#endif
#ifndef TargetArch
  #error TargetArch is required
#endif

#define AppName "Palim"
#define AppExe "Palim.exe"
#define AppIdValue "7E2B5C1A-4F0D-4B7E-9C57-2A6D0E3F8B41"
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + AppIdValue + "}_is1"
#define RunKey "Software\Microsoft\Windows\CurrentVersion\Run"
#define RunValue "Palim"
; Names used before 1.0, to replace an installed MSYS OneDrive Backup.
#define OldAppExe "MsysOneDriveBackup.exe"
#define OldRunValue "MsysOneDriveBackup"
#define OldDirName "msys-onedrive-backup"

[Setup]
AppId={{{#AppIdValue}}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=n624-dev
AppPublisherURL=https://github.com/n624-dev/palim
AppSupportURL=https://github.com/n624-dev/palim/issues
AppUpdatesURL=https://github.com/n624-dev/palim/releases
DefaultDirName={localappdata}\Programs\palim
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
MinVersion=10.0.17763
#if TargetArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible and not arm64
ArchitecturesInstallIn64BitMode=x64compatible
#endif
OutputDir={#OutputDir}
OutputBaseFilename=palim-{#AppVersion}-{#TargetArch}-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\Palim.App\app.ico
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"; InfoBeforeFile: "install-info.txt"
Name: "english"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "install-info.en.txt"

[CustomMessages]
japanese.UpdateTitle={#AppName} を更新
japanese.ReinstallTitle={#AppName} を再インストール
japanese.UpdateButton=更新する
japanese.ReinstallButton=再インストール
japanese.InstalledVersion=現在のバージョン
japanese.NewVersion=インストールするバージョン
japanese.CloseFailed=実行中の {#AppName} を終了できませんでした。処理の完了を待ってトレイから終了し、もう一度実行してください。
japanese.MoveFailed=以前のインストールを整理できませんでした。アプリを完全に終了して、もう一度実行してください。
english.UpdateTitle=Update {#AppName}
english.ReinstallTitle=Reinstall {#AppName}
english.UpdateButton=Update
english.ReinstallButton=Reinstall
english.InstalledVersion=Installed version
english.NewVersion=Version to install
english.CloseFailed={#AppName} could not be closed. Wait for the current operation, exit it from the tray and try again.
english.MoveFailed=The previous installation could not be removed. Fully exit the app and try again.

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  PreviousVersion: String;
  PreviousInstallDir: String;
  PreviousUninstaller: String;
  MigrateStartup: Boolean;
  Renaming: Boolean;

{ True only for the exact command this app writes, from any folder. }
function IsOwnStartupCommand(const Command, Exe: String): Boolean;
var Suffix: String;
begin
  Suffix := '\' + Exe + '" --background';
  Result := (Length(Command) > Length(Suffix)) and (Copy(Command, 1, 1) = '"') and
    (CompareText(Copy(Command, Length(Command) - Length(Suffix) + 1, Length(Suffix)), Suffix) = 0);
end;

function InitializeSetup: Boolean;
var Command: String;
begin
  PreviousVersion := '';
  PreviousInstallDir := '';
  PreviousUninstaller := '';
  RegQueryStringValue(HKCU, '{#UninstallKey}', 'DisplayVersion', PreviousVersion);
  RegQueryStringValue(HKCU, '{#UninstallKey}', 'InstallLocation', PreviousInstallDir);
  RegQueryStringValue(HKCU, '{#UninstallKey}', 'UninstallString', PreviousUninstaller);
  MigrateStartup := (RegQueryStringValue(HKCU, '{#RunKey}', '{#RunValue}', Command) and IsOwnStartupCommand(Command, '{#AppExe}')) or
    (RegQueryStringValue(HKCU, '{#RunKey}', '{#OldRunValue}', Command) and IsOwnStartupCommand(Command, '{#OldAppExe}'));
  Renaming := (PreviousInstallDir <> '') and FileExists(AddBackslash(PreviousInstallDir) + '{#OldAppExe}');
  Result := True;
end;

{ Asks a running instance to stop copying and quit. It never kills the process. }
function CloseRunningApp(const Exe: String): Boolean;
var ExitCode: Integer;
begin
  Result := True;
  if FileExists(Exe) then
    Result := Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, ExitCode) and (ExitCode = 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Uninstaller, Exe: String; ExitCode: Integer;
begin
  Result := '';
  if (PreviousVersion = '') or (PreviousInstallDir = '') then Exit;
  if Renaming then Exe := '{#OldAppExe}' else Exe := '{#AppExe}';
  if not CloseRunningApp(AddBackslash(PreviousInstallDir) + Exe) then begin
    Result := ExpandConstant('{cm:CloseFailed}');
    Exit;
  end;
  { A renamed app is always removed first, so no file or shortcut with the old name stays. }
  if Renaming or (CompareText(AddBackslash(PreviousInstallDir), AddBackslash(WizardDirValue)) <> 0) then begin
    { The registered uninstaller removes only its own files. Settings and recovery data stay. }
    Uninstaller := RemoveQuotes(PreviousUninstaller);
    if (CompareText(AddBackslash(ExtractFileDir(Uninstaller)), AddBackslash(PreviousInstallDir)) <> 0) or
       not FileExists(Uninstaller) or
       not Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', PreviousInstallDir, SW_HIDE, ewWaitUntilTerminated, ExitCode) or
       (ExitCode <> 0) then
      Result := ExpandConstant('{cm:MoveFailed}');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  { Startup turned on in the app, possibly from another folder, now points at this install. }
  if (CurStep = ssPostInstall) and MigrateStartup then begin
    RegWriteStringValue(HKCU, '{#RunKey}', '{#RunValue}', '"' + ExpandConstant('{app}\{#AppExe}') + '" --background');
    RegDeleteValue(HKCU, '{#RunKey}', '{#OldRunValue}');
  end;
end;

procedure InitializeWizard;
var Title, OldDefault: String;
begin
  { The old default folder gets the new name. A folder the user chose is kept. }
  OldDefault := ExpandConstant('{localappdata}\Programs\{#OldDirName}');
  if Renaming and (CompareText(AddBackslash(WizardForm.DirEdit.Text), AddBackslash(OldDefault)) = 0) then
    WizardForm.DirEdit.Text := ExpandConstant('{localappdata}\Programs\palim');
  if PreviousVersion = '' then Exit;
  if PreviousVersion = '{#AppVersion}' then Title := ExpandConstant('{cm:ReinstallTitle}')
  else Title := ExpandConstant('{cm:UpdateTitle}');
  WizardForm.Caption := Title;
  WizardForm.WelcomeLabel1.Caption := Title;
  WizardForm.WelcomeLabel2.Caption := ExpandConstant('{cm:InstalledVersion}') + ': ' + PreviousVersion + #13#10 +
    ExpandConstant('{cm:NewVersion}') + ': {#AppVersion}';
  WizardForm.ReadyLabel.Caption := Title;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (PreviousVersion <> '') and (CurPageID = wpReady) then
    if PreviousVersion = '{#AppVersion}' then WizardForm.NextButton.Caption := ExpandConstant('{cm:ReinstallButton}')
    else WizardForm.NextButton.Caption := ExpandConstant('{cm:UpdateButton}');
end;

function InitializeUninstall: Boolean;
begin
  Result := CloseRunningApp(ExpandConstant('{app}\{#AppExe}'));
  if not Result then
    SuppressibleMsgBox(ExpandConstant('{cm:CloseFailed}'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Command: String;
begin
  if CurUninstallStep = usUninstall then
    if RegQueryStringValue(HKCU, '{#RunKey}', '{#RunValue}', Command) then
      if CompareText(Command, '"' + ExpandConstant('{app}\{#AppExe}') + '" --background') = 0 then
        RegDeleteValue(HKCU, '{#RunKey}', '{#RunValue}');
end;
