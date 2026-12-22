<#
.SYNOPSIS
Builds a playground for Loaf and opens Loaf on it: a crumbd on loopback with a //Game depot, two people with some
history between them, and work in progress (edits, a lock, an add, a hijacked file, a numbered change, a shelf).

.DESCRIPTION
Everything lives under Build/Demo. The CLI and Loaf both use Build/Demo/Config through CRUMB_CONFIG_FOLDER, so the
real Crumb credentials are never read or written. Run it again to reopen Loaf on the same playground; -Reset starts
over. To act as an agent would, run crumb in Build/Demo/ada-main with that CRUMB_CONFIG_FOLDER and watch Loaf follow.

.EXAMPLE
./Scripts/Demo.ps1
./Scripts/Demo.ps1 -Reset
#>
param(
	[int]$Port = 27861,
	[switch]$Reset,
	[switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$loaf = Split-Path $PSScriptRoot -Parent
$demo = Join-Path $loaf 'Build/Demo'
$config = Join-Path $demo 'Config'
$bobConfig = Join-Path $demo 'BobConfig'
$serverRoot = Join-Path $demo 'ServerRoot'
$server = "localhost:$Port"

$crumb = Get-ChildItem (Join-Path $loaf 'Build/Core') -Recurse -Filter crumb.exe -ErrorAction SilentlyContinue | Select-Object -First 1
$crumbd = Get-ChildItem (Join-Path $loaf 'Build/Core') -Recurse -Filter crumbd.exe -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $crumb -or -not $crumbd) { throw 'crumb.exe and crumbd.exe are not built: run ./build.ps1 -Tools first.' }
$crumb = $crumb.FullName
$crumbd = $crumbd.FullName

function Stop-DemoServer
{
	$pidFile = Join-Path $demo 'crumbd.pid'
	if (Test-Path $pidFile)
	{
		$id = [int](Get-Content $pidFile)
		Get-Process -Id $id -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -eq 'crumbd' } | Stop-Process -Force
		Remove-Item $pidFile
	}
}

function Start-DemoServer
{
	$pidFile = Join-Path $demo 'crumbd.pid'
	if (Test-Path $pidFile)
	{
		$running = Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -eq 'crumbd' }
		if ($running) { return }
	}

	$process = Start-Process $crumbd -ArgumentList 'serve', '-Root', "`"$serverRoot`"", '-Port', $Port -WindowStyle Hidden -PassThru `
		-RedirectStandardOutput (Join-Path $demo 'crumbd.log') -RedirectStandardError (Join-Path $demo 'crumbd.err')
	Set-Content $pidFile $process.Id
	Start-Sleep -Milliseconds 600
}

# Runs crumb in a folder as one person, failing loudly.
function Invoke-Crumb([string]$folder, [string]$as, [string[]]$arguments)
{
	$previous = $env:CRUMB_CONFIG_FOLDER
	$env:CRUMB_CONFIG_FOLDER = if ($as -eq 'bob') { $bobConfig } else { $config }
	Push-Location $folder
	try
	{
		$output = & $crumb @arguments 2>&1
		if ($LASTEXITCODE) { throw "crumb $($arguments -join ' ') failed in ${folder}:`n$output" }
		return $output
	}
	finally
	{
		Pop-Location
		$env:CRUMB_CONFIG_FOLDER = $previous
	}
}

function Write-Text([string]$path, [string]$text)
{
	New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
	if (Test-Path $path) { Set-ItemProperty $path -Name IsReadOnly -Value $false }
	[IO.File]::WriteAllText($path, $text.Replace("`r`n", "`n"))
}

function Write-Bytes([string]$path, [int]$size, [int]$seed)
{
	New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
	$bytes = New-Object byte[] $size
	(New-Object Random $seed).NextBytes($bytes)
	[IO.File]::WriteAllBytes($path, $bytes)
}

if ($Reset)
{
	Stop-DemoServer
	if (Test-Path $demo)
	{
		Get-ChildItem $demo -Recurse -File | ForEach-Object { $_.IsReadOnly = $false }
		Remove-Item $demo -Recurse -Force
	}
}

