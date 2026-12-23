param(
    [Parameter(Mandatory)][string]$Version,
    [ValidateSet('x64', 'arm64')][string]$Arch = 'x64',
    [string]$OutputDir = 'artifacts/release'
)
# Installs, updates, moves and uninstalls one build. It changes the current user's registry,
# so it runs only on a disposable CI runner.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:CI -ne 'true') { throw 'Run this only on a CI runner.' }
$root = Split-Path $PSScriptRoot
$setup = Join-Path ([IO.Path]::GetFullPath($OutputDir, $root)) "palim-$Version-$Arch-Setup.exe"
$work = Join-Path $env:RUNNER_TEMP ('installer-test-' + [guid]::NewGuid().ToString('N'))
$first = Join-Path $work 'first install'
$second = Join-Path $work 'second install'
$exeName = 'Palim.exe'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E2B5C1A-4F0D-4B7E-9C57-2A6D0E3F8B41}_is1'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Palim.lnk'
$data = Join-Path $env:LOCALAPPDATA 'Palim'

function Startup { (Get-ItemProperty -LiteralPath $runKey -ErrorAction SilentlyContinue).PSObject.Properties['Palim']?.Value }
function Command([string]$Directory) { "`"$Directory\$exeName`" --background" }
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Run([string]$Path, [string[]]$Arguments) {
    $process = Start-Process -FilePath $Path -ArgumentList $Arguments -PassThru
    if (-not $process.WaitForExit(180000)) { throw "Timed out: $Path" }
    Assert ($process.ExitCode -eq 0) "Exit code $($process.ExitCode): $Path"
}
function Install([string]$Directory) { Run $setup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/RESTARTEXITCODE=3010', '/SP-', "/DIR=`"$Directory`"", "/LOG=`"$work\setup.log`"") }
function Start-Resident([string]$Directory) {
    $process = Start-Process -FilePath "$Directory\$exeName" -ArgumentList '--background' -PassThru
    Start-Sleep -Seconds 5
    Assert (-not $process.HasExited) 'The installed app did not stay running.'
    return $process
}

Assert ($null -eq (Startup)) 'A startup registration already exists.'
Assert (-not (Test-Path -LiteralPath $uninstallKey)) 'The app is already installed.'
New-Item -ItemType Directory -Path $work -Force | Out-Null
New-Item -ItemType Directory -Path $data -Force | Out-Null
$marker = Join-Path $data 'installer-test-marker.txt'
Set-Content -LiteralPath $marker -Value 'keep'

# Startup that was turned on from a folder outside the installer.
if (-not (Test-Path -LiteralPath $runKey)) { New-Item -Path $runKey -Force | Out-Null }
New-ItemProperty -LiteralPath $runKey -Name Palim -Value (Command "$work\portable") -PropertyType String -Force | Out-Null
Install $first
Assert (Test-Path -LiteralPath "$first\$exeName") 'The executable was not installed.'
Assert (Test-Path -LiteralPath $shortcut) 'The start menu shortcut is missing.'
Assert ((Startup) -eq (Command $first)) 'Startup was not moved to the installed app.'

# Reinstall over a running app.
$running = Start-Resident $first
Run "$first\palim-cli.exe" @('status', '--json')
Install $first
Assert ($running.WaitForExit(10000)) 'Reinstall did not close the running app.'

# Reinstall while an AI tool keeps the command line's MCP server open. It gets its own hidden console:
# closing it must not reach this script. A pending restart would end setup with 3010.
$running = Start-Resident $first
$info = [Diagnostics.ProcessStartInfo]::new("$first\palim-cli.exe", 'mcp')
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$mcp = [Diagnostics.Process]::Start($info)
$mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"ping"}')
Assert ($mcp.StandardOutput.ReadLine() -match '"result"') 'The MCP server did not answer.'
Install $first
Assert ($running.WaitForExit(10000)) 'Reinstall beside an MCP server did not close the running app.'
Assert ($mcp.WaitForExit(10000)) 'The MCP server still runs from the replaced files.'
Run "$first\palim-cli.exe" @('status', '--json')

# Move to another folder while running.
$running = Start-Resident $first
$unrelated = "$first\unrelated.txt"
Set-Content -LiteralPath $unrelated -Value 'not ours'
Install $second
Assert ($running.WaitForExit(10000)) 'Moving did not close the running app.'
Assert (-not (Test-Path -LiteralPath "$first\$exeName")) 'The previous executable remains.'
Assert (Test-Path -LiteralPath $unrelated) 'An unrelated file was removed.'
Assert ((Startup) -eq (Command $second)) 'Startup did not follow the new folder.'

# Uninstall while running.
$running = Start-Resident $second
$uninstaller = (Get-ItemProperty -LiteralPath $uninstallKey).UninstallString.Trim('"')
Run $uninstaller @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
Assert ($running.WaitForExit(10000)) 'Uninstall did not close the running app.'
for ($i = 0; $i -lt 60 -and (Test-Path -LiteralPath $uninstallKey); $i++) { Start-Sleep -Milliseconds 500 }
Assert (-not (Test-Path -LiteralPath $uninstallKey)) 'The uninstall registration remains.'
Assert (-not (Test-Path -LiteralPath "$second\$exeName")) 'The executable remains after uninstall.'
Assert (-not (Test-Path -LiteralPath $shortcut)) 'The shortcut remains after uninstall.'
Assert ($null -eq (Startup)) 'Startup registration remains after uninstall.'
Assert (Test-Path -LiteralPath $marker) 'Uninstall removed user data.'
Write-Output 'Verified install, reinstall, reinstall beside an MCP server, folder move, startup migration and uninstall with a running app.'
