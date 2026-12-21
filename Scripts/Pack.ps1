<#
.SYNOPSIS
Packs Loaf as a Velopack release: Setup.exe, the full package, a delta from the release before it when that one is in
the output folder, and the feed files installed copies read to find updates.

.DESCRIPTION
Builds loafcore, publishes the app self-contained for win-x64 with the version given, and runs vpk pack. The release
workflow runs this on each tag; run it here to try an install or an update without GitHub.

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
	[string]$Output = (Join-Path $PSScriptRoot '..\Build\Releases'),
	# Where installed copies look for updates. Empty keeps LoafUpdateFeed from Loaf.csproj.
	[string]$Feed = '',
	[ValidateSet('Development', 'Shipping')]
	[string]$Config = 'Shipping',
	# Packs loafcore as it's already built, without the C++ build.
	[switch]$SkipCore,
	# No desktop or Start menu shortcuts, for trying an install out.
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

$project = Join-Path $root 'App\Loaf.csproj'
$publish = Join-Path $root 'Build\Publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

$properties = @("-p:LoafCoreConfig=$Config", "-p:Version=$Version")
if ($Feed) { $properties += "-p:LoafUpdateFeed=$Feed" }

dotnet publish $project -c Release -r win-x64 --self-contained @properties -o $publish
if ($LASTEXITCODE) { throw 'Publishing the app failed.' }

if (-not (Test-Path (Join-Path $publish 'loafcore.dll')))
{
	throw "loafcore.dll isn't in the published app. Build it with: ./build.ps1 -Config $Config -CoreOnly"
}

# vpk writes the feed the app's Velopack package reads, so the two stay on one version.
$velopack = ([xml](Get-Content $project)).Project.ItemGroup.PackageReference |
	Where-Object Include -eq 'Velopack' | Select-Object -First 1 -ExpandProperty Version
$tools = Join-Path $root 'Build\Tools'
$vpk = Join-Path $tools 'vpk.exe'
$installed = if (Test-Path $vpk) { (dotnet tool list --tool-path $tools | Select-String '^vpk\s+(\S+)').Matches.Groups[1].Value }

if ($installed -ne $velopack)
{
	if ($installed) { dotnet tool uninstall vpk --tool-path $tools | Out-Null }
	dotnet tool install vpk --version $velopack --tool-path $tools
	if ($LASTEXITCODE) { throw "Installing vpk $velopack failed." }
}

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
	'--runtime', 'win-x64',
	'--mainExe', 'Loaf.exe',
	'--packTitle', $PackId,
	'--icon', (Join-Path $root 'App\Assets\Loaf.ico'),
	'--packAuthors', 'notomorrow',
	'--outputDir', $Output)

if ($NoShortcuts) { $arguments += '--shortcuts', 'None' }

& $vpk @arguments
if ($LASTEXITCODE) { throw 'vpk pack failed.' }

Write-Host "Packed $PackId $Version in $((Resolve-Path $Output).Path)"
