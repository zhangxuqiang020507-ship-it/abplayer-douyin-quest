# The first release creates a permanent upgrade identity. Never replace it on rebuild.
[CmdletBinding(DefaultParameterSetName='Fingerprint')]
param(
    [Parameter(Mandatory, ParameterSetName='Initialize')][switch]$Initialize,
    [Parameter(Mandatory, ParameterSetName='Sign')][switch]$SignApk,
    [Parameter(Mandatory, ParameterSetName='Sign')][Parameter(Mandatory, ParameterSetName='SignFieldDebug')][string]$VersionBase,
    [Parameter(Mandatory, ParameterSetName='SignFieldDebug')][switch]$SignFieldDebug
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Local signing requires Windows DPAPI' }
$root = Split-Path -Parent $PSScriptRoot
$parent = Split-Path -Parent $root
$dir = Join-Path $parent 'abplayer-data/signing'
$store = Join-Path $dir 'abplayer-release.p12'
$protected = Join-Path $dir 'password.dpapi'
$cert = Join-Path $dir 'release.der'
$alias = 'abplayer-release'
$user = [Security.Principal.WindowsIdentity]::GetCurrent().User
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$ver = ((Get-Content -LiteralPath "$root/quest-apk/ProjectSettings/ProjectVersion.txt" -First 1) -split '\s+')[-1]
$unity = if ($env:UNITY_EDITOR) { $env:UNITY_EDITOR } else { Join-Path $parent ".toolchain/Unity/$ver/Editor/Unity.exe" }
$keytool = Join-Path (Split-Path -Parent $unity) 'Data/PlaybackEngines/AndroidPlayer/OpenJDK/bin/keytool.exe'
for ($part = [IO.DirectoryInfo]::new($dir); $part; $part = $part.Parent) {
    if ($part.Exists -and ($part.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Refusing linked signing directory' }
}
if ($Initialize) {
    if (Test-Path -LiteralPath $dir) { throw 'Signing directory exists. Restore or use it, never generate a replacement.' }
    if (!(Test-Path -LiteralPath $keytool -PathType Leaf)) { throw 'Missing Unity Android keytool' }
    New-Item -ItemType Directory -Path $dir | Out-Null
    $acl = Get-Acl -LiteralPath $dir
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($id in @($user, $system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $id, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $dir -AclObject $acl
}
$acl = Get-Acl -LiteralPath $dir
if (!$acl.AreAccessRulesProtected) { throw 'Signing directory inherits permissions' }
foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
    if ($rule.IdentityReference -notin @($user, $system)) { throw 'Unexpected access to signing directory' }
}
if ($Initialize) {
    $secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $encoded = ConvertTo-SecureString -String $secret -AsPlainText -Force | ConvertFrom-SecureString
    [IO.File]::WriteAllText($protected, $encoded)
    $secret = $null
}
if ($Initialize -or $SignApk -or $SignFieldDebug) {
    $password = Get-Content -LiteralPath $protected -Raw | ConvertTo-SecureString
    try {
        $env:ABPLAYER_RELEASE_STORE_PASS = [Net.NetworkCredential]::new('', $password).Password
        $env:ABPLAYER_RELEASE_KEY_PASS = $env:ABPLAYER_RELEASE_STORE_PASS
        if ($Initialize) {
            & $keytool -genkeypair -keystore $store -storetype PKCS12 -alias $alias -storepass:env ABPLAYER_RELEASE_STORE_PASS -keyalg RSA -keysize 4096 -sigalg SHA256withRSA -validity 12000 -dname 'CN=ABPlayer Release, O=ABPlayer' -noprompt
            if ($LASTEXITCODE) { throw 'Key generation failed' }
            & $keytool -exportcert -keystore $store -storetype PKCS12 -alias $alias -storepass:env ABPLAYER_RELEASE_STORE_PASS -file $cert
            if ($LASTEXITCODE) { throw 'Certificate export failed' }
        } else {
            $env:ABPLAYER_RELEASE_KEYSTORE = $store
            $env:ABPLAYER_RELEASE_KEY_ALIAS = $alias
            $env:ABPLAYER_RELEASE_CERT_SHA256 = (Get-FileHash -LiteralPath $cert).Hash
            if ($SignFieldDebug) {
                & "$PSScriptRoot/build_apk.ps1" -FieldDebug -VersionBase $VersionBase
            } else {
                & "$PSScriptRoot/build_apk.ps1" -Release -VersionBase $VersionBase
            }
        }
    } finally {
        $password.Dispose()
        foreach ($key in 'STORE_PASS', 'KEY_PASS', 'KEYSTORE', 'KEY_ALIAS') {
            [Environment]::SetEnvironmentVariable("ABPLAYER_RELEASE_$key", [NullString]::Value)
        }
    }
}
if (!$SignApk -and !$SignFieldDebug) { (Get-FileHash -LiteralPath $cert).Hash }
