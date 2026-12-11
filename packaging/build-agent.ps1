# Compiles the in-game session agent into agent/mc-session-agent.jar.
# Needs a JDK (javac + jar). Honours JAVA_HOME, else searches the usual install roots.
$ErrorActionPreference = 'Stop'
$agentDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'agent'

function Find-JdkBin {
    if ($env:JAVA_HOME -and (Test-Path (Join-Path $env:JAVA_HOME 'bin/javac.exe'))) { return (Join-Path $env:JAVA_HOME 'bin') }
    $roots = @("$env:ProgramFiles\Eclipse Adoptium", "$env:ProgramFiles\Java", "$env:ProgramFiles\Microsoft", "$env:ProgramFiles\Zulu")
    foreach ($root in $roots) {
        if (!(Test-Path $root)) { continue }
        foreach ($dir in Get-ChildItem -Directory $root) {
            $bin = Join-Path $dir.FullName 'bin'
            if (Test-Path (Join-Path $bin 'javac.exe')) { return $bin }
        }
    }
    throw 'JDK (javac) not found. Install a Temurin/Adoptium JDK or set JAVA_HOME.'
}

$bin = Find-JdkBin
Push-Location $agentDir
try {
    if (Test-Path out) { Remove-Item -Recurse -Force out }
    & "$bin/javac.exe" -d out --release 17 (Get-ChildItem mam/agent/*.java).FullName
    if ($LASTEXITCODE -ne 0) { throw 'javac failed' }
    & "$bin/jar.exe" --create --file mc-session-agent.jar --manifest MANIFEST.MF -C out .
    if ($LASTEXITCODE -ne 0) { throw 'jar failed' }
    Remove-Item -Recurse -Force out
    Write-Host "Built agent: $agentDir\mc-session-agent.jar"
} finally { Pop-Location }
python (Join-Path $PSScriptRoot 'build-proxy-agent.py') $bin
if ($LASTEXITCODE -ne 0) { throw 'Proxy agent build failed' }
