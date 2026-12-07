# Builds Stipple from its own repo (..\Stipple) and puts both kinds into Bundled\, which MacShell.exe carries:
#   Stipple.exe       the normal one
#   StippleAbove.exe  the UI Access one, for PCs that have it in Program Files (covers the Start menu)
# Raise <Version> in Stipple.csproj first: MacShell only replaces copies older than the bundled version.
param([string]$Stipple = (Join-Path $PSScriptRoot '..\..\Stipple'))
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot '..\Bundled'
New-Item -ItemType Directory -Force $out | Out-Null
$common = '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-p:PublishSingleFile=true', '-p:DebugType=none', '-nologo', '-v', 'q'
Push-Location $Stipple
try {
    dotnet publish Stipple.csproj @common -p:ApplicationManifest=app.uiaccess.manifest -p:OutputPath=bin\uiaccess\ -p:IntermediateOutputPath=obj\uiaccess\ -o publish-uiaccess
    if ($LASTEXITCODE) { throw 'UI Access build failed' }
    dotnet publish Stipple.csproj @common -o publish
    if ($LASTEXITCODE) { throw 'build failed' }
    $version = ([xml](Get-Content Stipple.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    Copy-Item publish\Stipple.exe (Join-Path $out 'Stipple.exe') -Force
    Copy-Item publish-uiaccess\Stipple.exe (Join-Path $out 'StippleAbove.exe') -Force
} finally { Pop-Location }
[IO.File]::WriteAllText((Join-Path (Resolve-Path $out) 'version.txt'), $version)
"Bundled Stipple $version"
