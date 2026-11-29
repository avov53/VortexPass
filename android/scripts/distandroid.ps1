$ErrorActionPreference = 'Stop'
$androidRoot = Split-Path $PSScriptRoot -Parent
$workspaceRoot = Split-Path $androidRoot -Parent
$output = Join-Path $workspaceRoot 'distandroid'
try {
 & (Join-Path $PSScriptRoot 'build-apk.ps1')
 $apk = Join-Path $androidRoot 'app/src-tauri/gen/android/app/build/outputs/apk/arm64/debug/app-arm64-debug.apk'
 if (!(Test-Path $apk)) { throw 'APK missing after build' }
 $jdk = Get-ChildItem (Join-Path $androidRoot '.toolchain/jdk') -Directory | Select-Object -First 1
 $env:JAVA_HOME = $jdk.FullName
 $signer = Join-Path $androidRoot '.toolchain/sdk/build-tools/36.0.0/apksigner.bat'
 & $signer verify $apk
 if ($LASTEXITCODE) { throw 'APK signature verification failed' }
 $version = (Get-Content (Join-Path $androidRoot 'app/src-tauri/tauri.conf.json') -Raw | ConvertFrom-Json).version
 New-Item -ItemType Directory -Force $output | Out-Null
 $pending = Join-Path $output 'VortexPass-Android.apk.new'
 $final = Join-Path $output 'VortexPass-Android.apk'
 Copy-Item -LiteralPath $apk -Destination $pending -Force
 $hash = (Get-FileHash -LiteralPath $pending -Algorithm SHA256).Hash.ToLowerInvariant()
 if ($hash -ne (Get-FileHash -LiteralPath $apk -Algorithm SHA256).Hash.ToLowerInvariant()) { throw 'APK copy checksum mismatch' }
 Move-Item -LiteralPath $pending -Destination $final -Force
 "$hash  VortexPass-Android.apk" | Set-Content (Join-Path $output 'VortexPass-Android.apk.sha256') -Encoding ASCII
 "Android $version-test | ARM64 | Android 10+ | UTC $([DateTime]::UtcNow.ToString('O')) | SHA256 $hash" | Set-Content (Join-Path $output 'build-info.txt') -Encoding UTF8
 Copy-Item -LiteralPath (Join-Path $androidRoot 'INSTALL-ANDROID.txt') -Destination (Join-Path $output 'INSTALL-ANDROID.txt') -Force
 Write-Host "Ready: $final"

 if (!$env:VP_NO_OPEN_FOLDER) { Start-Process explorer.exe -ArgumentList "`"$output`"" }
} catch {
 Write-Error $_
 exit 1
}

