$ErrorActionPreference = 'Stop'
$jdk = Get-ChildItem "$PSScriptRoot/jdk" -Filter javac.exe -Recurse | Select-Object -First 1
if (-not $jdk) { throw 'Java 25 is missing from jdk/.' }
$libs = @(Get-ChildItem "$PSScriptRoot/server/libraries" -Filter '*.jar' -Recurse -ErrorAction SilentlyContinue)
if (-not ($libs | Where-Object Name -Like 'paper-api-*.jar')) {
    throw 'Start Paper once to extract its Java libraries before building.'
}
$build = "$PSScriptRoot/plugin/build"
New-Item -Force -ItemType Directory "$build/classes", "$PSScriptRoot/server/plugins" | Out-Null
$classPath = ($libs.FullName -join ';').Replace('\','/')
$source = "$PSScriptRoot/plugin/src/RoomPlugin.java".Replace('\','/')
$classes = "$build/classes".Replace('\','/')
@('--release', '25', '-classpath', ('"' + $classPath + '"'), '-d', ('"' + $classes + '"'), ('"' + $source + '"')) |
    Set-Content "$build/javac.args" -Encoding ascii
& $jdk.FullName "@$build/javac.args"
if ($LASTEXITCODE -ne 0) { throw 'RoomProject compilation failed.' }
& (Join-Path $jdk.DirectoryName 'jar.exe') --create --file "$PSScriptRoot/server/plugins/RoomProject.jar" -C "$build/classes" room -C "$PSScriptRoot/plugin" plugin.yml
if ($LASTEXITCODE -ne 0) { throw 'RoomProject packaging failed.' }
Write-Host 'Built server/plugins/RoomProject.jar'

