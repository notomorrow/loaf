<#
.SYNOPSIS
Builds Loaf: loafcore (C++ over Crumb.Client) and the Avalonia app, then optionally runs it.

.EXAMPLE
./build.ps1 -Run
./build.ps1 -Tools; ./Scripts/Demo.ps1
./build.ps1 -Config Shipping -Publish
#>
param(
	[ValidateSet('Debug', 'Development', 'Shipping')]
	[string]$Config = 'Development',
	[switch]$CoreOnly,
	[switch]$AppOnly,
	[switch]$Publish,
	[switch]$Run,
	# Also builds crumb.exe and crumbd.exe from the same Crumb sources, for Scripts/Demo.ps1.
	[switch]$Tools
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Enter-VisualStudioShell
{
	if (Get-Command cl.exe -ErrorAction SilentlyContinue) { return }

	$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
	if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found: install Visual Studio 2026 with the C++ workload.' }

	$vs = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
	if (-not $vs) { throw 'No Visual Studio with the C++ x64 tools was found.' }

	# The developer shell can point VCPKG_ROOT at Visual Studio's own vcpkg; keep the one that was set.
	$vcpkg = $env:VCPKG_ROOT
	Import-Module (Join-Path $vs 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll')
	Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
	if ($vcpkg) { $env:VCPKG_ROOT = $vcpkg }
}

$platform = if ($IsMacOS) { 'macos' } else { 'windows' }
$preset = @{ Debug = "$platform-debug"; Development = "$platform-dev"; Shipping = "$platform-shipping" }[$Config]
$dotnetConfig = if ($Config -eq 'Debug') { 'Debug' } else { 'Release' }

if (-not $AppOnly)
{
	if (-not $env:VCPKG_ROOT) { throw 'VCPKG_ROOT is not set; Crumb builds its dependencies with vcpkg.' }

	if (-not $IsMacOS) { Enter-VisualStudioShell }
	Push-Location (Join-Path $root 'Core')
	try
	{
		if (-not (Test-Path (Join-Path $root 'Build/Core/build.ninja')))
		{
			cmake --preset $platform
			if ($LASTEXITCODE) { throw 'Configuring loafcore failed.' }
		}

		$targets = @('loafcore')
		if ($Tools) { $targets += 'crumb', 'crumbd' }
		cmake --build --preset $preset --target @targets
		if ($LASTEXITCODE) { throw 'Building loafcore failed.' }
	}
	finally { Pop-Location }
}

if ($CoreOnly) { return }

# A MSBuildSdksPath left behind by an uninstalled SDK stops dotnet from finding Microsoft.NET.Sdk.
if ($env:MSBuildSdksPath -and -not (Test-Path $env:MSBuildSdksPath)) { Remove-Item Env:MSBuildSdksPath }

$project = Join-Path $root 'App/Loaf.csproj'
if ($Publish)
{
	$runtime = if ($IsMacOS) { if ((uname -m) -eq 'arm64') { 'osx-arm64' } else { 'osx-x64' } } else { 'win-x64' }
	dotnet publish $project -c Release -r $runtime -p:LoafCoreConfig=$Config -o (Join-Path $root 'Build/Publish')
}
else
{
	dotnet build $project -c $dotnetConfig -p:LoafCoreConfig=$Config
}
if ($LASTEXITCODE) { throw 'Building the app failed.' }

if ($Run)
{
	$folder = if ($Publish) { 'Build/Publish' } else { "App/bin/$dotnetConfig/net10.0" }
	$exe = if ($IsMacOS) { 'Loaf' } else { 'Loaf.exe' }
	Start-Process (Join-Path $root "$folder/$exe")
}
