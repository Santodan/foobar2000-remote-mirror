param([string]$Toolset, [switch]$NoRestore)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio C++ Build Tools are required.' }
$vsPath = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vsPath) { throw 'Install the Visual Studio Desktop development with C++ workload.' }
$msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
if (!$Toolset) { $version = & $vswhere -latest -products '*' -property installationVersion; if ([version]$version -ge [version]'18.0') { $Toolset = 'v145' } else { $Toolset = 'v143' } }
Push-Location $projectRoot
try {
    New-Item -ItemType Directory -Force dist,build\package | Out-Null
    if (!(Test-Path -LiteralPath 'vendor\foobar2000\SDK\foobar2000.h')) { throw 'The official foobar2000 SDK must be extracted under vendor/.' }
    & $msbuild component\foo_remote_mirror.vcxproj /p:Configuration=Release /p:Platform=Win32 "/p:PlatformToolset=$Toolset" /m /v:minimal /nologo
    if ($LASTEXITCODE) { throw 'Native component build failed.' }
    & $msbuild component\input_test.vcxproj /p:Configuration=Release /p:Platform=Win32 "/p:PlatformToolset=$Toolset" /m /v:minimal /nologo
    if ($LASTEXITCODE) { throw 'Native input test bridge build failed.' }
    $publishArgs = @('publish','helper\RemoteMirror.csproj','-c','Release','-r','win-x86','--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-o','dist','--nologo')
    if ($NoRestore) { $publishArgs += '--no-restore' }
    & dotnet @publishArgs
    if ($LASTEXITCODE) { throw 'Helper publish failed.' }
    $stage = Join-Path $projectRoot 'build\package'
    Copy-Item -LiteralPath dist\foo_remote_mirror.dll,dist\RemoteMirror.exe,README.md -Destination $stage
    Copy-Item -LiteralPath vendor\sdk-license.txt -Destination (Join-Path $stage 'foobar2000-SDK-license.txt')
    $nugetRoot = $env:NUGET_PACKAGES
    if (!$nugetRoot) { $nugetRoot = Join-Path $env:USERPROFILE '.nuget\packages' }
    $assets = Get-Content helper\obj\project.assets.json -Raw | ConvertFrom-Json
    $dependencies = $assets.project.frameworks.PSObject.Properties.Value | ForEach-Object { $_.downloadDependencies }
    $runtimeDependency = $dependencies | Where-Object { $_.name -eq 'Microsoft.NETCore.App.Runtime.win-x86' } | Select-Object -First 1
    $desktopDependency = $dependencies | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App.Runtime.win-x86' } | Select-Object -First 1
    if (!$runtimeDependency -or !$desktopDependency) { throw 'Cannot locate runtime license versions in restored assets.' }
    $runtime = $runtimeDependency.name + '/' + $runtimeDependency.version.Split(',')[0].Trim('[',']',' ')
    $desktop = $desktopDependency.name + '/' + $desktopDependency.version.Split(',')[0].Trim('[',']',' ')
    Copy-Item -LiteralPath (Join-Path $nugetRoot ($runtime.ToLowerInvariant() + '/LICENSE.TXT')) -Destination (Join-Path $stage 'dotnet-license.txt')
    Copy-Item -LiteralPath (Join-Path $nugetRoot ($runtime.ToLowerInvariant() + '/THIRD-PARTY-NOTICES.TXT')) -Destination (Join-Path $stage 'dotnet-third-party-notices.txt')
    Copy-Item -LiteralPath (Join-Path $nugetRoot ($desktop.ToLowerInvariant() + '/LICENSE')) -Destination (Join-Path $stage 'windowsdesktop-license.txt')
    $files = 'foo_remote_mirror.dll','RemoteMirror.exe','README.md','foobar2000-SDK-license.txt','dotnet-license.txt','dotnet-third-party-notices.txt','windowsdesktop-license.txt' | ForEach-Object { Join-Path $stage $_ }
    Compress-Archive -LiteralPath $files -DestinationPath build\foo_remote_mirror.zip -Force
    Copy-Item -LiteralPath build\foo_remote_mirror.zip -Destination dist\foo_remote_mirror-1.0.0.fb2k-component -Force
    Write-Output "Created: $(Join-Path $projectRoot 'dist\foo_remote_mirror-1.0.0.fb2k-component')"
} finally { Pop-Location }
