#Requires -Version 7.0
param([string]$Base='D:\Unity-ABPlayer',[switch]$ImportOnly,[switch]$StageOnly)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
. "$root/scripts/dev_env.ps1"
$version='6000.0.85f2'
$unity="$Base\$version\Editor\Unity.exe"
$stage="$Base\DuoSource"
$project="$stage\quest-apk"
if(Test-Path -LiteralPath "$project\Temp\UnityLockfile"){throw 'Project in use'}
if((Test-Path $stage) -and !(Test-Path "$stage\.ab-duo")){throw "Unrecognized staging directory"}
$null=New-Item -ItemType Directory -Force -Path "$stage\scripts","$stage\contracts",$project
Set-Content "$stage\.ab-duo" 'ABPlayer VR local build'
Copy-Item "$PSScriptRoot\unity_batch.py" "$stage\scripts"
# Keep a dedicated Library and local identity. Never change the distribution contract in the checkout.
robocopy.exe "$root\quest-apk" $project /E /XD Library Temp Logs UserSettings Build obj .git __pycache__ /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
if($LASTEXITCODE -ge 8){throw 'Stage copy failed'}
$package='net.xuqiangzhang.abduo'
foreach($relative in 'contracts/schema_version.json','quest-apk/ProjectSettings/ProjectSettings.asset'){
 $source=[IO.File]::ReadAllText("$root\$relative")
 if(!$source.Contains('com.abplayer.vr')){throw 'Distribution ID changed'}
 [IO.File]::WriteAllText("$stage\$relative",$source.Replace('com.abplayer.vr',$package))
}
if($StageOnly){exit 0}
if(!(Test-Path $unity)){throw 'Missing editor'}
$env:ABPLAYER_VERIFY_SCRATCH="$Base\Runs\$([datetime]::Now.ToString('yyyyMMdd-HHmmss'))"
$null=New-Item -ItemType Directory -Path $env:ABPLAYER_VERIFY_SCRATCH
$env:ABPLAYER_ANDROID_PACKAGE_ID=$package
$env:ABPLAYER_ANDROID_APP_LABEL='AB Player 双源版'
$env:ABPLAYER_VERSION_NAME='1.2.3-duo.19'
$env:ABPLAYER_VERSION_CODE='19'
$log="$env:ABPLAYER_VERIFY_SCRATCH\unity.log"
Write-Host $log
$opts=@('-batchmode','-nographics','-quit','-buildTarget','Android','-projectPath',$project,'-logFile',$log)
if(!$ImportOnly){$opts+=@('-executeMethod','ABPlayer.Editor.StaticVerifierAndApkBuilder.BuildQuest3ApkOnly')}
python -B "$stage\scripts\unity_batch.py" $unity @opts
if($LASTEXITCODE){throw "Unity failed. See $log"}
if(!$ImportOnly -and !(Test-Path "$env:ABPLAYER_VERIFY_SCRATCH\Build\ABPlayer.apk")){throw "No APK. See $log"}
exit 0
