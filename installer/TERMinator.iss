; TERMinator Windows installer
;
; Build (online, ~21 MB — downloads the .NET runtime only if missing):
;   "C:\Program Files\Inno Setup 7\ISCC.exe" installer\TERMinator.iss
; Build (offline, ~80 MB — runtime bundled; requires installer\redist\windowsdesktop-runtime-win-x64.exe):
;   "C:\Program Files\Inno Setup 7\ISCC.exe" /DOFFLINE installer\TERMinator.iss
;
; NOTE: the app is framework-dependent and needs the .NET 8 Desktop Runtime (x64).
; NOTE: libvlc\win-x64\plugins\ MUST keep its directory structure — VLC probes that
;       path at runtime. Flattening it silently breaks TAP+ video playback.

#define AppName        "TERMinator"
#define AppVersion     "1.1.7"
#define AppPublisher   "JSONBourne Innovations"
#define AppExeName     "TERMinator.exe"
#define SourceDir      "..\src\TERMinator.Windows\bin\x64\Release\net8.0-windows"
#define DotNetUrl      "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe"
#define DotNetRedist   "windowsdesktop-runtime-win-x64.exe"
; File name carries the version without dots: TERMinator-Setup-111.exe
#define AppVersionFlat StringChange(AppVersion, ".", "")

[Setup]
AppId={{B64495F0-0D1F-4CC2-94CA-73CD9C9511D7}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} {#AppVersion}
OutputDir=..\dist
#ifdef OFFLINE
OutputBaseFilename={#AppName}-Setup-{#AppVersionFlat}-offline
#else
OutputBaseFilename={#AppName}-Setup-{#AppVersionFlat}
#endif
SetupIconFile=..\src\TERMinator.Windows\app.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; x64 only — matches the win-x64 build and the x64 runtime it requires
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
; Restart Manager: cleanly close a running TERMinator during upgrade
CloseApplications=yes
RestartApplications=no
DisableProgramGroupPage=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "protocols";   Description: "Open telnet://, rlogin:// and ssh:// links with {#AppName}"; GroupDescription: "Integration:"; Flags: unchecked

[Files]
; Whole build tree, structure preserved (libvlc\win-x64\plugins\ depends on it).
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"
#ifdef OFFLINE
Source: "redist\{#DotNetRedist}"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsDotNet
#endif

[Icons]
Name: "{group}\{#AppName}";        Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}";  Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\telnet"; ValueType: string; ValueName: ""; ValueData: "URL:Telnet Protocol"; Flags: uninsdeletekey; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\telnet"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\telnet\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\rlogin"; ValueType: string; ValueName: ""; ValueData: "URL:Rlogin Protocol"; Flags: uninsdeletekey; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\rlogin"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\rlogin\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\ssh"; ValueType: string; ValueName: ""; ValueData: "URL:SSH Protocol"; Flags: uninsdeletekey; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\ssh"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Tasks: protocols
Root: HKA; Subkey: "Software\Classes\ssh\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""; Tasks: protocols

[Run]
#ifdef OFFLINE
Filename: "{tmp}\{#DotNetRedist}"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing the .NET 8 Desktop Runtime..."; Check: NeedsDotNet
#else
Filename: "{tmp}\{#DotNetRedist}"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing the .NET 8 Desktop Runtime..."; Check: NeedsDotNet
#endif
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
; Help > Check for Updates runs this installer with /SILENT /RELAUNCH=1: start TERMinator again afterwards, as the user
Filename: "{app}\{#AppExeName}"; Flags: nowait runasoriginaluser; Check: RelaunchAfterUpdate

; NOTE: nothing here removes %APPDATA%\TERMinator. That directory holds phonebook.json,
; settings.json, credentials.dat, ssh_keys.p15, soundtracks\ and snapshots\ — user data that
; must survive uninstall and upgrade. Inno only removes what it installed, so leave it alone.

[Code]
var
  DownloadPage: TDownloadWizardPage;

{ True if a .NET Desktop Runtime of major version >= 8 (x64) is present.
  Scans the shared framework folder — more reliable than the registry, which
  differs between the 32-bit and 64-bit views. }
function IsDotNet8DesktopInstalled: Boolean;
var
  FindRec: TFindRec;
  Base, Name: String;
  Dot, Major: Integer;
begin
  Result := False;
  Base := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App');
  if FindFirst(Base + '\*', FindRec) then begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then begin
          Name := FindRec.Name;
          Dot := Pos('.', Name);
          if Dot > 1 then begin
            Major := StrToIntDef(Copy(Name, 1, Dot - 1), 0);
            if Major >= 8 then begin
              Result := True;
              Exit;
            end;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

{ True when the app's updater started this installer (/RELAUNCH=1). }
function RelaunchAfterUpdate: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

function NeedsDotNet: Boolean;
begin
  Result := not IsDotNet8DesktopInstalled;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
#ifndef OFFLINE
  { Online build: fetch the runtime just before installing, and only if it's missing. }
  if (CurPageID = wpReady) and NeedsDotNet then begin
    DownloadPage.Clear;
    DownloadPage.Add('{#DotNetUrl}', '{#DotNetRedist}', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        MsgBox('The .NET 8 Desktop Runtime could not be downloaded.'#13#10#13#10 +
               GetExceptionMessage + #13#10#13#10 +
               'Install it manually from https://dotnet.microsoft.com/download/dotnet/8.0 ' +
               '(Desktop Runtime, x64), then run this installer again.',
               mbCriticalError, MB_OK);
        Result := False;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
#endif
end;
