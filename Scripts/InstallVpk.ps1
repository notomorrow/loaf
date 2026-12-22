<#
.SYNOPSIS
Installs vpk, Velopack's packing tool, in Build/Tools when it isn't there, and returns its path.

.DESCRIPTION
vpk writes the feed the app's Velopack package reads, so the two stay on the version Loaf.csproj has.
#>
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$velopack = ([xml](Get-Content (Join-Path $root 'App/Loaf.csproj'))).Project.ItemGroup.PackageReference |
	Where-Object Include -eq 'Velopack' | Select-Object -First 1 -ExpandProperty Version
$tools = Join-Path $root 'Build/Tools'
$vpk = Join-Path $tools $(if ($IsMacOS -or $IsLinux) { 'vpk' } else { 'vpk.exe' })
$installed = if (Test-Path $vpk) { (dotnet tool list --tool-path $tools | Select-String '^vpk\s+(\S+)').Matches.Groups[1].Value }

if ($installed -ne $velopack)
{
	if ($installed) { dotnet tool uninstall vpk --tool-path $tools | Out-Null }
	dotnet tool install vpk --version $velopack --tool-path $tools | Out-Host
	if ($LASTEXITCODE) { throw "Installing vpk $velopack failed." }
}

$vpk
