; APZZ ULTIMATE Windows Bootstrap Installer Script (Inno Setup 6)
; Installer target < 20 MB: packages framework-dependent APZZUltimate.exe (~7.7 MB)
; and bootstraps official Microsoft .NET 10 Desktop Runtime (x64) if missing.
#define MyAppName "APZZ ULTIMATE"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "APZZ Systems"
#define MyAppExeName "APZZUltimate.exe"
#define DotNet10RuntimeUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"

[Setup]
AppId={{8D6B4F2E-7B2C-4C19-9E55-12345678APZZ}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\APZZUltimate
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\release
OutputBaseFilename=APZZUltimate-Setup
SetupIconFile=..\assets\apzz.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional shortcuts:"

[Files]
Source: "..\release\APZZUltimate\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\release\APZZUltimate\README.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\release\APZZUltimate\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\release\APZZUltimate\ReleaseNotes.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
var
  DownloadPage: TDownloadWizardPage;

function HasDotNet10DesktopRuntimeInDir(const BaseDir: string): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if DirExists(BaseDir + '\shared\Microsoft.WindowsDesktop.App') then
  begin
    if FindFirst(BaseDir + '\shared\Microsoft.WindowsDesktop.App\10.*', FindRec) then
    begin
      try
        Result := (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0;
      finally
        FindClose(FindRec);
      end;
    end;
  end;
end;

function IsDotNet10DesktopRuntimeInstalled(): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if Pos('10.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  if HasDotNet10DesktopRuntimeInDir(ExpandConstant('{commonpf64}\dotnet')) then
  begin
    Result := True;
    Exit;
  end;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  RuntimeInstallerPath: string;
  ResultCode: Integer;
begin
  Result := True;
  if CurPageID = wpReady then
  begin
    if not IsDotNet10DesktopRuntimeInstalled() then
    begin
      DownloadPage.Clear;
      DownloadPage.Add('{#DotNet10RuntimeUrl}', 'windowsdesktop-runtime-10-win-x64.exe', '');
      DownloadPage.Show;
      try
        try
          DownloadPage.Download;
          RuntimeInstallerPath := ExpandConstant('{tmp}\windowsdesktop-runtime-10-win-x64.exe');
          if FileExists(RuntimeInstallerPath) then
          begin
            if not ShellExec('runas', RuntimeInstallerPath, '/install /passive /norestart', '', SW_SHOW, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
            begin
              SuppressibleMsgBox('Microsoft .NET 10 Desktop Runtime setup returned exit code ' + IntToStr(ResultCode) + '. You may install it manually from https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe.', mbInformation, MB_OK, IDOK);
            end;
          end;
        except
          if DownloadPage.AbortedByUser then
            Result := False
          else
            SuppressibleMsgBox('Unable to download Microsoft .NET 10 Desktop Runtime (x64). Check internet connectivity or install it manually from https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe.', mbError, MB_OK, IDOK);
        end;
      finally
        DownloadPage.Hide;
      end;
    end;
  end;
end;

// Preserve %LocalAppData%\APZZUltimate (SQLite DB, backups, licenses) on upgrade and uninstall
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\APZZUltimate');
    if DirExists(DataDir) then
    begin
      if ExpandConstant('{param:PURGEDATA|0}') = '1' then
      begin
        DelTree(DataDir, True, True, True);
      end
      else if not UninstallSilent then
      begin
        if MsgBox('Keep your APZZ ULTIMATE license, backups, and SQLite database in:' + #13#10 + DataDir + #13#10#13#10 + 'Click YES to preserve your user data (recommended), or NO to delete it permanently.', mbConfirmation, MB_YESNO) = IDNO then
        begin
          DelTree(DataDir, True, True, True);
        end;
      end;
    end;
  end;
end;
