# -BaselineCheck keeps the counter. The default creates a developer APK.
# Only -Release signs with the external, pinned distribution certificate.
[CmdletBinding()]
param(
    [switch]$BaselineCheck,
    [switch]$Release,
    [switch]$FieldDebug,
    [string]$Unity = $env:UNITY_EDITOR,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$VersionBase = '1.2.0'
)
$ErrorActionPreference = 'Stop'
if ((@($Release, $BaselineCheck, $FieldDebug) | Where-Object { $_ }).Count -gt 1) {
    throw '-BaselineCheck, -Release, and -FieldDebug are mutually exclusive'
}
$signWithReleaseCert = $Release -or $FieldDebug
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'quest-apk'
$settings = Join-Path $project 'ProjectSettings/ProjectSettings.asset'
$contract = Get-Content -LiteralPath "$root/contracts/schema_version.json" -Raw | ConvertFrom-Json
$keys = 'ABPLAYER_RELEASE_KEYSTORE', 'ABPLAYER_RELEASE_STORE_PASS', 'ABPLAYER_RELEASE_KEY_ALIAS',
        'ABPLAYER_RELEASE_KEY_PASS', 'ABPLAYER_RELEASE_CERT_SHA256'
$signing = @{}
foreach ($key in $keys) { $signing[$key] = [Environment]::GetEnvironmentVariable($key) }
if ($signWithReleaseCert) {
    $missing = @($keys | Where-Object { [string]::IsNullOrWhiteSpace($signing[$_]) })
    if ($missing.Count) { throw "Release signing requires: $($missing -join ', ')" }
    $pin = $signing.ABPLAYER_RELEASE_CERT_SHA256 -replace '[:\s]', ''
    if ($pin -notmatch '^[a-f0-9]{64}$') { throw 'Invalid release certificate SHA-256 fingerprint' }
    if (![IO.Path]::IsPathFullyQualified($signing.ABPLAYER_RELEASE_KEYSTORE)) {
        throw 'ABPLAYER_RELEASE_KEYSTORE must be an absolute path outside the checkout'
    }
    $store = Get-Item -LiteralPath $signing.ABPLAYER_RELEASE_KEYSTORE
    if ($store.PSIsContainer -or !$store.Length -or ($store.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $store.Name -ieq 'debug.keystore' -or
        $signing.ABPLAYER_RELEASE_KEY_ALIAS -ieq 'androiddebugkey' -or
        $store.FullName.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'A non-debug release keystore outside the checkout is required'
    }
    for ($part = $store.Directory; $part; $part = $part.Parent) {
        if ($part.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked keystore paths are not allowed' }
    }
}
if (!$Unity) {
    $ver = ((Get-Content -LiteralPath "$project/ProjectSettings/ProjectVersion.txt" -First 1) -split '\s+')[-1]
    $Unity = Join-Path (Split-Path -Parent $root) ".toolchain/Unity/$ver/Editor/Unity.exe"
}
$android = Join-Path (Split-Path -Parent $Unity) 'Data/PlaybackEngines/AndroidPlayer'
$java = Join-Path $android 'OpenJDK/bin/java.exe'
$signer = Get-ChildItem -Path "$android/SDK/build-tools/*/lib/apksigner.jar" |
    Sort-Object FullName -Descending | Select-Object -First 1
if (!$signer -or !(Test-Path -LiteralPath $java)) { throw 'Install Unity Android SDK and OpenJDK' }
$raw = [IO.File]::ReadAllText($settings)
$pattern = [regex]'(?m)(?<=^  AndroidBundleVersionCode: )\d+(?=\r?$)'
$namePattern = [regex]'(?m)(?<=^  bundleVersion: )[^\r\n]+(?=\r?$)'
$builder = 'ABPlayer.Editor.StaticVerifierAndApkBuilder.BuildQuest3ApkOnly'
if ($Release) {
    $cleanBuilder = Join-Path $project 'Assets/Modules/FieldDebugRecorder/Editor/FieldDebugModuleBuild.cs'
    if (!(Test-Path -LiteralPath $cleanBuilder -PathType Leaf) -or
        ![IO.File]::ReadAllText($cleanBuilder).Contains('public static void BuildQuest3ReleaseClean()')) {
        throw 'Missing clean release build entry point'
    }
    $builder = 'ABPlayer.Editor.FieldDebugModuleBuild.BuildQuest3ReleaseClean'
    $definesPattern = [regex]'(?m)^  scriptingDefineSymbols:[^\r\n]*(?:\r?\n    [^\r\n]*)*'
    $defines = $definesPattern.Match($raw).Value
    if (!$defines -or $defines -match '(?m)^    Android: [^\r\n]*\bABPLAYER_DEV_DEFAULTS\b') {
        throw 'Check Android scripting defines and disable ABPLAYER_DEV_DEFAULTS before release'
    }
}
elseif ($FieldDebug) {
    $definesPattern = [regex]'(?m)^  scriptingDefineSymbols:[^\r\n]*(?:\r?\n    [^\r\n]*)*'
    $defines = $definesPattern.Match($raw).Value
    if (!$defines -or $defines -notmatch '(?m)^    Android: [^\r\n]*\bABPLAYER_FIELD_DEBUG\b') {
        throw 'Enable ABPLAYER_FIELD_DEBUG in Android scripting defines before building -FieldDebug'
    }
    if ($defines -match '(?m)^    Android: [^\r\n]*\bABPLAYER_DEV_DEFAULTS\b') {
        throw 'Disable ABPLAYER_DEV_DEFAULTS before building signed -FieldDebug'
    }
}
if ($pattern.Matches($raw).Count -ne 1) { throw 'Expected one AndroidBundleVersionCode' }
if ($namePattern.Matches($raw).Count -ne 1) { throw 'Expected one bundleVersion' }
$current = [int]$pattern.Match($raw).Value
$code = if ($BaselineCheck -or $FieldDebug) { $current } else { $current + 1 }
if ($code -lt 1 -or $code -gt 2100000000) { throw 'Android versionCode out of range' }
if ($contract.android_package -cne 'com.abplayer.vr' -or $contract.pairing_scheme -cne 'abplayer-dist' -or
    $contract.protocol_version -ne 2 -or !$raw.Contains("    Android: $($contract.android_package)")) {
    throw 'Android identity mismatch with schema_version.json'
}
$versionName = if ($BaselineCheck) { "$VersionBase-baseline.$code" } elseif ($Release) { "$VersionBase+$code" } elseif ($FieldDebug) { "$VersionBase-fielddebug.$code" } else { "$VersionBase-dev.$code" }
$name = if ($BaselineCheck) { 'ABPlayer-Baseline.apk' } elseif ($Release) { 'ABPlayer-Release.apk' } elseif ($FieldDebug) { 'ABPlayer-FieldDebug.apk' } else { 'ABPlayer.apk' }
$prevScratch = $env:ABPLAYER_VERIFY_SCRATCH
$prevCode = $env:ABPLAYER_VERSION_CODE
$prevVersionName = $env:ABPLAYER_VERSION_NAME
$prevPackage = $env:ABPLAYER_ANDROID_PACKAGE_ID
$prevLabel = $env:ABPLAYER_ANDROID_APP_LABEL
$base = if ($prevScratch) { $prevScratch } else { [IO.Path]::GetTempPath() }
$work = Join-Path $base ("abp-apk-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    # Do not pass any release settings to Unity, Gradle, or the package audit.
    foreach ($key in $keys) { [Environment]::SetEnvironmentVariable($key, [NullString]::Value) }
    $env:ABPLAYER_VERIFY_SCRATCH = $work
    $env:ABPLAYER_VERSION_CODE = [string]$code
    $env:ABPLAYER_VERSION_NAME = $versionName
    $env:ABPLAYER_ANDROID_PACKAGE_ID = $contract.android_package
    $env:ABPLAYER_ANDROID_APP_LABEL = 'AB Player'
    $apk = Join-Path $work 'Build/ABPlayer.apk'
    Write-Host "Building $($contract.android_package) versionCode=$code versionName=$versionName log=$work/build.log"
    py -3 -B "$PSScriptRoot/unity_batch.py" $Unity -batchmode -nographics -quit -buildTarget Android -projectPath $project -executeMethod $builder -logFile "$work/build.log"
    if ($LASTEXITCODE -ne 0) { throw "Unity APK build failed ($LASTEXITCODE)" }
    if (!(Test-Path -LiteralPath $apk -PathType Leaf)) { throw "No new APK at $apk" }
    if ($signWithReleaseCert) {
        if ($Release -and $definesPattern.Match([IO.File]::ReadAllText($settings)).Value -cne $defines) {
            throw 'Unity did not restore the project scripting defines'
        }
        # Keep signing material out of project settings, command lines and build logs.
        $signed = Join-Path $work $name
        $process = [Diagnostics.ProcessStartInfo]::new($java)
        $process.UseShellExecute = $false
        $process.CreateNoWindow = $true
        $process.Environment['ABPLAYER_RELEASE_STORE_PASS'] = $signing.ABPLAYER_RELEASE_STORE_PASS
        $process.Environment['ABPLAYER_RELEASE_KEY_PASS'] = $signing.ABPLAYER_RELEASE_KEY_PASS
        foreach ($arg in @('-jar', $signer.FullName, 'sign', '--ks', $store.FullName,
            '--ks-key-alias', $signing.ABPLAYER_RELEASE_KEY_ALIAS, '--ks-pass', 'env:ABPLAYER_RELEASE_STORE_PASS',
            '--key-pass', 'env:ABPLAYER_RELEASE_KEY_PASS', '--v4-signing-enabled', 'false', '--out', $signed, $apk)) {
            $process.ArgumentList.Add($arg)
        }
        $child = [Diagnostics.Process]::Start($process)
        try {
            $child.WaitForExit()
            if ($child.ExitCode -ne 0) { throw "APK release signing failed ($($child.ExitCode))" }
        } finally {
            $child.Dispose()
        }
        $apk = $signed
    }
    $audit = py -3 -B "$project/Tools/verify_xr_apk.py" $apk --version-code $code --version-name $versionName
    if ($LASTEXITCODE -ne 0) { throw "APK identity, receiver or native library verification failed ($LASTEXITCODE)" }
    $report = $audit | ConvertFrom-Json
    if ($report.passed -ne $true -or $report.package -cne $contract.android_package -or
        $report.versionCode -ne $code -or $report.versionName -cne $versionName -or
        $report.pairingScheme -cne $contract.pairing_scheme) { throw 'Unexpected APK audit report' }
    if ($Release -and ($report.build -cne 'Release' -or $report.fieldDebug -ne $false -or $report.debugProbe -ne $false)) {
        throw 'Recorder or debugging payload in release APK'
    }
    if ($FieldDebug -and ($report.build -cne 'Release' -or $report.fieldDebug -ne $true -or $report.debugProbe -ne $false)) {
        throw 'Expected non-development FieldDebug APK with REC & VrApi telemetry module'
    }
    $audit
    $signature = (& $java -jar $signer.FullName verify --verbose --print-certs $apk) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "Invalid APK signature ($LASTEXITCODE)" }
    if ($signature -notmatch '(?m)^Number of signers: 1$' -or
        $signature -notmatch '(?m)^Verified using v[23] scheme .*: true$' -or
        $signature -notmatch '(?m)^Signer #1 certificate SHA-256 digest: ([a-f0-9]{64})$') {
        throw 'Expected one verified APK v2/v3 signer'
    }
    $actualPin = $Matches[1]
    if ($signWithReleaseCert -and ($actualPin -ine $pin -or $signature -match '(?im)^Signer #1 certificate DN: .*CN\s*=\s*Android Debug\b')) {
        throw 'APK release certificate mismatch or debug signer'
    }
    $after = [IO.File]::ReadAllText($settings)
    if ($pattern.Matches($after).Count -ne 1 -or [int]$pattern.Match($after).Value -ne $current -or
        $namePattern.Matches($after).Count -ne 1 -or $namePattern.Match($after).Value -cne $namePattern.Match($raw).Value) {
        throw 'versionCode or versionName changed during build'
    }
    $out = Join-Path $project "Build/$name"
    New-Item -ItemType Directory -Force -Path "$project/Build" | Out-Null
    [IO.File]::Copy($apk, $out, $true)
    $sha = (Get-FileHash -LiteralPath $out).Hash
    if ($sha -ne (Get-FileHash -LiteralPath $apk).Hash) { throw 'APK copy mismatch' }
    if (!$BaselineCheck -and !$FieldDebug) {
        $updated = $namePattern.Replace($pattern.Replace($after, [string]$code), $versionName)
        [IO.File]::WriteAllText($settings, $updated, [Text.UTF8Encoding]::new($false))
    }
    Write-Host "Verified $out versionCode=$code versionName=$versionName certSHA256=$actualPin SHA256=$sha"
    Add-Type -AssemblyName Microsoft.VisualBasic
    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($work, 'OnlyErrorDialogs', 'SendToRecycleBin')
} finally {
    foreach ($key in $keys) {
        if ($null -ne $signing[$key]) { [Environment]::SetEnvironmentVariable($key, $signing[$key]) }
    }
    $env:ABPLAYER_VERIFY_SCRATCH = $prevScratch
    $env:ABPLAYER_VERSION_CODE = $prevCode
    $env:ABPLAYER_VERSION_NAME = $prevVersionName
    $env:ABPLAYER_ANDROID_PACKAGE_ID = $prevPackage
    $env:ABPLAYER_ANDROID_APP_LABEL = $prevLabel
}
