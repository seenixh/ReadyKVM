; Ready KVM installer (Inno Setup 6).
; Build with installer\build-installer.ps1: it publishes the app and passes AppVersion and SourceDir in.
;   ISCC.exe /DAppVersion=0.2.1 /DSourceDir=C:\path\to\publish ReadyKVM.iss
;
; Download and install in Ready KVM (0.9.0 and later) runs this Setup with /SILENT /UPDATE=click /UPDATEPID=<pid>: after
; Windows' administrator prompt it asks Ready KVM to close, updates it and opens it again for the user who clicked, also
; when the update didn't go in (UpdateFromApp.iss). Versions before 0.9.0 pass /CLOSEAPPLICATIONS /relaunch=yes and get
; Ready KVM back as before.
;
; A test build (/DTestDir=<folder>) changes nothing on the PC but the files in <folder>\app: no administrator rights, no
; firewall rule, input helper, shortcuts or start at sign-in, no uninstaller, and the installed Ready KVM is left alone.
; /DTestFail makes it stop before installing, as a failed update would; /DTestQuit makes it quit before it starts.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "publish"
#endif

#define AppName "Ready KVM"
#define AppExe "ReadyKVM.exe"
; The app itself reads and writes this Run value for its "Start with Windows" setting, so they stay in sync.
#define RunValue "Ready KVM"
#define FirewallRule "Ready KVM"

