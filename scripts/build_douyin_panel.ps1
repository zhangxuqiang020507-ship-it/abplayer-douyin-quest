#Requires -Version 7.0
[CmdletBinding()]
param([string]$Sdk="$env:LOCALAPPDATA\Android\Sdk",[string]$Jdk)
$ErrorActionPreference='Stop'
if(!$IsWindows){throw 'Windows and DPAPI required'}
if(!$Jdk){$Jdk=Split-Path (Split-Path (Get-Command javac.exe).Source)}
$root=Split-Path $PSScriptRoot
. "$root/scripts/dev_env.ps1"
$src=Join-Path $root 'quest-apk/Assets/Plugins/Android'
$panel=Join-Path $root 'quest-apk/Tools/DouyinPanel'
$tools=Join-Path $Sdk 'build-tools/36.0.0'
$platform=Join-Path $Sdk 'platforms/android-36/android.jar'
$java=Join-Path $Jdk 'bin/java.exe'
$signer=Join-Path $tools 'lib/apksigner.jar'
$work=Join-Path $env:ABPLAYER_DATA_DIR ('logs/dy-'+[guid]::NewGuid().ToString('N').Substring(0,8))
$dist=Join-Path (Split-Path $root) 'ABPlayer-Douyin'
$null=New-Item -ItemType Directory -Path "$work/classes","$work/dex","$work/tests",$dist -Force
function Invoke-PanelTool {
    param([string]$Program)
    & $Program @args
    if($LASTEXITCODE -ne 0){throw "Tool failed: $Program ($LASTEXITCODE)"}
}
$env:JAVA_HOME=$Jdk
Invoke-PanelTool "$Jdk/bin/javac.exe" -encoding UTF-8 --release 8 -d "$work/tests" "$src/DouyinRoutes.java" "$panel/RouteTest.java"
Invoke-PanelTool $java -cp "$work/tests" com.abplayer.xr.RouteTest
Invoke-PanelTool "$Jdk/bin/javac.exe" -encoding UTF-8 --release 8 -classpath $platform -d "$work/classes" "$src/DouyinSite.java" "$src/DouyinPanelActivity.java" "$src/DouyinRoutes.java"
Invoke-PanelTool "$Jdk/bin/jar.exe" cf "$work/app.jar" -C "$work/classes" .
Invoke-PanelTool $java -classpath "$tools/lib/d8.jar" com.android.tools.r8.D8 --release --min-api 29 --lib $platform --output "$work/dex" "$work/app.jar"
Copy-Item -LiteralPath "$panel/res" -Destination "$work/res" -Recurse
Copy-Item -LiteralPath "$panel/AndroidManifest.xml" -Destination $work
Push-Location -LiteralPath $work
try {
Invoke-PanelTool "$tools/aapt2.exe" compile --dir res -o res.zip
Invoke-PanelTool "$tools/aapt2.exe" link -I $platform --manifest AndroidManifest.xml -o base.apk res.zip
Invoke-PanelTool "$Jdk/bin/jar.exe" uf "$work/base.apk" -C "$work/dex" classes.dex
Invoke-PanelTool "$tools/zipalign.exe" -f 4 base.apk aligned.apk
$keys=Join-Path $env:LOCALAPPDATA 'XuqiangZhang\DouyinPanelSigning'
$store=Join-Path $keys 'panel.p12'
$passFile=Join-Path $keys 'local.dpapi'
if(!(Test-Path -LiteralPath $keys)) {
    $null=New-Item -ItemType Directory -Path $keys
    $acl=Get-Acl -LiteralPath $keys
    $acl.SetAccessRuleProtection($true,$false)
    $user=[Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($user,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $keys -AclObject $acl
    $random=[byte[]]::new(32)
    [Security.Cryptography.RandomNumberGenerator]::Fill($random)
    $encrypted=[Security.Cryptography.ProtectedData]::Protect($random,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    [IO.File]::WriteAllBytes($passFile,$encrypted)
}
$secret=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($passFile),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
try {
    $env:DY_LOCAL_SIGN=[Convert]::ToBase64String($secret)
    if(!(Test-Path -LiteralPath $store)){
        Invoke-PanelTool "$Jdk/bin/keytool.exe" -genkeypair -keystore $store -storetype PKCS12 '-storepass:env' DY_LOCAL_SIGN -alias panel -keyalg RSA -keysize 3072 -validity 10000 -dname 'CN=Xuqiang zhang'
    }
    Invoke-PanelTool $java -jar $signer sign --ks $store --ks-key-alias panel --ks-pass env:DY_LOCAL_SIGN --v4-signing-enabled false --out "$work/panel.apk" "$work/aligned.apk"
} finally { $env:DY_LOCAL_SIGN=$null }
Invoke-PanelTool $java -jar $signer verify --verbose --print-certs "$work/panel.apk"
Invoke-PanelTool "$tools/zipalign.exe" -c 4 panel.apk
$badging=Invoke-PanelTool "$tools/aapt2.exe" dump badging panel.apk
if(!($badging -match "package: name='net.xuqiangzhang.douyinpanel'") -or !($badging -match "launchable-activity: name='com.abplayer.xr.DouyinPanelActivity'")){ throw 'Unexpected panel identity' }
$badging | Select-String 'package:|launchable-activity:|uses-permission:|sdkVersion:'
$destination=Join-Path $dist 'Douyin-Quest-Panel.apk'
Copy-Item -LiteralPath "$work/panel.apk" -Destination $destination
Get-FileHash -LiteralPath $destination
} finally { Pop-Location }
