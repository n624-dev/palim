# Runs each named check of the Windows test driver, and fails at the end if any of them failed.
$failed = @()
foreach ($check in $args) {
    $words = $check -split ' '
    dotnet run --no-build -c Release --project scripts/ci/Windows.csproj -- @words
    if ($LASTEXITCODE) { $failed += $check }
}
if ($failed) { throw "Failed: $($failed -join ', ')" }
