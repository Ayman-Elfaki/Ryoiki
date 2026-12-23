# Packs the libraries and builds a project that knows nothing but the packages.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$packages = Join-Path $root 'artifacts/packages'
$consumer = Join-Path $root 'tests/PackageConsumer'

function Invoke-Checked([string] $What, [scriptblock] $Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed." }
}

Get-ChildItem $packages, (Join-Path $root 'artifacts/consumer') -Filter 'ryoiki*' -ErrorAction SilentlyContinue |
    Remove-Item -Recurse -Force

# These are built first because their output is packed as files.
foreach ($project in 'Ryoiki.Generators', 'Ryoiki.CodeFixes') {
    Invoke-Checked "Building $project" { dotnet build "$root/src/$project" -c Release -v q --nologo }
}
foreach ($project in 'Ryoiki', 'Ryoiki.EntityFrameworkCore', 'Ryoiki.AspNetCore', 'Ryoiki.Testing') {
    Invoke-Checked "Packing $project" { dotnet pack "$root/src/$project" -c Release -o $packages -v q --nologo }
}

$archive = [IO.Compression.ZipFile]::OpenRead((Get-Item "$packages/Ryoiki.0.*.nupkg").FullName)
try { $packed = $archive.Entries.FullName } finally { $archive.Dispose() }
foreach ($name in 'Ryoiki.Generators', 'Ryoiki.CodeFixes') {
    if ($packed -notcontains "analyzers/dotnet/cs/$name.dll") { throw "The package Ryoiki lacks $name." }
}

Invoke-Checked 'Restoring the consumer' { dotnet restore $consumer --force --no-http-cache -v q }
$output = dotnet build $consumer --no-restore -v q --nologo -p:DefineConstants=ILLEGAL -p:OutDir="$root/artifacts/illegal/" 2>&1 | Out-String
foreach ($id in 'RYK001', 'CS8509') {
    if ($output -notmatch "error $id") { throw "The packages did not reject illegal code with $id.`n$output" }
}
Write-Host 'Illegal code is rejected.'

Invoke-Checked 'Running the consumer' { dotnet run --project $consumer --no-restore --no-launch-profile }
