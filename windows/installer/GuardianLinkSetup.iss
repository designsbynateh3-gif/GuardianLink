; ─────────────────────────────────────────────────────────────────────────────
;  GuardianLink — production Windows installer (Inno Setup)
;
;  WHAT CHANGED AND WHY
;  The previous setup script only *staged* the payload to {tmp} and then handed the whole
;  deployment to install.ps1, which meant the real installer was a PowerShell script (and the
;  Inno part owned no files, so it had Uninstallable=no and no uninstall of its own). This script
;  is now the installer: Inno owns {app}, registers and *verifies* the protection service,
;  creates the shortcuts and the Programs & Features entry, and its own uninstaller tears
;  everything back down. Nothing in the setup path needs PowerShell, Python, Node or any other
;  development dependency on the target computer — only Windows' own sc.exe / netsh / icacls /
;  taskkill / schtasks, plus GuardianLink.exe itself for the steps that must use its own crypto
;  and data formats (identity key, signed onboarding marker, hosts-file cleanup).
;
;  The script is compiled by build_all.ps1 (dev-side only) with ISCC:
;      "C:\Program Files\Inno Setup 7\ISCC.exe" GuardianLinkSetup.iss
;  Output: Output\GuardianLink-Setup.exe
; ─────────────────────────────────────────────────────────────────────────────

#define AppExe "GuardianLink.exe"
#define GuardExe "WinProtectCore.exe"
#define SvcName "WinProtectCoreSvc"
#define AppId "{{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}"
; build_all.ps1 rewrites the line below from Updater\BuildInfo.cs so the version has ONE source.
#define AppVersion "2.3.0"

