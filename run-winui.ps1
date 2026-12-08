#requires -Version 7.4
[CmdletBinding()]
param(
 [string]$Config,
 [string]$Server=$env:AIRHAND_SERVER,[string]$ServerFingerprint=$env:AIRHAND_SERVER_FP,
 [ValidateSet('Debug','Release')][string]$Configuration='Release',
 [switch]$NoBuild,[switch]$BuildOnly,[switch]$CheckOnly,[switch]$PrepareProfileOnly,[switch]$ValidateModels,[switch]$ResumeAssets,[switch]$ResumeCore,[switch]$StageOnly,[switch]$StageCore,[switch]$StageNative
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo=$PSScriptRoot
. (Join-Path $repo 'client-windows/DevelopmentProfile.ps1')
. (Join-Path $repo 'client-windows/RelaySettings.ps1')
. (Join-Path $repo 'client-windows/StageBuild.ps1')
$relay=Resolve-AirhandRelayDefaults -SettingsPath (Join-Path $repo '../.airhand-build/windows-build-settings.json') -Server $Server -ServerFingerprint $ServerFingerprint
$output=[IO.Path]::GetFullPath((Join-Path $repo "../.airhand-build/winui3/app-$Configuration"))
$executable=Join-Path $output 'Airhand.WinUI.exe'
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
try{
 $sid=$identity.User.Value.Replace('-','_')
 $currentElevated=([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}finally{$identity.Dispose()}
$pipeName='Airhand.WinUI.Source.'+$sid
$launchLock=[Threading.Mutex]::new($false,('Local\Airhand.WinUI.SourceLaunch.'+$sid))
if(!$launchLock.WaitOne(0)){$launchLock.Dispose();throw '另一个源码启动/构建请求正在进行，请等待其完成。'}
function Source-Fingerprint {
 $files=[Collections.Generic.List[string]]::new()
 $files.Add((Join-Path $repo 'assets/icon.svg'))
 $files.Add((Join-Path $repo 'client-windows/GenerateIcons.ps1'))
 [xml]$iconProject=Get-Content -LiteralPath (Join-Path $repo 'client-windows/Airhand.WinUI/Airhand.WinUI.csproj') -Raw
 foreach($name in $iconProject.SelectSingleNode('/Project/ItemGroup/AirhandIcon').GetAttribute('Include').Split(';')){
  $files.Add((Join-Path $repo "assets/icons/svgs/$name.svg"))
 }
 foreach($folder in @('client-windows/Airhand.WinUI','client-windows/native','client-windows/core','client-windows/terminal','client/src-tauri/src')){
  Get-ChildItem -LiteralPath (Join-Path $repo $folder) -Recurse -File|Where-Object {$_.FullName-notmatch '[\\/](bin|obj|target)[\\/]' -and $_.Extension-in@('.cs','.xaml','.csproj','.json','.rs','.cpp','.h','.toml','.lock','.ts','.mjs','.html','.css','.manifest')}|ForEach-Object {$files.Add($_.FullName)}
 }
 foreach($file in @('client-windows/build.ps1','client-windows/RelaySettings.ps1','client-windows/StageBuild.ps1','client-windows/BuildTools.ps1','client-windows/.cargo/config.toml','client/src-tauri/build.rs','client/src-tauri/cmake/msvc-static-crt.cmake','client-windows/global.json','client/src-tauri/Cargo.toml','client/src-tauri/Cargo.lock','client/src/lib/term-text.ts')){$files.Add((Join-Path $repo $file))}
 $builder=[Text.StringBuilder]::new()
 foreach($file in ($files|Sort-Object -Unique)){[void]$builder.Append([IO.Path]::GetRelativePath($repo,$file).Replace('\','/')).Append('=').Append((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash).Append("`n")}
 [void]$builder.Append('relayDefaults=').Append($relay.Hash).Append("`n")
 return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($builder.ToString())))
}
function Instance-Request([string]$Command){
 $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',$pipeName,[IO.Pipes.PipeDirection]::InOut,[IO.Pipes.PipeOptions]::Asynchronous)
 try{$pipe.Connect(800);$bytes=[Text.Encoding]::UTF8.GetBytes($Command+"`n");$pipe.Write($bytes,0,$bytes.Length);$pipe.Flush();$buffer=[byte[]]::new(4096);$cancel=[Threading.CancellationTokenSource]::new(2000);try{$count=$pipe.ReadAsync($buffer,$cancel.Token).AsTask().GetAwaiter().GetResult()}finally{$cancel.Dispose()};return ([Text.Encoding]::UTF8.GetString($buffer,0,$count)|ConvertFrom-Json)}finally{$pipe.Dispose()}
}
try{
 $fingerprint=Source-Fingerprint
 if(($StageCore-or$StageNative)-and!$StageOnly){throw '-StageCore/-StageNative require -StageOnly; they never replace a running client.'}
 if($StageOnly){New-AirhandStagedBuild -Repo $repo -Configuration $Configuration -BaseOutput $output -Relay $relay -Fingerprint {Source-Fingerprint} -RebuildCore:$StageCore -RebuildNative:$StageNative;return}
 $staged=Find-AirhandStagedBuild -Repo $repo -Configuration $Configuration -Fingerprint $fingerprint -RelayHash $relay.Hash
 if($staged){$output=$staged;$executable=Join-Path $output 'Airhand.WinUI.exe';$NoBuild=$true}
 $running=@(Get-CimInstance Win32_Process|Where-Object {$_.Name-in@('Airhand.WinUI.exe','airhand.exe')})
 if($running.Count){
  $status=$null;try{$status=Instance-Request 'status'}catch{}
  if($status-and$status.protocol-eq1-and$status.mode-eq'source'-and[string]::Equals($status.executable,$executable,[StringComparison]::OrdinalIgnoreCase)-and$status.sourceFingerprint-eq$fingerprint-and$status.assemblyHash-eq(Get-FileHash -LiteralPath (Join-Path $output 'Airhand.WinUI.dll') -Algorithm SHA256).Hash){
   $existingElevated=[bool]($status.PSObject.Properties['elevated'] -and $status.elevated)
   if($currentElevated-and!$existingElevated){
    throw '检测到后台已有非管理员权限的源码测试实例在运行；不会静默复用旧进程。请先在右下角托盘菜单退出当前 Airhand，再以管理员身份启动。'
   }
   if(!$CheckOnly-and!$BuildOnly){$reply=Instance-Request 'open';if(!$reply.queued){throw '源码实例没有接受打开控制台请求。'}}
   Write-Host '已复用兼容的源码测试实例，未启动第二份程序。';return
  }
  throw '检测到已有客户端或不同版本实例；不会结束它。请在该客户端中手动退出后重试。'
 }
 $service=Get-CimInstance Win32_Service -Filter "Name='Airhand'" -ErrorAction Stop
 if($service-and$service.State-ne'Stopped'){throw "原 Airhand 服务状态为 $($service.State)。源码脚本不会停止或重启它，请先手动处理。"}
 if(!$Config){
  $entry=Get-ItemProperty -LiteralPath 'HKCU:\Software\Airhand' -Name UserInstall -ErrorAction SilentlyContinue
  $image=if($service){$service.PathName}elseif($entry){$entry.UserInstall}else{$null}
  if($image){$binary=if($image.StartsWith('"')){$image.Split('"')[1]}else{($image-split' --',2)[0]};$candidate=Join-Path (Split-Path $binary -Parent) 'config.toml';if(Test-Path -LiteralPath $candidate){$Config=$candidate}}
 }
 $Config=Resolve-AirhandDevelopmentProfile -SourceConfig $Config -Prepare:(!$CheckOnly)
 if($PrepareProfileOnly){Write-Host ('私有配置就绪：'+$Config);return}
 Write-Host ('配置：'+$(if($Config){$Config}else{'未自动找到；控制台将显示原配置选择入口'}))
 Write-Host ('输出：'+$output)
 Write-Host ('中继默认配置来源：'+$relay.Origin+'；固定证书='+[bool]$relay.Fingerprint)
 Write-Host '源码模式：不安装、不注册、不启动/停止旧服务，不更改启动项或安装驱动。'
 if($CheckOnly){Write-Host '启动前检查通过；未构建、未启动GUI。';return}
 if(!$NoBuild){
  & (Join-Path $repo 'client-windows/build.ps1') -Configuration $Configuration -Core -InputModelsOnly:$ValidateModels -ResumeAssets:$ResumeAssets -ResumeCore:$ResumeCore -Server $relay.Server -ServerFingerprint $relay.Fingerprint
  if($LASTEXITCODE-ne0){throw '源码构建失败，请查看上方第一条错误和构建日志目录。'}
  $fingerprint=Source-Fingerprint
  @{sourceFingerprint=$fingerprint;relayDefaultsHash=$relay.Hash;createdUtc=[DateTime]::UtcNow.ToString('o')}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $output 'source-build.json') -Encoding utf8
 }else{
  $manifest=Join-Path $output 'source-build.json';if(!(Test-Path -LiteralPath $manifest)-or(Get-Content -Raw -LiteralPath $manifest|ConvertFrom-Json).sourceFingerprint-ne$fingerprint){throw '已有输出与当前源码不一致；请去掉 -NoBuild 重新构建。'}
 }
 if(!(Test-Path -LiteralPath $executable)){throw '没有找到可运行输出。'}
 if($BuildOnly){Write-Host '构建完成；未启动GUI。';return}
 $arguments=@('--development','--console');if($Config){$arguments+=@('--config',('"'+$Config+'"'))}
 $process=Start-Process -FilePath $executable -WorkingDirectory $output -ArgumentList $arguments -PassThru
 if($process.WaitForExit(1000)){throw ("源码实例提前退出，exit="+$process.ExitCode+"；请检查上方配置/版本信息。")}
 Write-Host "源码客户端已启动，PID=$($process.Id)。关闭控制台与托盘退出仍分别处理。"
}finally{$launchLock.ReleaseMutex();$launchLock.Dispose()}
