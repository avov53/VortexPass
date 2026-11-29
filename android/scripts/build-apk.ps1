$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Add-Type @'
using System.Text;
using System.Runtime.InteropServices;
public static class VPAndroidPaths {
 [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
 public static extern uint GetShortPathName(string path, StringBuilder output, uint size);
 public static string Short(string path) { var b=new StringBuilder(4096); if(GetShortPathName(path,b,4096)==0) throw new System.Exception("Short path unavailable"); return b.ToString(); }
}
'@
$shortRoot = [VPAndroidPaths]::Short($projectRoot).Replace('\','/')
$env:JAVA_HOME = (Get-ChildItem "$shortRoot/.toolchain/jdk" -Directory | Select-Object -First 1).FullName
$env:ANDROID_HOME = "$shortRoot/.toolchain/sdk"
$env:ANDROID_SDK_ROOT = $env:ANDROID_HOME
$env:NDK_HOME = "$env:ANDROID_HOME/ndk/27.2.12479018"
$env:VP_LONG_PREFIX = $env:USERPROFILE
$env:VP_SHORT_PREFIX = [VPAndroidPaths]::Short($env:USERPROFILE)
$env:VP_NDK_CLANG = "$env:NDK_HOME/toolchains/llvm/prebuilt/windows-x86_64/bin/clang.exe"
$env:VP_NDK_UNWIND = "$env:NDK_HOME/toolchains/llvm/prebuilt/windows-x86_64/lib/clang/18/lib/linux/aarch64"
$env:CARGO_TARGET_DIR = "$shortRoot/app/src-tauri/target"
$env:RUSTFLAGS = "-C linker=$shortRoot/.toolchain/android-linker.exe -C link-arg=--target=aarch64-linux-android29 -C link-arg=-Wl,-z,max-page-size=16384"
$env:TEMP = "$shortRoot/.toolchain/tmp"
$env:TMP = $env:TEMP
$env:JAVA_OPTS = "-Djava.io.tmpdir=$env:TEMP"
$env:PATH = "$env:JAVA_HOME/bin;$env:PATH"
New-Item -ItemType Directory -Force $env:TEMP | Out-Null
Push-Location $projectRoot
try {
 rustc scripts/android-linker.rs -o .toolchain/android-linker.exe
 if ($LASTEXITCODE) { throw 'Host linker adapter failed' }
 Push-Location app
 try {
  npm.cmd ci
  if ($LASTEXITCODE) { throw 'npm ci failed' }
  # Redirect in CMD, so Windows PowerShell 5 does not turn Cargo progress on stderr into a terminating error.
  & cmd.exe /d /c 'npm.cmd run tauri -- android build --debug --target aarch64 > "..\.toolchain\apk-build.log" 2>&1'
  $result = $LASTEXITCODE
 } finally { Pop-Location }
 if ($result -ne 0 -and !(Select-String -Path .toolchain/apk-build.log -SimpleMatch 'Creation symbolic link is not allowed')) {
  Get-Content .toolchain/apk-build.log -Tail 35
  throw 'Native Android build failed'
 }
 # Symlinks are optional; package only the library that successfully passed the native build.
 $library = 'app/src-tauri/target/aarch64-linux-android/debug/libapp_lib.so'
 if (!(Test-Path $library)) { throw 'Native library missing' }
 $jni = 'app/src-tauri/gen/android/app/src/main/jniLibs/arm64-v8a'
 New-Item -ItemType Directory -Force $jni | Out-Null
 Copy-Item $library "$jni/libapp_lib.so" -Force
 Push-Location app/src-tauri/gen/android
 try {
  & cmd.exe /d /c "gradlew.bat compileArm64DebugUnitTestKotlin assembleArm64Debug -x rustBuildArm64Debug --no-daemon `"-Dorg.gradle.jvmargs=-Xmx2048m -Dfile.encoding=UTF-8 -Djava.io.tmpdir=$env:TEMP`" > `"..\..\..\..\.toolchain\gradle-build.log`" 2>&1"
  if ($LASTEXITCODE) { Get-Content ../../../../.toolchain/gradle-build.log -Tail 40; throw 'APK packaging failed' }
 } finally { Pop-Location }
 # Run the pure JVM privacy tests directly: Java's Windows @argfile decoding corrupts Cyrillic classpaths.
 # This does not skip tests; it avoids the Gradle worker launcher and uses short, explicit classpath entries.
 $cache = Join-Path $env:USERPROFILE '.gradle/caches/modules-2/files-2.1'
 $jars = @(
  (Get-ChildItem "$cache/junit/junit/4.13.2" -Recurse -Filter 'junit-4.13.2.jar' | Select-Object -First 1).FullName,
  (Get-ChildItem "$cache/org.hamcrest/hamcrest-core/1.3" -Recurse -Filter 'hamcrest-core-1.3.jar' | Select-Object -First 1).FullName,
  (Get-ChildItem "$cache/org.jetbrains.kotlin/kotlin-stdlib/2.1.20" -Recurse -Filter 'kotlin-stdlib-2.1.20.jar' | Select-Object -First 1).FullName
 )
 if ($jars | Where-Object { !$_ }) { throw 'JUnit runtime missing' }
 $classes = @("$projectRoot/app/src-tauri/gen/android/app/build/tmp/kotlin-classes/arm64DebugUnitTest", "$projectRoot/app/src-tauri/gen/android/app/build/tmp/kotlin-classes/arm64Debug")
 $classpath = (($classes + $jars) | ForEach-Object { [VPAndroidPaths]::Short($_) }) -join ';'
 & "$env:JAVA_HOME/bin/java.exe" -cp $classpath org.junit.runner.JUnitCore app.vortexpass.mobile.LogSanitizerTest app.vortexpass.mobile.NetworkIdentityPolicyTest app.vortexpass.mobile.ConnectionReadinessTest app.vortexpass.mobile.LogTimeTest app.vortexpass.mobile.SocketRouteTest app.vortexpass.mobile.StatsLinesTest
 if ($LASTEXITCODE) { throw 'Log privacy tests failed' }
 Write-Output 'APK: app/src-tauri/gen/android/app/build/outputs/apk/arm64/debug/app-arm64-debug.apk'
} finally { Pop-Location }





