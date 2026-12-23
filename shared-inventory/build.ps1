$ErrorActionPreference = 'Stop'
$jdk = Get-ChildItem "$PSScriptRoot/../jdk" -Filter javac.exe -Recurse | Select-Object -First 1
if (-not $jdk) { throw 'Java 25 is missing from jdk/.' }
$libs = @(Get-ChildItem "$PSScriptRoot/../server/libraries" -Filter '*.jar' -Recurse -ErrorAction SilentlyContinue)
if (-not ($libs | Where-Object Name -Like 'paper-api-*.jar')) {
    throw 'Start Paper once to extract its Java libraries before building.'
}
$build = "$PSScriptRoot/build"
$classesDir = "$build/classes"
if (Test-Path $classesDir) { Remove-Item -Recurse -Force $classesDir }
New-Item -Force -ItemType Directory $classesDir, "$PSScriptRoot/../server/plugins" | Out-Null
$classPath = ($libs.FullName -join ';').Replace('\','/')
$source = "$PSScriptRoot/src/SharedInventoryPlugin.java".Replace('\','/')
$classes = $classesDir.Replace('\','/')
@('--release', '25', '-encoding', 'UTF-8', '-classpath', ('"' + $classPath + '"'), '-d', ('"' + $classes + '"'), ('"' + $source + '"')) |
    Set-Content "$build/javac.args" -Encoding ascii
& $jdk.FullName "@$build/javac.args"
if ($LASTEXITCODE -ne 0) { throw 'SharedInventory compilation failed.' }
$targetJar = "$PSScriptRoot/../server/plugins/SharedInventory.jar"
$stagedJar = "$build/SharedInventory.jar"
& (Join-Path $jdk.DirectoryName 'jar.exe') --create --file $stagedJar -C $classesDir . -C "$PSScriptRoot" plugin.yml
if ($LASTEXITCODE -ne 0) { throw 'SharedInventory packaging failed.' }
try {
    Copy-Item -Force $stagedJar $targetJar
    Write-Host 'Built server/plugins/SharedInventory.jar'
} catch {
    $updateDir = "$PSScriptRoot/../server/plugins/update"
    New-Item -Force -ItemType Directory $updateDir | Out-Null
    Copy-Item -Force $stagedJar "$updateDir/SharedInventory.jar"
    Write-Host 'Server is running; staged update at server/plugins/update/SharedInventory.jar (auto-applies on restart)'
}