if (-not (Test-Path (Join-Path $serverRoot 'Meta')))
{
	New-Item -ItemType Directory -Force $demo, $config, $bobConfig | Out-Null

	Write-Host 'Making the server, the //Game depot and two people…'
	$adaToken = (& $crumbd init -Root $serverRoot | Select-Object -Last 1).Trim()
	& $crumbd depot create Game -Root $serverRoot | Out-Null
	& $crumbd user create bob -Root $serverRoot | Out-Null
	$bobToken = (& $crumbd user token bob -Root $serverRoot | Select-Object -Last 1).Trim()
	Start-DemoServer

	$ada = Join-Path $demo 'ada-main'
	$adaArt = Join-Path $demo 'ada-art'
	$bob = Join-Path $demo 'bob-main'
	New-Item -ItemType Directory -Force $ada, $adaArt, $bob | Out-Null

	Invoke-Crumb $demo 'ada' @('login', '-Server', $server, '-Token', $adaToken) | Out-Null
	Invoke-Crumb $demo 'bob' @('login', '-Server', $server, '-Token', $bobToken) | Out-Null
	Invoke-Crumb $ada 'ada' @('workspace', 'create', 'ada-main', '-Stream', '//Game/Main', '-Server', $server) | Out-Null
	Invoke-Crumb $adaArt 'ada' @('workspace', 'create', 'ada-art', '-Stream', '//Game/Main', '-Server', $server) | Out-Null
	Invoke-Crumb $bob 'bob' @('workspace', 'create', 'bob-main', '-Stream', '//Game/Main', '-Server', $server) | Out-Null

	Write-Host 'Writing some history…'
	Write-Text "$ada/README.md" "# Lantern`n`nA small game about carrying light through the dark.`n"
	Write-Text "$ada/Source/Game.cpp" "#include `"Game.hpp`"`n`nint main()`n{`n`tGame game;`n`tgame.Run();`n`treturn 0;`n}`n"
	Write-Text "$ada/Source/Game.hpp" "#pragma once`n`nclass Game`n{`npublic:`n`tvoid Run();`n`nprivate:`n`tfloat mFrameTime = 1.0f / 60.0f;`n};`n"
	Write-Text "$ada/Source/Player.cpp" "#include `"Player.hpp`"`n`nvoid Player::Update(float dt)`n{`n`tmPosition += mVelocity * dt;`n}`n`nvoid Player::Jump()`n{`n`tmVelocity.Y = 7.5f;`n}`n"
	Write-Text "$ada/Source/Player.hpp" "#pragma once`n`n#include `"Math.hpp`"`n`nclass Player`n{`npublic:`n`tvoid Update(float dt);`n`tvoid Jump();`n`nprivate:`n`tVector2 mPosition;`n`tVector2 mVelocity;`n};`n"
	Write-Text "$ada/Config/Game.cdf" "Window {`n`tWidth = 1920`n`tHeight = 1080`n`tVSync = true`n}`n"
	Write-Bytes "$ada/Content/Textures/Lantern.png" 180000 1
	Write-Bytes "$ada/Content/Maps/Cavern.map" 420000 2
	Invoke-Crumb $ada 'ada' @('add', '.') | Out-Null
	Invoke-Crumb $ada 'ada' @('submit', '-Description', "Start Lantern`n`nThe game loop, the player and the first cavern.") | Out-Null

	Invoke-Crumb $ada 'ada' @('checkout', 'Source/Player.cpp') | Out-Null
	Write-Text "$ada/Source/Player.cpp" "#include `"Player.hpp`"`n`nvoid Player::Update(float dt)`n{`n`tmVelocity.Y -= kGravity * dt;`n`tmPosition += mVelocity * dt;`n}`n`nvoid Player::Jump()`n{`n`tif (mbGrounded)`n`t{`n`t`tmVelocity.Y = 7.5f;`n`t}`n}`n"
	Invoke-Crumb $ada 'ada' @('submit', '-Description', 'Give the player gravity, and jump only from the ground') | Out-Null

	Invoke-Crumb $bob 'bob' @('sync') | Out-Null
	Invoke-Crumb $bob 'bob' @('checkout', 'Source/Game.hpp') | Out-Null
	Write-Text "$bob/Source/Game.hpp" "#pragma once`n`nclass Game`n{`npublic:`n`tvoid Run();`n`nprivate:`n`tfloat mFrameTime = 1.0f / 120.0f;`n`tbool mbPaused = false;`n};`n"
	Invoke-Crumb $bob 'bob' @('submit', '-Description', "Run at 120 Hz and add pause`n`nThe cavern felt sluggish at 60.") | Out-Null

	Invoke-Crumb $ada 'ada' @('sync') | Out-Null
	Write-Bytes "$ada/Content/Audio/Jump.wav" 64000 3
	Invoke-Crumb $ada 'ada' @('add', 'Content/Audio/Jump.wav') | Out-Null
	Invoke-Crumb $ada 'ada' @('submit', '-Description', 'Add the jump sound') | Out-Null
	Invoke-Crumb $adaArt 'ada' @('sync') | Out-Null

	Write-Host 'Leaving work in progress…'
	Invoke-Crumb $bob 'bob' @('sync') | Out-Null
	Invoke-Crumb $bob 'bob' @('checkout', 'Content/Maps/Cavern.map') | Out-Null
	Invoke-Crumb $bob 'bob' @('checkout', 'Config/Game.cdf') | Out-Null
	Invoke-Crumb $bob 'bob' @('checkout', 'Source/Game.cpp') | Out-Null
	Write-Text "$bob/Source/Game.cpp" "#include `"Game.hpp`"`n`nint main(int argc, char** argv)`n{`n`tGame game;`n`tgame.Load(argc > 1 ? argv[1] : `"Cavern`");`n`tgame.Run();`n`treturn 0;`n}`n"
	Invoke-Crumb $bob 'bob' @('shelve', 'Source/Game.cpp', '-Revert', '-Description', "Pick the map on the command line`n`nHave a look, ada?") | Out-Null

	Invoke-Crumb $ada 'ada' @('checkout', 'Source/Player.hpp') | Out-Null
	Write-Text "$ada/Source/Player.hpp" "#pragma once`n`n#include `"Math.hpp`"`n`nclass Player`n{`npublic:`n`tvoid Update(float dt);`n`tvoid Jump();`n`tvoid Dash(Vector2 direction);`n`nprivate:`n`tVector2 mPosition;`n`tVector2 mVelocity;`n`tbool mbGrounded = false;`n`tfloat mDashCooldown = 0.0f;`n};`n"
	Write-Text "$ada/Source/Dash.cpp" "#include `"Player.hpp`"`n`nvoid Player::Dash(Vector2 direction)`n{`n`tif (mDashCooldown > 0.0f)`n`t{`n`t`treturn;`n`t}`n`n`tmVelocity += direction * 14.0f;`n`tmDashCooldown = 0.8f;`n}`n"
	Invoke-Crumb $ada 'ada' @('add', 'Source/Dash.cpp') | Out-Null
	Invoke-Crumb $ada 'ada' @('checkout', 'Content/Textures/Lantern.png') | Out-Null
	$change = Invoke-Crumb $ada 'ada' @('change', 'new', '-Description', "Light falloff`n`nSofter edges on the lantern's light.")
	$numbered = [regex]::Match(($change -join ' '), 'p\d+').Value
	if ($numbered) { Invoke-Crumb $ada 'ada' @('change', 'move', 'Content/Textures/Lantern.png', '-To', $numbered) | Out-Null }
	Write-Text "$ada/README.md" "# Lantern`n`nA small game about carrying light through the dark.`n`nPress Space to jump and Shift to dash.`n"
	Write-Text "$ada/notes.txt" "Ideas: a moth that follows the light.`n"
}
else
{
	Start-DemoServer
}

$roots = @('ada-main', 'ada-art') | ForEach-Object { (Join-Path $demo $_).Replace('\', '/') }
$settingsPath = Join-Path $config 'Loaf.json'
if (-not (Test-Path $settingsPath))
{
	@{ workspaces = $roots; theme = 'dark'; lastSelection = "ws:$($roots[0])" } | ConvertTo-Json | Set-Content $settingsPath
}

Write-Host ''
Write-Host "crumbd serves $server from $serverRoot"
Write-Host "To act as an agent:  `$env:CRUMB_CONFIG_FOLDER = '$config'; cd '$($roots[0])'; & '$crumb' status"

if (-not $NoLaunch)
{
	$exe = Get-ChildItem (Join-Path $loaf 'App/bin') -Recurse -Filter Loaf.exe -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
	if (-not $exe) { throw 'Loaf is not built: run ./build.ps1 first.' }
	$env:CRUMB_CONFIG_FOLDER = $config
	Start-Process $exe.FullName
}
