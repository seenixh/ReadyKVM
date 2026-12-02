; Ready KVM installer (Inno Setup 6).
; Build with installer\build-installer.ps1: it publishes the app and passes AppVersion and SourceDir in.
;   ISCC.exe /DAppVersion=0.2.1 /DSourceDir=C:\path\to\publish ReadyKVM.iss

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
AppId={{E1291AFD-51B4-4A23-9253-CD56A0DB669F}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\ReadyKvm.App\Assets\readykvm.ico
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=Output
OutputBaseFilename=ReadyKVM-Setup-{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Administrator rights are needed for Program Files and the Windows Firewall rule.
PrivilegesRequired=admin
; Close a running Ready KVM so its files can be replaced during an upgrade.
CloseApplications=force
RestartApplications=no
; The start-with-Windows entry is per user, written for the account that runs the installer.
UsedUserAreasWarning=no

[Tasks]
Name: "firewall"; Description: "Allow Ready KVM through Windows Firewall on private networks"; GroupDescription: "Network:"
Name: "firewall\public"; Description: "Also allow it on public networks (only if Windows treats your home network as public)"; GroupDescription: "Network:"; Flags: unchecked
Name: "lockscreen"; Description: "Let my other PCs use this PC's lock screen while it's locked (installs a small Windows service)"; GroupDescription: "Lock screen:"
Name: "startup"; Description: "Start Ready KVM when I sign in to Windows"; GroupDescription: "Startup:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#RunValue}"; ValueData: """{app}\{#AppExe}"" --minimized"; Tasks: startup
; Remove the entry on uninstall even if it was turned on later from inside the app.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#RunValue}"; Flags: uninsdeletevalue

[Run]
; Replace any earlier rule (from a previous install) so upgrades don't pile up duplicates.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden waituntilterminated; StatusMsg: "Configuring Windows Firewall..."; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#FirewallRule}"" description=""Lets your other PCs connect to Ready KVM (keyboard and mouse sharing)."" dir=in action=allow program=""{app}\{#AppExe}"" enable=yes profile=private"; Flags: runhidden waituntilterminated; Tasks: firewall and not firewall\public
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#FirewallRule}"" description=""Lets your other PCs connect to Ready KVM (keyboard and mouse sharing)."" dir=in action=allow program=""{app}\{#AppExe}"" enable=yes profile=private,public"; Flags: runhidden waituntilterminated; Tasks: firewall\public
; Lock-screen service: register (or update) it, or remove it if the option was turned off.
Filename: "{app}\{#AppExe}"; Parameters: "--install-service"; Flags: runhidden waituntilterminated; StatusMsg: "Setting up lock screen control..."; Tasks: lockscreen
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall-service"; Flags: runhidden waituntilterminated; Tasks: not lockscreen
; Start the app as the signed-in user (not elevated like the installer).
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall-service"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden waituntilterminated; RunOnceId: "StopReadyKVM"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveFirewallRule"

[Code]
// The lock-screen service runs ReadyKVM.exe, so stop it before the files are replaced during an upgrade.
// ("net stop" waits until it has stopped; if the service isn't installed this simply fails, which is fine.)
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\net.exe'), 'stop ReadyKVM', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := '';
end;
