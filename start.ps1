$ErrorActionPreference = 'Stop'
$java = Get-ChildItem "$PSScriptRoot/jdk" -Filter java.exe -Recurse | Select-Object -First 1
if (-not $java) { throw 'Java 25 is missing from jdk/.' }
Push-Location "$PSScriptRoot/server"
try {
    if (-not (Test-Path eula.txt) -or -not (Select-String -Path eula.txt -Pattern '^eula=true\s*$' -Quiet)) {
        Write-Host 'Minecraft EULA: https://aka.ms/MinecraftEULA'
        if ((Read-Host 'If you accept the Minecraft EULA, type YES to start') -cne 'YES') { return }
        Set-Content eula.txt 'eula=true' -Encoding ascii
    }
    & $java.FullName -Xms1G -Xmx2G -jar paper.jar --nogui
} finally {
    Pop-Location
}
