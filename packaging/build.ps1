$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Push-Location $projectRoot
try {
    & (Join-Path $PSScriptRoot 'build-agent.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Agent build failed' }
    foreach ($target in @('win-x64', 'linux-x64')) {
        dotnet publish desktop/MinecraftAccountManager.Desktop.csproj -c Release -r $target --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "publish/$target"
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $target" }
    }
    $toolDirectory = Join-Path $projectRoot '.checks/build-tools'
    if (!(Test-Path "$toolDirectory/wix.exe")) {
        dotnet tool install wix --version 4.0.6 --tool-path $toolDirectory
        if ($LASTEXITCODE -ne 0) { throw 'WiX installation failed' }
    }
    $previousRollForward = $env:DOTNET_ROLL_FORWARD
    try {
        $env:DOTNET_ROLL_FORWARD = 'Major'
        & "$toolDirectory/wix.exe" extension add WixToolset.UI.wixext/4.0.6
        if ($LASTEXITCODE -ne 0) { throw 'WiX UI extension installation failed' }
        & "$toolDirectory/wix.exe" build packaging/windows.wxs -arch x64 -ext WixToolset.UI.wixext -d "ProjectRoot=$projectRoot" -o publish/MinecraftAccountManager-1.1.0-win-x64.msi
        if ($LASTEXITCODE -ne 0) { throw 'Windows installer build failed' }
    } finally { $env:DOTNET_ROLL_FORWARD = $previousRollForward }
    # Ubuntu WSL supplies Debian's package builder; no Linux system installation is performed.
    $linuxRoot = (wsl -d Ubuntu -- wslpath -a $projectRoot).Trim()
    wsl -d Ubuntu -- sh "$linuxRoot/packaging/build-deb.sh"
    if ($LASTEXITCODE -ne 0) { throw 'Debian package build failed' }
} finally { Pop-Location }
