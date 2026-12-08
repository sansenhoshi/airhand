Set-StrictMode -Version Latest
function Resolve-AirhandDevelopmentProfile([string]$SourceConfig,[switch]$Prepare){
 $root=[IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Airhand/WinUI-Dev'))
 $target=Join-Path $root 'config.toml';$metadata=Join-Path $root 'profile.json'
 foreach($path in @((Split-Path $root -Parent),$root,$target,$metadata)){
  if((Test-Path -LiteralPath $path)-and((Get-Item -LiteralPath $path).Attributes-band[IO.FileAttributes]::ReparsePoint)){throw '开发配置目录不能是符号链接或重解析点。'}
 }
 if(Test-Path -LiteralPath $target){
  if(!(Test-Path -LiteralPath $metadata)){throw '测试配置缺少来源记录；不会覆盖现有文件。'}
  $origin=Get-Content -Raw -LiteralPath $metadata|ConvertFrom-Json
  if($SourceConfig-and![string]::Equals([IO.Path]::GetFullPath($SourceConfig),$origin.source,[StringComparison]::OrdinalIgnoreCase)-and![string]::Equals([IO.Path]::GetFullPath($SourceConfig),$target,[StringComparison]::OrdinalIgnoreCase)){throw '现有私有测试配置来自另一份配置；不会静默覆盖或切换身份。'}
  return $target
 }
 if(!$SourceConfig){throw '未找到原配置。请用 -Config 指定要导入的现有 config.toml；不会自动生成另一套身份。'}
 $source=(Get-Item -LiteralPath $SourceConfig -ErrorAction Stop).FullName
 if([IO.Path]::GetFileName($source)-ne'config.toml'-or(Get-Item -LiteralPath $source).Length-gt4MB){throw '原配置必须是4MiB以内的现有 config.toml。'}
 if(!$Prepare){Write-Host ('启动时将创建私有测试副本：'+$target);return $target}
 [void][IO.Directory]::CreateDirectory($root)
 $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
 try{
  $security=[Security.AccessControl.DirectorySecurity]::new();$security.SetAccessRuleProtection($true,$false);$security.SetOwner($identity.User)
  $inherit=[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
  foreach($principal in @($identity.User,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))){$security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal,[Security.AccessControl.FileSystemRights]::FullControl,$inherit,[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow))}
  Set-Acl -LiteralPath $root -AclObject $security
 }finally{$identity.Dispose()}
 $created=$false
 try{
  $inputStream=[IO.File]::Open($source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
  try{$outputStream=[IO.File]::Open($target,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None);$created=$true;try{$inputStream.CopyTo($outputStream);$outputStream.Flush($true)}finally{$outputStream.Dispose()}}finally{$inputStream.Dispose()}
  @{source=$source;copiedUtc=[DateTime]::UtcNow.ToString('o');sourceHash=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash}|ConvertTo-Json|Set-Content -LiteralPath $metadata -Encoding utf8
  Write-Host '已创建当前账户私有的测试配置副本；原文件未改动。'
  return $target
 }catch{
  # Only this function's newly created, exact private target is removable.
  if($created-and[IO.Path]::GetFullPath($target)-eq(Join-Path $root 'config.toml')){Remove-Item -LiteralPath $target -ErrorAction SilentlyContinue}
  throw
 }
}