[Setup]
AppId={#AppId}
AppName=GuardianLink
AppVersion={#AppVersion}
AppVerName=GuardianLink {#AppVersion}
AppPublisher=GuardianLink
AppPublisherURL=https://guardianlink.app
AppSupportURL=https://guardianlink.app
AppUpdatesURL=https://guardianlink.app
AppComments=GuardianLink — parental monitoring and parental control for Windows. Protection is enforced by a system service, so it keeps working even when the visible app is closed.
; Deliberately deep, machine-wide path: nested two levels below Program Files so the install
; location is not a top-level folder a child browsing the disk would land on. The directory page
; is hidden anyway (DisableDirPage=auto below) and every runtime consumer resolves the path from
; the Uninstall registry key, never from a hardcoded guess.
DefaultDirName={autopf}\GuardianLink\System\Core
DefaultGroupName=GuardianLink
DisableProgramGroupPage=yes
AllowNoIcons=yes
OutputDir=Output
OutputBaseFilename=GuardianLink-Setup
Compression=lzma2/max
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
SetupLogging=yes
SetupIconFile=..\publish\Resources\app_icon.ico
UninstallDisplayName=GuardianLink
UninstallDisplayIcon={app}\{#AppExe}
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=GuardianLink
VersionInfoCompany=GuardianLink
VersionInfoDescription=GuardianLink Setup
VersionInfoCopyright=GuardianLink
; Always the deep path above - never re-adopt an older install's {app} (Program Files\GuardianLink)
; from the previous-run registry entry. Stale files at the old root location are swept by
; RemoveLegacyInstallRoot below, so an upgrade can neither stay at the old path nor leave debris.
UsePreviousAppDir=no
CloseApplications=yes
RestartApplications=no
DisableDirPage=auto

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
; Production payload only — no source, no PDBs, no installer scripts, no dev tooling.
Source: "..\publish\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\{#GuardExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\Resources\*"; DestDir: "{app}\Resources"; Flags: ignoreversion recursesubdirs createallsubdirs
; Emergency complete-removal tool (single, clearly-labelled .cmd). It is NOT part of the
; installation mechanism; the supported uninstall paths are Programs & Features and the Start
; Menu 'Remove GuardianLink completely' entry, both wired to Inno's own uninstaller.
Source: "SuperUninstaller.cmd"; DestDir: "{app}\installer"; Flags: ignoreversion
; Standalone uninstaller exe (built by build_all.ps1 from windows\GuardianLink.Uninstaller).
; Same parent-password gate as Inno's own uninstaller; kept beside the app so the removal tool
; exists ON the machine, not only in the original download folder.
Source: "..\GuardianLink.Uninstaller\publish\GuardianLink-Uninstall.exe"; DestDir: "{app}\installer"; Flags: ignoreversion

[InstallDelete]
; Leftovers from the script-based installs: they must not survive into an Inno-owned install.
Type: files; Name: "{app}\*.pdb"
Type: filesandordirs; Name: "{app}\installer\*.ps1"
Type: files; Name: "{app}\installer\update.ps1"
Type: filesandordirs; Name: "{app}\Resources"
Type: files; Name: "{app}\GuardianLinkGoldSetup.exe"

[Icons]
Name: "{group}\GuardianLink"; Filename: "{app}\{#AppExe}"
Name: "{group}\GuardianLink status"; Filename: "{app}\{#AppExe}"
Name: "{group}\Remove GuardianLink completely"; Filename: "{uninstallexe}"; Parameters: "/COMPLETE=1"; Comment: "Uninstall GuardianLink and delete the stored activity history, settings and parent data."
Name: "{autodesktop}\GuardianLink"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon
; Machine-wide Startup shortcut: starts the app for EVERY user at logon, including profiles that
; are created after this install. Inno removes it again on uninstall.
Name: "{commonstartup}\GuardianLink"; Filename: "{app}\{#AppExe}"

[Run]
Filename: "{app}\{#AppExe}"; Description: "Start GuardianLink"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Handled in [Code] so the exit codes can be checked; the entries below are the belt-and-braces
; teardown for the case where the code path could not run.
Filename: "sc.exe"; Parameters: "stop {#SvcName}"; Flags: runhidden; RunOnceId: "StopSvc"
Filename: "sc.exe"; Parameters: "delete {#SvcName}"; Flags: runhidden; RunOnceId: "DeleteSvc"

[Code]
const
  BackupOne = '{commonappdata}\WinProtectCore';
  BackupTwo = '{commonappdata}\Microsoft\Windows\GuardianLinkCache';
  DataFolder = '{commonappdata}\GuardianLink';
  GuardKey = 'Software\WinProtectCore';

var
  CompleteRemoval: Boolean;

{ ── helpers ────────────────────────────────────────────────────────────────── }

function RunHidden(const Exe, Params: String; var ResultCode: Integer): Boolean;
begin
  Result := Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function RunAndWait(const Exe, Params: String): Integer;
var
  ResultCode: Integer;
begin
  ResultCode := -1;
  Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := ResultCode;
end;

function SysExe(const Name: String): String;
begin
  Result := ExpandConstant('{sys}\' + Name);
end;

{ Line break for multi-line messages. Built from Chr() so the compiler never has to tokenize a
  run of character constants next to each other. }
function LineBreak: String;
begin
  Result := Chr(13) + Chr(10);
end;

{ Runs one of GuardianLink.exe's non-interactive installer commands. These report through the exit
  code only (never a dialog), which is why the installer can safely wait on them. }
function GuardianLinkHelper(const Params: String): Integer;
var
  Exe: String;
begin
  Exe := ExpandConstant('{app}\{#AppExe}');
  if not FileExists(Exe) then
  begin
    Log('GuardianLink helper not available: ' + Exe);
    Result := -1;
    Exit;
  end;
  Result := RunAndWait(Exe, Params);
  Log(Format('GuardianLink %s -> exit %d', [Params, Result]));
end;

procedure KillProcess(const ImageName: String);
var
  ResultCode: Integer;
begin
  RunHidden(SysExe('taskkill.exe'), '/IM ' + ImageName + ' /F /T', ResultCode);
end;

{ Stops and deletes a service, clearing restart-on-failure FIRST so Windows cannot bring it back
  while we are removing its binary. }
procedure RemoveServiceCompletely(const Name: String);
var
  ResultCode: Integer;
begin
  RunHidden(SysExe('sc.exe'), 'failure ' + Name + ' reset= 0 actions= ""', ResultCode);
  RunHidden(SysExe('sc.exe'), 'stop ' + Name, ResultCode);
  RunHidden(SysExe('sc.exe'), 'delete ' + Name, ResultCode);
end;

{ Service names used by earlier GuardianLink builds. }
procedure RemoveLegacyServices;
begin
  RemoveServiceCompletely('GuardianLinkService');
  RemoveServiceCompletely('GuardianLinkSvc');
end;

{ Writes the signed authorized-exit marker so the watchdog stands down instead of restoring the
  files we are about to replace or delete. The old scripts wrote a bare timestamp here, which the
  watchdog always rejected (it verifies an HMAC), so it could never actually stand down. }
procedure AuthorizeExitMarker;
var
  Code: Integer;
begin
  Code := GuardianLinkHelper('--authorize-exit');
  if Code <> 0 then
    Log('Warning: could not write the signed authorized-exit marker (exit ' + IntToStr(Code) + '). ' +
        'The watchdog will be stopped and deleted directly instead.');
end;

{ Removes every file/directory at the ROOT of Program Files\GuardianLink EXCEPT the System
  subtree. The pre-2.4 layout installed straight into Program Files\GuardianLink; the current
  layout nests at Program Files\GuardianLink\System\Core. Running this at ssInstall (before the
  new files are copied) means an upgrade from an old build leaves no stale binaries, no stale
  SuperUninstaller and no stale unins000.* uninstaller log next to the new path - while never
  touching the directory the new app folder lives in. }
procedure RemoveLegacyInstallRoot;
var
  Root: String;
  FindRec: TFindRec;
  Names: TStringList;
  I: Integer;
begin
  Root := ExpandConstant('{autopf}\GuardianLink');
  if not DirExists(Root) then Exit;

  Names := TStringList.Create;
  try
    if FindFirst(Root + '\*', FindRec) then
    begin
      try
        repeat
          if (FindRec.Name <> '.') and (FindRec.Name <> '..') and
             (CompareText(FindRec.Name, 'System') <> 0) then
            Names.Add(FindRec.Name);
        until not FindNext(FindRec);
      finally
        FindClose(FindRec);
      end;
    end;
    for I := 0 to Names.Count - 1 do
      DelTree(Root + '\' + Names[I], True, True, True);
  finally
    Names.Free;
  end;
end;

{ Full teardown of any previous install's *service side* so nothing survives to restore the old
  build over the new one. Parent data is never touched here. }
procedure PurgePreviousInstall;
var
  ResultCode: Integer;
begin
  Log('Purging previous GuardianLink service/watchdog state before installing.');

  KillProcess('{#AppExe}');
  KillProcess('{#GuardExe}');
  KillProcess(ChangeFileExt('{#AppExe}', ''));

  { Kill service recovery first: a service marked restart-on-failure would otherwise come back. }
  RemoveServiceCompletely('{#SvcName}');
  RemoveLegacyServices;

  { Scheduled tasks planted by earlier watchdog builds. }
  RunHidden(SysExe('schtasks.exe'), '/Delete /TN "WinProtectCoreWatchdog" /F', ResultCode);
  RunHidden(SysExe('schtasks.exe'), '/Delete /TN "GuardianLinkStartup" /F', ResultCode);

  { Autostart values (machine + the installing user). }
  RegDeleteValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run', 'WinProtectCore');
  RegDeleteValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppExe}');
  RegDeleteValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLink');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'WinProtectCore');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLink');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLinkService');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLinkSvc');

  { BOTH hidden self-heal copies, the update staging folder and stray guard installs. With these
    gone nothing can restore the previous build after the new files land.
    NOTE: HKLM\Software\WinProtectCore (the machine identity key) is deliberately NOT deleted: the
    preserved database is signed with it, and a new key would make the parent's own data read as
    tampering. }
  DelTree(ExpandConstant(BackupOne), True, True, True);
  DelTree(ExpandConstant(BackupTwo), True, True, True);
  DelTree(ExpandConstant(DataFolder) + '\update', True, True, True);
  DelTree(ExpandConstant('{autopf}\WinProtectCore'), True, True, True);
  DelTree(ExpandConstant('{autopf32}\WinProtectCore'), True, True, True);

  { Legacy script-installer Programs & Features entries. Inno writes its own entry under the
    AppId key (*_is1) at the end of setup; the old keys must go or "Apps & features" shows two
    entries and SelfHeal could resolve the OLD InstallLocation from the legacy key. }
  RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink');
  RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE,
    'Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink');
end;

{ ── service registration + verification ────────────────────────────────────── }

{ Forward declarations: Pascal Script resolves calls at compile time, and these two are used by
  the registration routine below them. }
function ServiceRegistered: Boolean; forward;
function ServiceRunning: Boolean; forward;

function RegisterProtectionService: Boolean;
var
  Exe, Description: String;
  ResultCode: Integer;
begin
  Exe := ExpandConstant('{app}\{#GuardExe}');
  if not FileExists(Exe) then
  begin
    Log('Protection service binary missing: ' + Exe);
    Result := False;
    Exit;
  end;

  Description := 'GuardianLink protection service. Keeps parental-control enforcement ' +
                 '(content blocking, restrictions and the session agent) active on this computer, ' +
                 'independent of the GuardianLink application window.';

  RunHidden(SysExe('sc.exe'), 'stop {#SvcName}', ResultCode);
  RunHidden(SysExe('sc.exe'), 'delete {#SvcName}', ResultCode);

  RunHidden(SysExe('sc.exe'),
    'create {#SvcName} binPath= "' + Exe + '" start= auto obj= LocalSystem ' +
    'DisplayName= "GuardianLink Protection Service"', ResultCode);
  if ResultCode <> 0 then
  begin
    Log('sc create failed with code ' + IntToStr(ResultCode));
    Result := False;
    Exit;
  end;

  RunHidden(SysExe('sc.exe'), 'description {#SvcName} "' + Description + '"', ResultCode);
  { Restart on crash: 2s, 5s, 5s, counted over a day so a crash loop is still damped but the
    service always comes back. The installer never relies on the watchdog alone for availability. }
  RunHidden(SysExe('sc.exe'), 'failure {#SvcName} reset= 86400 actions= restart/2000/restart/5000/restart/5000', ResultCode);
  { SYSTEM + Administrators only. }
  RunHidden(SysExe('sc.exe'),
    'sdset {#SvcName} D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)', ResultCode);
  RunHidden(SysExe('sc.exe'), 'start {#SvcName}', ResultCode);

  Result := ServiceRegistered;
end;

function ServiceRegistered: Boolean;
var
  ImagePath: String;
  StartType: Cardinal;
begin
  Result := RegQueryStringValue(HKEY_LOCAL_MACHINE,
    'SYSTEM\CurrentControlSet\Services\{#SvcName}', 'ImagePath', ImagePath)
    and (Pos('{#GuardExe}', ImagePath) > 0)
    and RegQueryDWordValue(HKEY_LOCAL_MACHINE,
      'SYSTEM\CurrentControlSet\Services\{#SvcName}', 'Start', StartType)
    and (StartType = 2);   { 2 = automatic: must not depend on Startup folders or a logon script }
end;

function ServiceRunning: Boolean;
var
  OutputFile, Text: AnsiString;
  ResultCode: Integer;
begin
  OutputFile := ExpandConstant('{tmp}\gl_service_query.txt');
  DeleteFile(OutputFile);
  Exec(SysExe('cmd.exe'), '/c "' + SysExe('sc.exe') + '" query {#SvcName} > "' + OutputFile + '"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := False;
  if not FileExists(OutputFile) then Exit;
  if not LoadStringFromFile(OutputFile, Text) then Exit;
  Result := (Pos('RUNNING', Text) > 0);
end;

{ ── machine configuration ──────────────────────────────────────────────────── }

procedure ConfigureMachine;
var
  ResultCode: Integer;
begin
  { Let the app bind its local API without an elevated launch every time. }
  RunHidden(SysExe('netsh.exe'), 'http add urlacl url=http://+:58743/ user=Everyone', ResultCode);

  { The data folder must stay writable by the app's user (the app's own store repair relies on
    this), while installed program files stay read-only for standard users. }
  ForceDirectories(ExpandConstant(DataFolder));
  RunHidden(SysExe('icacls.exe'),
    '"' + ExpandConstant(DataFolder) + '" /grant "Users:(OI)(CI)MDC" /T /C', ResultCode);
  RunHidden(SysExe('icacls.exe'),
    '"' + ExpandConstant('{app}') + '" /grant:r "Users:(OI)(CI)RX" /T /C', ResultCode);

  { Firewall: the phone talks to the PC on these ports. Remove stale rules first so re-installs do
    not stack duplicates (idempotent). }
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall delete rule name="GuardianLink Local API"', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall delete rule name="GuardianLink Voice Relay"', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall delete rule name="GuardianLink Video Relay"', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall delete rule name="GuardianLink Discovery"', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall add rule name="GuardianLink Local API" dir=in action=allow protocol=TCP localport=58743 profile=private,domain', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall add rule name="GuardianLink Voice Relay" dir=in action=allow protocol=TCP localport=58744 profile=private,domain', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall add rule name="GuardianLink Video Relay" dir=in action=allow protocol=TCP localport=58745 profile=private,domain', ResultCode);
  RunHidden(SysExe('netsh.exe'),
    'advfirewall firewall add rule name="GuardianLink Discovery" dir=in action=allow protocol=UDP localport=5353 profile=private,domain', ResultCode);

  { Machine-wide autostart for the visible app (the service is auto-start on its own). HKLM Run
    applies to every user who logs on, which is the same coverage the old per-profile NTUSER.DAT
    hive-loading gave - without loading hives. }
  RegWriteStringValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run',
    'GuardianLink', '"' + ExpandConstant('{app}\{#AppExe}') + '"');
end;

{ ── setup events ───────────────────────────────────────────────────────────── }

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Attempt: Integer;
begin
  if CurStep = ssInstall then
  begin
    { ssInstall runs BEFORE the new files are copied into the application folder: this is the right
      moment to stand the old watchdog down and delete its self-heal copies, so an upgrade can
      never be silently reverted. }
    AuthorizeExitMarker;
    PurgePreviousInstall;
    RemoveLegacyInstallRoot;
  end
  else if CurStep = ssPostInstall then
  begin
    if not RegisterProtectionService then
    begin
      MsgBox('GuardianLink could not register its protection service.' + LineBreak + LineBreak +
             'The application files were installed, but protection is NOT active. Please re-run ' +
             'this setup, and if it fails again send the setup log from %TEMP%\Setup Log*.txt to ' +
             'GuardianLink support.' + LineBreak + LineBreak +
             'Setup log: ' + ExpandConstant('{log}'), mbError, MB_OK);
    end
    else
    begin
      for Attempt := 1 to 3 do
      begin
        if ServiceRunning then Break;
        Sleep(1500);
        RunAndWait(SysExe('sc.exe'), 'start {#SvcName}');
      end;
      if not ServiceRunning then
        Log('Warning: the protection service is registered but not reporting RUNNING yet; it also ' +
            'starts automatically at boot.');
    end;

    ConfigureMachine;

    { Identity key + signed onboarding marker + cleared exit marker, all in ONE app invocation so
      the (large) self-contained executable is only started once during setup. }
    Code := GuardianLinkHelper('--install-finalize');
    if Code <> 0 then
      MsgBox('GuardianLink could not finish its security setup (step exit code ' + IntToStr(Code) + ').' + LineBreak + LineBreak +
             'Protection may not be fully armed. Re-running setup usually fixes this; the setup log ' +
             'has the details.', mbError, MB_OK);
  end;
end;

{ ── uninstall events ───────────────────────────────────────────────────────── }

function InitializeUninstall(): Boolean;
var
  Code: Integer;
  I: Integer;
begin
  { The Start Menu 'Remove GuardianLink completely' entry passes /COMPLETE=1. Inno's
    CmdLineParamExists is setup-only, so read the raw parameters (available in both modes). }
  CompleteRemoval := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/COMPLETE=1') = 0 then CompleteRemoval := True;

  { ParentLock stays the single authorization mechanism: the parent password is verified inside
    GuardianLink.exe itself (the same bcrypt hash used everywhere else), and the uninstaller only
    proceeds when that check says yes. }
  if FileExists(ExpandConstant('{app}\{#AppExe}')) then
  begin
    Code := GuardianLinkHelper('--request-uninstall');
    if Code <> 0 then
    begin
      MsgBox('GuardianLink was not uninstalled: the parent password was not confirmed.', mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end
  else
    Log('GuardianLink.exe is not present; skipping the parent-password gate.');

  if CompleteRemoval then
  begin
    if MsgBox('Remove GuardianLink completely?' + LineBreak + LineBreak +
              'This deletes the stored activity history, screenshots, browser records, paired ' +
              'phones, schedules, website rules AND the parent password/ParentLock configuration ' +
              'in %ProgramData%\GuardianLink.' + LineBreak + LineBreak +
              'Choose No to keep that data (you can still remove the program itself).',
              mbConfirmation, MB_YESNO) = IDNO then
      CompleteRemoval := False;
  end
  else
  begin
    MsgBox('GuardianLink will be removed from this computer.' + LineBreak + LineBreak +
           'Stored activity history, settings and ParentLock configuration are KEPT, so a later ' +
           'reinstall keeps working with the same parent password and rules.' + LineBreak + LineBreak +
           'To delete that data as well, use "Remove GuardianLink completely" in the Start Menu.',
           mbInformation, MB_OK);
  end;

  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;

  { 1. Stand the watchdog down FIRST (signed marker), then stop the app and the service, so no
       self-heal can restore files while the uninstaller removes them. }
  AuthorizeExitMarker;
  KillProcess('{#AppExe}');
  KillProcess('{#GuardExe}');

  RemoveServiceCompletely('{#SvcName}');
  RemoveLegacyServices;

  RunHidden(SysExe('schtasks.exe'), '/Delete /TN "WinProtectCoreWatchdog" /F', ResultCode);
  RunHidden(SysExe('schtasks.exe'), '/Delete /TN "GuardianLinkStartup" /F', ResultCode);

  RegDeleteValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLink');
  RegDeleteValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run', 'WinProtectCore');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLink');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'WinProtectCore');

  { 2. Hidden self-heal copies: always removed, they are only ever a copy of the program. }
  DelTree(ExpandConstant(BackupOne), True, True, True);
  DelTree(ExpandConstant(BackupTwo), True, True, True);

  { 3. Take the GuardianLink-managed region out of the hosts file so no machine-wide block is left
       behind. Uses the app's own verified implementation. }
  if GuardianLinkHelper('--strip-hosts') <> 0 then
    Log('Warning: the hosts file still contains GuardianLink entries; check ' +
        ExpandConstant('{sys}\drivers\etc\hosts'));

  { 4. Network surface. }
  RunHidden(SysExe('netsh.exe'), 'http delete urlacl url=http://+:58743/', ResultCode);
  RunHidden(SysExe('netsh.exe'), 'advfirewall firewall delete rule name="GuardianLink Local API"', ResultCode);
  RunHidden(SysExe('netsh.exe'), 'advfirewall firewall delete rule name="GuardianLink Voice Relay"', ResultCode);
  RunHidden(SysExe('netsh.exe'), 'advfirewall firewall delete rule name="GuardianLink Video Relay"', ResultCode);
  RunHidden(SysExe('netsh.exe'), 'advfirewall firewall delete rule name="GuardianLink Discovery"', ResultCode);

  { 5. Parent data: only on an explicit complete removal. }
  if CompleteRemoval then
  begin
    DelTree(ExpandConstant(DataFolder), True, True, True);
    RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE, GuardKey);
    Log('Complete removal: parent data and machine identity key deleted.');
  end
  else
    Log('Parent data preserved at ' + ExpandConstant(DataFolder));

  { 6. Make sure this install leaves no Programs & Features ghost behind (older script-based
       installs wrote their own uninstall entry under a different key). }
  RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink');
  RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE,
    'Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink');
  RegDeleteValue(HKEY_LOCAL_MACHINE, 'Software\Microsoft\Windows\CurrentVersion\Run', 'GuardianLinkService');
end;
