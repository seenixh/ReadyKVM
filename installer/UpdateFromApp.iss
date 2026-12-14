{ Included in the [Code] of ReadyKVM.iss.

  Download and install in Ready KVM (0.9.0 and later) downloads and verifies the installer, then runs it with
    /SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /LOG="..." /UPDATE=click /UPDATEPID=<the app's process ID>
  Ready KVM keeps running until Setup has its administrator rights: Setup then asks it to close (it sets the event
  Local\ReadyKVM.UpdateClose.<pid>, which the app waits on) and gives it up to a minute before it changes anything. At
  the end Setup opens Ready KVM again with --after-update, for the user who clicked, also when the update didn't go in,
  and Ready KVM says once how it went.

  Versions before 0.9.0 run Setup with /SILENT ... /CLOSEAPPLICATIONS /relaunch=yes, which still works as before. }

const
  SYNCHRONIZE = $00100000;
  EVENT_MODIFY_STATE = $0002;

var
  AppClosedForUpdate: Boolean;

function OpenProcess(Access: DWORD; Inherit: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function OpenEvent(Access: DWORD; Inherit: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

{ Started by Ready KVM's Download and install. }
function UpdatingFromApp: Boolean;
begin
  Result := CompareText(Trim(ExpandConstant('{param:UPDATE|}')), 'click') = 0;
end;

{ Asks the Ready KVM that started this update to close, and waits for it (up to a minute). Whatever is still running
  after that is closed the way it always was (CloseApplications). }
procedure CloseUpdatingApp;
var
  Pid: Integer;
  AppHandle, EventHandle: THandle;
begin
  if not UpdatingFromApp then exit;
  Pid := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  if Pid <= 0 then exit;
  AppHandle := OpenProcess(SYNCHRONIZE, False, Pid);
  EventHandle := OpenEvent(EVENT_MODIFY_STATE, False, 'Local\ReadyKVM.UpdateClose.' + IntToStr(Pid));
  if EventHandle <> 0 then
  begin
    SetEvent(EventHandle);
    CloseHandle(EventHandle);
    Log('Asked Ready KVM (process ' + IntToStr(Pid) + ') to close for the update.');
  end
  else
    Log('Ready KVM (process ' + IntToStr(Pid) + ') was not waiting to be asked to close.');
  if AppHandle <> 0 then
  begin
    if WaitForSingleObject(AppHandle, 60000) = 0 then
      Log('Ready KVM has closed for the update.')
    else
      Log('Ready KVM did not close within a minute.');
    CloseHandle(AppHandle);
  end;
  { Closed now (or gone already): it's opened again at the end, whether or not the update goes in. }
  AppClosedForUpdate := True;
end;

{ Opens Ready KVM again after an update it started (installed or not), for the user who clicked: not elevated, like
  Ready KVM itself. }
procedure StartAppAfterUpdate(Exe: String);
var
  Code: Integer;
begin
  if not AppClosedForUpdate then exit;
  if not FileExists(Exe) then
  begin
    Log('Not opening Ready KVM again: ' + Exe + ' is not there.');
    exit;
  end;
  Log('Opening Ready KVM again: ' + Exe + ' --after-update');
  ExecAsOriginalUser(Exe, '--after-update', '', SW_SHOWNORMAL, ewNoWait, Code);
end;