[Setup]
; Never change AppId: it is how upgrades and the uninstaller find an existing installation.
#ifndef TestDir
AppId={{E1291AFD-51B4-4A23-9253-CD56A0DB669F}
#else
; A test build's own, so it never touches the installed Ready KVM
AppId={{5C0E7B2A-9D41-4F36-8A1E-3B7F64D2C815}
#endif
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
#ifdef TestDir
DefaultDirName={#TestDir}\app
Uninstallable=no
#else
DefaultDirName={autopf}\{#AppName}
#endif
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\ReadyKvm.App\Assets\readykvm.ico
WizardStyle=modern
#ifdef TestDir
Compression=lzma2/fast
OutputDir={#TestDir}\setup
#else
Compression=lzma2/ultra64
OutputDir=Output
#endif
SolidCompression=yes
OutputBaseFilename=ReadyKVM-Setup-{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Administrator rights are needed for Program Files and the Windows Firewall rule.
#ifdef TestDir
PrivilegesRequired=lowest
#else
PrivilegesRequired=admin
#endif
; Close a running Ready KVM so its files can be replaced during an upgrade.
CloseApplications=force
RestartApplications=no
; The start-with-Windows entry is per user, written for the account that runs the installer.
UsedUserAreasWarning=no
SetupLogging=yes

#ifndef TestDir
[Tasks]
Name: "firewall"; Description: "Allow Ready KVM through Windows Firewall"; GroupDescription: "Network:"
; Before 0.10.3 this allowed it on public networks at all, from anywhere. Now "firewall" does, for the local network, so
; this is only shown (and kept) where it was chosen then: PCs there may be connecting from outside the local network.
Name: "firewall\public"; Description: "On networks Windows calls public, also from outside the local network"; GroupDescription: "Network:"; Flags: unchecked; Check: AllowedOnPublicBefore
Name: "startup"; Description: "Start Ready KVM when I sign in to Windows"; GroupDescription: "Startup:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

#endif

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifndef TestDir
[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#RunValue}"; ValueData: """{app}\{#AppExe}"" --minimized"; Tasks: startup
; Remove the entry on uninstall even if it was turned on later from inside the app.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#RunValue}"; Flags: uninsdeletevalue

[Run]
; Replace any earlier rules (from a previous install) so upgrades don't pile up duplicates: this deletes all with the name.
; Windows calls most new networks public, homes too, so both types are allowed; public ones only from the local network.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden waituntilterminated; StatusMsg: "Configuring Windows Firewall..."; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#FirewallRule}"" description=""Lets your other PCs connect to Ready KVM (keyboard and mouse sharing)."" dir=in action=allow program=""{app}\{#AppExe}"" enable=yes profile=private"; Flags: runhidden waituntilterminated; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#FirewallRule}"" description=""Lets your other PCs connect to Ready KVM (keyboard and mouse sharing)."" dir=in action=allow program=""{app}\{#AppExe}"" enable=yes profile=public remoteip=localsubnet"; Flags: runhidden waituntilterminated; Tasks: firewall and not firewall\public
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#FirewallRule}"" description=""Lets your other PCs connect to Ready KVM (keyboard and mouse sharing)."" dir=in action=allow program=""{app}\{#AppExe}"" enable=yes profile=public"; Flags: runhidden waituntilterminated; Tasks: firewall\public
; Input helper (a service, for the lock screen, UAC prompts and admin windows): on unless it was turned off in Ready KVM's settings, which an update keeps.
Filename: "{app}\{#AppExe}"; Parameters: "--install-service"; Flags: runhidden waituntilterminated; StatusMsg: "Setting up the input helper..."; Check: InstallLockScreenHelper
; Start the app as the signed-in user (not elevated like the installer).
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser
#else
[Run]
#endif
; Ready KVM before 0.9.0 runs this quietly with /relaunch=yes for an update: start it again, since it was closed for the
; update. (0.9.0 and later pass /UPDATE=click instead and are opened again by DeinitializeSetup.)
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Check: RelaunchAfterUpdate

#ifndef TestDir
[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall-service"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden waituntilterminated; RunOnceId: "StopReadyKVM"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveFirewallRule"
#endif

[Code]
#include "UpdateFromApp.iss"

var
  LockScreenHelperOff: Boolean;

function InitializeSetup: Boolean;
begin
#ifdef TestQuit
  Log('This test installer quits before it starts (/DTestQuit).');
  Result := False;
  exit;
#endif
#ifdef TestDir
  LockScreenHelperOff := True;
#else
  // Already installed (the uninstall key is AppId's) but without the input helper: it was turned off in
  // Ready KVM's settings, or left out by an older installer that asked. Keep it that way.
  LockScreenHelperOff :=
    RegKeyExists(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{E1291AFD-51B4-4A23-9253-CD56A0DB669F}_is1') and
    not RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\ReadyKVM');
#endif
  Result := True;
end;

#ifndef TestDir
// The last install was told to allow Ready KVM on public networks, when that was a choice of its own.
function AllowedOnPublicBefore: Boolean;
var
  Tasks: String;
begin
  Result :=
    RegQueryStringValue(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{E1291AFD-51B4-4A23-9253-CD56A0DB669F}_is1', 'Inno Setup: Selected Tasks', Tasks) and
    (Pos('firewall\public', Lowercase(Tasks)) > 0);
end;
#endif

function InstallLockScreenHelper: Boolean;
begin
  Result := not LockScreenHelperOff;
end;

// Ready KVM's updater before 0.9.0 asks for this (QuietInstall in ReadyKvm.Core).
function RelaunchAfterUpdate: Boolean;
begin
  Result := WizardSilent and (CompareText(ExpandConstant('{param:relaunch|no}'), 'yes') = 0) and not UpdatingFromApp;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  // Download and install: Ready KVM closes now (Setup has its administrator rights), and opens again at the end.
  CloseUpdatingApp;
#ifdef TestFail
  Result := 'This test installer stops here (/DTestFail).';
  exit;
#endif
#ifndef TestDir
  // The input helper service runs ReadyKVM.exe, and so does the helper it starts. Stopping the service stops both, so
  // stop it before the files are replaced during an upgrade. ("net stop" waits until it has stopped; if the service
  // isn't installed this simply fails, which is fine.)
  Exec(ExpandConstant('{sys}\net.exe'), 'stop ReadyKVM', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
#endif
end;

// After Download and install: open Ready KVM again for the user who clicked, updated or not (it says how it went).
procedure DeinitializeSetup;
var
  Exe: String;
begin
  if not UpdatingFromApp then exit;
  try
    Exe := ExpandConstant('{app}\{#AppExe}');
  except
#ifdef TestDir
    Exe := '{#TestDir}\app\{#AppExe}';
#else
    Exe := ExpandConstant('{autopf}\{#AppName}\{#AppExe}');
#endif
  end;
  StartAppAfterUpdate(Exe);
end;
