#requires -Version 7.4
# Read-only, bounded monitoring of the current user's development instance.
[CmdletBinding()]
param([ValidateRange(10,600)][int]$TimeoutSeconds=240,[ValidateRange(1,30)][int]$CompletedSwitches=3)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
try{$pipeName='Airhand.WinUI.Source.'+$identity.User.Value.Replace('-','_')}finally{$identity.Dispose()}
$root=[IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Airhand/WinUI-Dev/diagnostics'))
function Get-SwitchLogStatus {
 $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',$pipeName,[IO.Pipes.PipeDirection]::InOut,[IO.Pipes.PipeOptions]::Asynchronous)
 try{
  $pipe.Connect(250);$request=[Text.Encoding]::UTF8.GetBytes("diagnostics`n");$pipe.Write($request,0,$request.Length);$pipe.Flush()
  $buffer=[byte[]]::new(8192);$cancel=[Threading.CancellationTokenSource]::new(1000)
  try{$length=$pipe.ReadAsync($buffer,0,$buffer.Length,$cancel.Token).GetAwaiter().GetResult()}finally{$cancel.Dispose()}
  $reply=[Text.Encoding]::UTF8.GetString($buffer,0,$length)|ConvertFrom-Json
  if($reply.PSObject.Properties['ready']-and$reply.ready-and$reply.path){return $reply}
 }catch [TimeoutException]{}catch [IO.IOException]{}catch [OperationCanceledException]{}
 finally{$pipe.Dispose()}
 return $null
}
$watch=[Diagnostics.Stopwatch]::StartNew();$reader=$null;$completed=0;$selected=$null;$nextStatusCheck=0
Write-Host '等待带切屏日志的源码客户端；不会启动、关闭或操作任何窗口。'
try{
 while($watch.Elapsed.TotalSeconds-lt$TimeoutSeconds){
  if(!$reader){
   $status=Get-SwitchLogStatus
   if(!$status){Start-Sleep -Milliseconds 500;continue}
   $selected=[IO.Path]::GetFullPath([string]$status.path)
   if(![string]::Equals([IO.Path]::GetDirectoryName($selected),$root,[StringComparison]::OrdinalIgnoreCase)-or[IO.Path]::GetFileName($selected)-notlike'display-switch-*.jsonl'){throw 'The instance returned a log outside its diagnostic directory'}
   try {
    $stream=[IO.FileStream]::new($selected,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite-bor[IO.FileShare]::Delete))
   } catch [IO.FileNotFoundException] {
    Start-Sleep -Milliseconds 100
    continue
   }
   $reader=[IO.StreamReader]::new($stream,[Text.Encoding]::UTF8)
   Write-Host ('监控已就绪：'+$selected)
  }
  $line=$reader.ReadLine()
  if($null-eq$line){
   if($watch.ElapsedMilliseconds-ge$nextStatusCheck){
    $nextStatusCheck=$watch.ElapsedMilliseconds+500
    $status=Get-SwitchLogStatus
    if($status-and-not[string]::Equals([string]$status.path,$selected,[StringComparison]::OrdinalIgnoreCase)){
     $reader.Dispose()
     $reader=$null
     continue
    }
   }
   Start-Sleep -Milliseconds 100
   continue
  }
  Write-Output $line
  $entry=$line|ConvertFrom-Json
  if($entry.phase-eq'first-present-observed'){
   $completed++
   if($entry.context-and$entry.context.PSObject.Properties['reusedFrame']-and$entry.context.reusedFrame){Write-Host ('切屏 #{0}：复用已就绪预热画面，本地提升观察 {1}ms；画质恢复另看 quality-keyframe-queued。' -f $entry.switchId,$entry.firstPresentObservedMs)}
   else{
    $keyWait=if($entry.firstKeyframeMs-ge0){[string]($entry.firstKeyframeMs-$entry.uiConfirmedMs)}else{'数据已在本地/未单独记录'}
    $presentWait=if($entry.firstKeyframeMs-ge0-and$entry.firstPresentObservedMs-ge$entry.firstKeyframeMs){[string]($entry.firstPresentObservedMs-$entry.firstKeyframeMs)}else{'—'}
    Write-Host ('切屏 #{0}：通知 {1}ms；UI排队 {2}ms；确认后等关键帧 {3}；关键帧入队后到呈现观察 {4}；总计 {5}ms' -f $entry.switchId,$entry.metadataMs,($entry.uiConfirmedMs-$entry.metadataMs),$keyWait,$presentWait,$entry.firstPresentObservedMs)
   }
   if($completed-ge$CompletedSwitches){break}
  }
  if($entry.phase-eq'logging-stopped'){Write-Host '该客户端已停止写日志。';break}
 }
}finally{if($reader){$reader.Dispose()}}
Write-Host ('本次已捕获完整切屏：'+$completed+'；原始记录保留在客户端日志目录。')
if($completed-eq0){exit 2}
