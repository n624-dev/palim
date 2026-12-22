param(
    [Parameter(Mandatory)][string]$Version,
    [string]$OutputDir = 'artifacts/release'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(-dev\.(\d+))?$') { throw 'Use a version such as 0.1.0 or 0.1.0-dev.1.' }
$fileVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).$(if ($Matches.ContainsKey(5)) { $Matches[5] } else { 0 })"
$root = Split-Path $PSScriptRoot
$compiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Inno Setup 6 is required.' }
$output = [IO.Path]::GetFullPath($OutputDir, $root)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$dotnetRoot = Split-Path (Get-Command dotnet).Source

foreach ($arch in 'x64', 'arm64') {
    $payload = Join-Path $root "artifacts/publish-$arch"
    if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Recurse -Force }
    dotnet publish (Join-Path $root 'src/Palim.App/Palim.App.csproj') --configuration Release --runtime "win-$arch" --self-contained true `
        "-p:Platform=$(if ($arch -eq 'arm64') { 'ARM64' } else { 'x64' })" -p:Version=$Version -p:FileVersion=$fileVersion -p:DebugType=None -p:DebugSymbols=false --output $payload
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $arch." }
    dotnet publish (Join-Path $root 'src/Palim.Cli/Palim.Cli.csproj') --configuration Release --runtime "win-$arch" --self-contained true `
        -p:Version=$Version -p:FileVersion=$fileVersion -p:DebugType=None -p:DebugSymbols=false --output $payload
    if ($LASTEXITCODE -ne 0) { throw "CLI publish failed for $arch." }
    foreach ($required in 'Palim.exe', 'palim-cli.exe', 'coreclr.dll', 'Microsoft.ui.xaml.dll', 'Palim.pri', 'App.xbf', 'app.ico', 'tray-ok.ico', 'tray-copy.ico', 'tray-pause.ico', 'tray-warn.ico') {
        if (-not (Test-Path -LiteralPath (Join-Path $payload $required))) { throw "The $arch payload is missing $required." }
    }
    # Notices for the bundled .NET runtime and the installer engine.
    $licenses = New-Item -ItemType Directory -Path (Join-Path $payload 'Licenses') -Force
    foreach ($notice in 'LICENSE.txt', 'ThirdPartyNotices.txt') {
        Copy-Item -LiteralPath (Join-Path $dotnetRoot $notice) -Destination (Join-Path $licenses "dotnet-$notice")
    }
    # The package version comes from the project file, so a dependency update needs no change here.
    [xml]$project = Get-Content -LiteralPath (Join-Path $root 'src/Palim.App/Palim.App.csproj') -Raw
    $winui = $project.SelectSingleNode("//PackageReference[@Include='Microsoft.WindowsAppSDK.WinUI']").Version
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
    $sdk = Join-Path $packages "microsoft.windowsappsdk.winui/$winui"
    Copy-Item -LiteralPath (Join-Path $sdk 'license.txt') -Destination (Join-Path $licenses 'WindowsAppSDK-license.txt')
    Copy-Item -LiteralPath (Join-Path $sdk 'NOTICE.txt') -Destination (Join-Path $licenses 'WindowsAppSDK-NOTICE.txt')
    Copy-Item -LiteralPath (Join-Path (Split-Path $compiler) 'license.txt') -Destination (Join-Path $licenses 'InnoSetup.txt')
    Copy-Item -LiteralPath (Join-Path $root 'packaging/MaterialSymbols-license.txt') -Destination $licenses
    & $compiler "/DAppVersion=$Version" "/DTargetArch=$arch" "/DPublishDir=$payload" "/DOutputDir=$output" (Join-Path $root 'packaging/palim.iss')
    if ($LASTEXITCODE -ne 0) { throw "Installer compilation failed for $arch." }
    Compress-Archive -Path (Join-Path $payload '*') -DestinationPath (Join-Path $output "palim-$Version-$arch.zip") -Force
}
Get-ChildItem -LiteralPath $output -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
} | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ascii
