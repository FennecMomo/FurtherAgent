param(
    [string]$AndroidSdkDirectory = $env:ANDROID_HOME,
    [string]$JavaSdkDirectory = $env:JAVA_HOME,
    [switch]$Lite,
    [switch]$CheckSigningOnly
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot
$projectFile = Join-Path $projectRoot 'src/FurtherAgent.Android/FurtherAgent.Android.csproj'
if (-not $JavaSdkDirectory) {
    $localJdk = Get-ChildItem -LiteralPath (Join-Path $projectRoot 'artifacts/android-tools/jdk21') -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'bin/keytool.exe') } | Select-Object -First 1
    if ($localJdk) { $JavaSdkDirectory = $localJdk.FullName }
}
if (-not $JavaSdkDirectory -or -not (Test-Path -LiteralPath (Join-Path $JavaSdkDirectory 'bin/keytool.exe'))) { throw 'Specify -JavaSdkDirectory or JAVA_HOME (JDK 21).' }
[xml]$project = Get-Content -LiteralPath $projectFile -Raw -Encoding UTF8
$main = $project.SelectSingleNode('/Project/PropertyGroup[not(@Condition)]')
$expected = $main.FurtherAgentSignerSha256
if ($expected -notmatch '^[0-9a-f]{64}$') { throw 'Missing Android release signer fingerprint.' }

# Only the leaf certificate of a private key entry can identify the intended signer.
$store = $env:FURTHERAGENT_ANDROID_KEYSTORE
$alias = 'androiddebugkey'
if ($store) {
    if (-not [IO.Path]::IsPathRooted($store)) { throw 'FURTHERAGENT_ANDROID_KEYSTORE must be an absolute path.' }
    if ($env:FURTHERAGENT_ANDROID_KEY_ALIAS) { $alias = $env:FURTHERAGENT_ANDROID_KEY_ALIAS }
    if (-not $env:FURTHERAGENT_ANDROID_STORE_PASSWORD) { throw 'Set FURTHERAGENT_ANDROID_STORE_PASSWORD for the configured keystore.' }
    $passwordArgs = @('-storepass:env', 'FURTHERAGENT_ANDROID_STORE_PASSWORD')
} else {
    # Keep the original Xamarin alias and password, but prefer the app-specific copy.
    $localData = [Environment]::GetFolderPath('LocalApplicationData')
    $store = Join-Path $localData 'FurtherAgent-Signing/debug.keystore'
    if (-not (Test-Path -LiteralPath $store -PathType Leaf)) {
        $store = Join-Path $localData 'Xamarin/Mono for Android/debug.keystore'
    }
    $passwordArgs = @('-storepass', 'android')
}
if (-not (Test-Path -LiteralPath $store -PathType Leaf)) { throw 'Original signing keystore not found. See docs/Android-Signing.md.' }
$entry = & (Join-Path $JavaSdkDirectory 'bin/keytool.exe') '-J-Duser.language=en' '-J-Duser.country=US' -list -v -keystore $store -alias $alias @passwordArgs
if ($LASTEXITCODE -ne 0 -or -not ($entry -match '^Entry type: PrivateKeyEntry$')) {
    throw 'Cannot read a private key entry for the selected alias. See docs/Android-Signing.md.'
}
$fingerprint = $entry | Where-Object { $_ -match '^\s*SHA256:\s*[0-9A-F:]+\s*$' } | Select-Object -First 1
if (-not $fingerprint) { throw 'Could not read the signing certificate SHA-256.' }
$actual = ($fingerprint -replace '^\s*SHA256:\s*|:|\s', '').ToLowerInvariant()
if ($actual -ne $expected) { throw "Wrong Android signer. Found $actual, expected $expected. See docs/Android-Signing.md." }
Write-Output "Signing check passed: PrivateKeyEntry, alias=$alias, SHA256=$actual"
if ($CheckSigningOnly) { return }
if (-not $AndroidSdkDirectory -or -not (Test-Path -LiteralPath $AndroidSdkDirectory)) { throw 'Specify -AndroidSdkDirectory or ANDROID_HOME.' }
$version = $main.ApplicationDisplayVersion
$appId = $main.ApplicationId
$flavor = 'android'
$properties = @()
if ($Lite) {
    $flavor = 'android-lite'
    $liteGroup = $project.Project.PropertyGroup | Where-Object { $_.Condition -like '*FurtherLite*' }
    $version = $liteGroup.ApplicationDisplayVersion
    $appId = $liteGroup.ApplicationId
    $properties += '-p:FurtherLite=true'
}
$outputDirectory = Join-Path $projectRoot "artifacts/release/$flavor/$version"
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
# The project verifies the actual APK signature before publishing.
& dotnet publish $projectFile -c Release @properties "-p:AndroidSdkDirectory=$AndroidSdkDirectory" "-p:JavaSdkDirectory=$JavaSdkDirectory" -o $outputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Android publish failed; no delivery APK was updated.' }
$signedApk = Get-Item -LiteralPath (Join-Path $outputDirectory "$appId-Signed.apk")
$name = if ($Lite) { 'FurtherAgent-Lite' } else { 'FurtherAgent-Android' }
$delivery = Join-Path $outputDirectory "$name-$version.apk"
Copy-Item -LiteralPath $signedApk.FullName -Destination $delivery -Force
$hash = (Get-FileHash -LiteralPath $delivery -Algorithm SHA256).Hash
"$hash  $([IO.Path]::GetFileName($delivery))" | Set-Content -LiteralPath "$delivery.sha256" -Encoding utf8
Write-Output "APK: $delivery"
Write-Output "SHA256: $hash"
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs/Android-Completion-Notifications.md'), (Join-Path $projectRoot 'docs/Pending-Tests.md') -Destination $outputDirectory -Force
$guide = if ($Lite) { 'docs/Codex-Lite.md' } else { 'docs/Mailbox.md' }
Copy-Item -LiteralPath (Join-Path $projectRoot $guide) -Destination $outputDirectory -Force
