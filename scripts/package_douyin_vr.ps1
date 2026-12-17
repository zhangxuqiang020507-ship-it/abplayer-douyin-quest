#Requires -Version 7.0
param([Parameter(Mandatory)][string]$Run,[string]$Base='D:\Unity-ABPlayer')
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
. "$root/scripts/dev_env.ps1"
if($Run -notmatch '^\d{8}-\d{6}$'){throw 'Expected build timestamp'}
$dir="$Base\Runs\$Run"
$tools="$Base\AndroidTools\SDK\build-tools\36.0.0"
$java="$Base\AndroidTools\OpenJDK\bin\java.exe"
$signer="$tools\lib\apksigner.jar"
$keys="$env:LOCALAPPDATA\XuqiangZhang\DouyinPanelSigning"
$apk="ABPlayer-Duo-VR12-Quest.apk"
function Invoke-DuoTool([string]$Tool) {
    & $Tool @args
    if($LASTEXITCODE){throw "Failed $Tool ($LASTEXITCODE)"}
}
Push-Location "$dir\Build"
try{
    if(!(Test-Path .\ABPlayer.apk)){throw 'Missing Unity APK'}
    if(!(Select-String -LiteralPath "$dir\unity.log" -SimpleMatch '[ApkBuilder] Build result: Succeeded' -Quiet)){throw 'Unity build did not succeed'}
    $secret=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes("$keys\local.dpapi"),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        $env:DY_LOCAL_SIGN=[Convert]::ToBase64String($secret)
        Invoke-DuoTool $java -jar $signer sign --ks "$keys\panel.p12" --ks-key-alias panel --ks-pass env:DY_LOCAL_SIGN --v4-signing-enabled false --out $apk ABPlayer.apk
    } finally { $env:DY_LOCAL_SIGN=$null;[Array]::Clear($secret,0,$secret.Length) }
    $result=Invoke-DuoTool $java -jar $signer verify --verbose --print-certs $apk
    if(!($result -match 'certificate SHA-256 digest: 60245c3c537977745d6d19e65687c93d4419a9eaeee3bd150797b709b72c56a8')){throw 'Unexpected local signer'}
    Invoke-DuoTool "$tools\zipalign.exe" -c '-P' 16 4 $apk
    Invoke-DuoTool python -B "$Base\DuoSource\quest-apk\Tools\verify_xr_apk.py" $apk --version-code 12 --version-name 1.2.2-duo.12
    $destination=Join-Path (Split-Path $root) 'ABPlayer-Duo-VR12'
    $null=New-Item -ItemType Directory -Path $destination -Force
    Copy-Item -LiteralPath $apk -Destination $destination
    $hash=(Get-FileHash "$destination\$apk").Hash
    if($hash -ne (Get-FileHash -LiteralPath $apk).Hash){throw 'Hash mismatch'}
    $previous=Join-Path (Split-Path $root) 'ABPlayer-Duo'
    $oldDigest=(Get-FileHash "$previous\ABPlayer-Duo-Quest.apk").Hash
    foreach($name in 'Install-Quest.ps1','Send-Phone.ps1'){
        $script=[IO.File]::ReadAllText("$previous\$name")
        if(!$script.Contains($oldDigest)){throw "Check original script $name"}
        [IO.File]::WriteAllText("$destination\$name",$script.Replace('ABPlayer-Duo-Quest.apk',$apk).Replace($oldDigest,$hash).Replace('约 244 MB',("约 "+[math]::Round((Get-Item $apk).Length/1e6)+" MB")),[Text.UTF8Encoding]::new($true))
    }
    Copy-Item "$previous\*.cmd" -Destination $destination
    Get-FileHash "$destination\$apk"
}finally{Pop-Location}
