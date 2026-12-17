[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9]+(?:\.[0-9]+){3}\z')]
    [string] $ExpectedVersion,
    [switch] $InstallDalamud
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($InstallDalamud) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
        throw '-InstallDalamud requires a GitHub-hosted Windows runner.'
    }
    $archive = Join-Path $env:RUNNER_TEMP 'dalamud.zip'
    $hooks = Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev'
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -Uri 'https://goatcorp.github.io/dalamud-distrib/latest.zip' -OutFile $archive
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $hooks)
}

$root = (Get-Location).ProviderPath
if ($root -match '[,;=%]') {
    throw 'Checkout path contains an MSBuild or PathMap delimiter.'
}
$package = Join-Path $root 'WrathCombo/bin/Release/WrathCombo/latest.zip'
# Do not accept a stale archive if the packaging target stops running.
if (Test-Path -LiteralPath $package -PathType Leaf) {
    Remove-Item -LiteralPath $package
}
dotnet build WrathCombo/WrathCombo.csproj -c Release -p:Platform=x64 `
    -p:GeneratePackageOnBuild=false -p:ContinuousIntegrationBuild=true `
    -p:DebugType=None -p:DebugSymbols=false "-p:PathMap=$root=/_/src"
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)." }

$api = (Get-Content -LiteralPath 'WrathCombo/WrathCombo.json' -Raw | ConvertFrom-Json).DalamudApiLevel
if ($api -isnot [long] -or $api -lt 15) { throw "Invalid source Dalamud API level: $api" }

$zip = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $files = @{}
    foreach ($entry in $zip.Entries) {
        $path = $entry.FullName.Replace('\', '/')
        if ($path -match '(^/|:|//|(?:^|/)\.{1,2}(?:/|$)|[. ](?:/|$))' -or $files.ContainsKey($path)) {
            throw "Unsafe or duplicate ZIP entry: $path"
        }
        $files[$path] = $entry
    }
    $required = @(
        'WrathCombo.json', 'WrathCombo.dll', 'WrathCombo.deps.json', 'WrathCombo.API.dll',
        'ECommons.dll', 'PunishLib.dll', 'images/wrathcombo.png', 'System.Speech.dll',
        'runtimes/win/lib/net10.0/System.Speech.dll'
    )
    foreach ($path in $required) {
        if (!$files.ContainsKey($path) -or !$files[$path].Length -or $files[$path].FullName.Replace('\', '/') -cne $path) {
            throw "Missing, empty or misnamed ZIP entry: $path"
        }
    }

    $reader = [IO.StreamReader]::new($files['WrathCombo.json'].Open())
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json -NoEnumerate }
    finally { $reader.Dispose() }
    if ($manifest -is [array] -or ![object]::Equals($manifest.InternalName, 'WrathCombo') -or
        ![object]::Equals($manifest.Name, 'Wrath Combo (Synced Openers)') -or
        ![object]::Equals($manifest.AssemblyVersion, $ExpectedVersion) -or
        ![object]::Equals($manifest.DalamudApiLevel, $api)) {
        throw "Expected Wrath Combo (Synced Openers), WrathCombo $ExpectedVersion, API $api in the ZIP manifest."
    }

    # Inspect the packaged assembly's metadata without loading plugin code.
    $dll = [IO.Path]::GetTempFileName()
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($files['WrathCombo.dll'], $dll, $true)
        $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
        if ($assembly.Name -cne 'WrathCombo' -or $assembly.Version.ToString() -cne $ExpectedVersion) {
            throw "Expected WrathCombo $ExpectedVersion, found $($assembly.FullName)."
        }
    } finally { [IO.File]::Delete($dll) }
} finally { $zip.Dispose() }

Write-Host "Validated WrathCombo $ExpectedVersion (Dalamud API $api): $package"
