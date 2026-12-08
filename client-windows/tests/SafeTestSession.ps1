# Shared safeguards for self-running desktop validation. No input injection.
Set-StrictMode -Version Latest
if(-not('AirhandTestDesktop' -as [type])){Add-Type @'
using System;using System.Runtime.InteropServices;
public static class AirhandTestDesktop {
 [StructLayout(LayoutKind.Sequential)] public struct LastInput { public uint size,tick; }
 [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput value);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
 public static uint InputTick(){var value=new LastInput{size=(uint)Marshal.SizeOf<LastInput>()};if(!GetLastInputInfo(ref value))throw new InvalidOperationException("Cannot inspect desktop activity");return value.tick;}
 public static uint IdleMilliseconds()=>unchecked((uint)Environment.TickCount-InputTick());
}
'@}
function Enter-AirhandTestSession([string]$Scenario,[int]$IdleSeconds=15,[switch]$Offscreen){
 $mutex=[Threading.Mutex]::new($false,'Local\Airhand.WinUI.AutomatedValidation')
 if(!$mutex.WaitOne(0)){$mutex.Dispose();throw 'Another Airhand validation session is running.'}
 try{
  if([AirhandTestDesktop]::IdleMilliseconds()-lt$IdleSeconds*1000){throw 'Validation paused: desktop is in use. No test window was opened.'}
  if($Offscreen-and$Scenario-notin@('session-header','console-navigation','surface-handoff')){throw 'Offscreen validation is restricted to the declared core-free UI fixtures.'}
  if(!$Offscreen-and(Get-Process -Name 'Airhand.WinUI' -ErrorAction SilentlyContinue)){throw 'A WinUI client is already running. Validation will not close or replace it.'}
  $saved=@{};foreach($name in @('AIRHAND_TEST_SESSION','AIRHAND_TEST_INPUT_POLICY','AIRHAND_TEST_INPUT_TICK','AIRHAND_TEST_DEADLINE')){$saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
  $session=[pscustomobject]@{Mutex=$mutex;Token=[Guid]::NewGuid().ToString('N');Scenario=$Scenario;InputTick=[AirhandTestDesktop]::InputTick();Foreground=[AirhandTestDesktop]::GetForegroundWindow();Owned=[Collections.Generic.List[object]]::new();Saved=$saved}
  $env:AIRHAND_TEST_SESSION=$session.Token;$env:AIRHAND_TEST_INPUT_POLICY='disabled';$env:AIRHAND_TEST_INPUT_TICK=$session.InputTick.ToString();$env:AIRHAND_TEST_DEADLINE=[DateTime]::UtcNow.AddMinutes(2).ToString('o')
  return $session
 }catch{$mutex.ReleaseMutex();$mutex.Dispose();throw}
}
function Assert-AirhandTestIdle($Session){
 if([AirhandTestDesktop]::InputTick()-ne$Session.InputTick){throw 'Validation stopped: user activity detected.'}
}
function Register-AirhandTestProcess($Session,[Diagnostics.Process]$Process,[string]$Executable,[string]$Marker,[string]$Evidence=""){
 $Session.Owned.Add([pscustomobject]@{Process=$Process;Path=[IO.Path]::GetFullPath($Executable);Marker=$Marker;Evidence=$Evidence;Started=$Process.StartTime.ToUniversalTime()})
}
function Test-AirhandProcessOwnership($Session,$Owned){
 if($Owned.Process.HasExited){return $false}
 $actual=Get-CimInstance Win32_Process -Filter ("ProcessId="+$Owned.Process.Id) -ErrorAction Stop
 return $actual-and[string]::Equals($actual.ExecutablePath,$Owned.Path,[StringComparison]::OrdinalIgnoreCase)-and$actual.CommandLine.Contains($Session.Token)-and$actual.CommandLine.Contains($Owned.Marker)-and([Math]::Abs(($actual.CreationDate.ToUniversalTime()-$Owned.Started).TotalSeconds)-lt2)
}
function Stop-AirhandTestProcess($Session,$Owned){
 if(Test-AirhandProcessOwnership $Session $Owned){$Owned.Process.Kill();[void]$Owned.Process.WaitForExit(5000)}
 elseif(!$Owned.Process.HasExited){Write-Warning 'Ownership check failed; left the process untouched.'}
}
function Wait-AirhandTestProcess($Session,$Owned,[int]$TimeoutSeconds=20){
 $until=[DateTime]::UtcNow.AddSeconds($TimeoutSeconds);$seenOwned=$false
 while(!$Owned.Process.HasExited){
  Assert-AirhandTestIdle $Session
  $foreground=[AirhandTestDesktop]::GetForegroundWindow();[uint32]$owner=0;[void][AirhandTestDesktop]::GetWindowThreadProcessId($foreground,[ref]$owner)
  if($owner-eq$Owned.Process.Id){$seenOwned=$true}
  elseif($seenOwned-and$foreground-ne[IntPtr]::Zero){
   $completed=$false
   if($Owned.Evidence-and(Test-Path -LiteralPath $Owned.Evidence)){try{$completed=(Get-Content -Raw -LiteralPath $Owned.Evidence|ConvertFrom-Json).exitCode-eq0}catch{}}
   if(!$completed-or$foreground-ne$Session.Foreground){throw 'Validation stopped: foreground ownership changed unexpectedly.'}
  }
  if([DateTime]::UtcNow-ge$until){throw 'Owned validation process timed out.'}
  Start-Sleep -Milliseconds 100
 }
}
function Exit-AirhandTestSession($Session){
 if(!$Session){return}
 try{
  # Restore focus only if no user input occurred and the foreground is still
  # one of our exact owned processes. Cursor was never moved by this runner.
  $foreground=[AirhandTestDesktop]::GetForegroundWindow();[uint32]$owner=0;[void][AirhandTestDesktop]::GetWindowThreadProcessId($foreground,[ref]$owner)
  $restore=([AirhandTestDesktop]::InputTick()-eq$Session.InputTick)-and(@($Session.Owned|Where-Object {$_.Process.Id-eq$owner}).Count-gt0)
  foreach($owned in $Session.Owned){Stop-AirhandTestProcess $Session $owned}
  if($restore-and$Session.Foreground-ne[IntPtr]::Zero){[void][AirhandTestDesktop]::SetForegroundWindow($Session.Foreground)}
 }finally{
  foreach($name in $Session.Saved.Keys){[Environment]::SetEnvironmentVariable($name,$Session.Saved[$name],'Process')}
  $Session.Mutex.ReleaseMutex();$Session.Mutex.Dispose()
 }
}
