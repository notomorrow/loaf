<#
.SYNOPSIS
Packs Loaf as a Velopack release: the installer, a zip to run without one, the full package, a delta from the release
before it when that one is in the output folder, and the feed files installed copies read to find updates.

.DESCRIPTION
Builds loafcore, publishes the app with .NET inside it and the version given, and runs vpk pack. It packs for the system
it runs on: Setup.exe on Windows, Loaf.app and a .pkg that installs it on a Mac. The release workflow runs this on each
tag; run it here to try an install or an update without GitHub.

.EXAMPLE
./Scripts/Pack.ps1 -Version 0.2.0

.EXAMPLE
# A local feed to try updating against: pack 0.0.1, install it, pack 0.0.2 to the same folder.
./Scripts/Pack.ps1 -Version 0.0.1 -PackId LoafTest -Feed C:\LoafFeed -Output C:\LoafFeed -NoShortcuts
#>
param(
	[Parameter(Mandatory)]
	[string]$Version,
	[string]$PackId = 'Loaf',
	[string]$Output = (Join-Path $PSScriptRoot '../Build/Releases'),
	# Where installed copies look for updates. Empty keeps LoafUpdateFeed from Loaf.csproj.
	[string]$Feed = '',
	[ValidateSet('Development', 'Shipping')]
	[string]$Config = 'Shipping',
	# Packs loafcore as it's already built, without the C++ build.
	[switch]$SkipCore,
	# No desktop or Start menu shortcuts, for trying an install out on Windows.
	[switch]$NoShortcuts,
	# A GitHub repository whose newest release is fetched first, so the pack has a delta from it. Uses GITHUB_TOKEN.
	[string]$PreviousFrom = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')
{
	throw "'$Version' isn't a SemVer version such as 1.2.0 or 1.2.0-ci.7."
}

if (-not $SkipCore)
{
	& (Join-Path $root 'build.ps1') -Config $Config -CoreOnly
}

# A MSBuildSdksPath left behind by an uninstalled SDK stops dotnet from finding Microsoft.NET.Sdk.
if ($env:MSBuildSdksPath -and -not (Test-Path $env:MSBuildSdksPath)) { Remove-Item Env:MSBuildSdksPath }

$project = Join-Path $root 'App/Loaf.csproj'
$publish = Join-Path $root 'Build/Publish'
$runtime = if ($IsMacOS) { if ((uname -m) -eq 'arm64') { 'osx-arm64' } else { 'osx-x64' } } else { 'win-x64' }
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

$properties = @("-p:LoafCoreConfig=$Config", "-p:Version=$Version")
if ($Feed) { $properties += "-p:LoafUpdateFeed=$Feed" }

dotnet publish $project -c Release -r $runtime @properties -o $publish
if ($LASTEXITCODE) { throw 'Publishing the app failed.' }

$core, $dotnet = if ($IsMacOS) { 'libloafcore.dylib', 'libcoreclr.dylib' } else { 'loafcore.dll', 'coreclr.dll' }

if (-not (Test-Path (Join-Path $publish $core)))
{
	throw "$core isn't in the published app. Build it with: ./build.ps1 -Config $Config -CoreOnly"
}

if (-not (Test-Path (Join-Path $publish $dotnet)))
{
	throw "$dotnet isn't in the published app, so it would only run where .NET is installed."
}

$vpk = & (Join-Path $PSScriptRoot 'InstallVpk.ps1')
New-Item -ItemType Directory -Force $Output | Out-Null

if ($PreviousFrom)
{
	$download = @('download', 'github', '--repoUrl', $PreviousFrom, '--outputDir', $Output)
	if ($env:GITHUB_TOKEN) { $download += '--token', $env:GITHUB_TOKEN }

	& $vpk @download
	if ($LASTEXITCODE) { Write-Warning "No earlier release came from $PreviousFrom, so this one has no delta." }
}

$arguments = @(
	'pack',
	'--packId', $PackId,
	'--packVersion', $Version,
	'--packDir', $publish,
	'--runtime', $runtime,
	'--packTitle', $PackId,
	'--packAuthors', 'notomorrow',
	'--outputDir', $Output)

if ($IsMacOS)
{
	$plist = Join-Path $root 'Build/Info.plist'
	(Get-Content (Join-Path $root 'App/MacOS/Info.plist') -Raw).Replace('{Name}', $PackId).Replace('{Version}', ($Version -split '-')[0]) |
		Set-Content $plist

	# Signed with no certificate, as "-" says, which Apple's own processors need to run it at all.
	$arguments += '--mainExe', 'Loaf', '--icon', (Join-Path $root 'App/MacOS/Loaf.icns'), '--plist', $plist, '--signAppIdentity=-'
}
else
{
	$arguments += '--mainExe', 'Loaf.exe', '--icon', (Join-Path $root 'App/Assets/Loaf.ico')
	if ($NoShortcuts) { $arguments += '--shortcuts', 'None' }
}

& $vpk @arguments
if ($LASTEXITCODE) { throw 'vpk pack failed.' }

Write-Host "Packed $PackId $Version in $((Resolve-Path $Output).Path)"
