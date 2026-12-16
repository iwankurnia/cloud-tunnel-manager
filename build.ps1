# Builds Cloud Tunnel Manager for Windows, Linux and macOS into dist\.
# Needs the .NET 10 SDK and PowerShell 7.
#
#   .\build.ps1                       # all targets
#   .\build.ps1 -Targets linux-x64    # one target
#   .\build.ps1 -Test                 # also runs the tests on this machine
#   .\build.ps1 -Test -Live           # tests plus one real run against the bastion in CTM_LIVE_PROJECT, _ZONE and _INSTANCE
#
# Each package carries its own .NET runtime. The target machine needs only the
# Google Cloud CLI (gcloud) and an OpenSSH client, which the app looks for.
#
#   dist\CloudTunnelManager-win-x64.exe              single file
#   dist\CloudTunnelManager-linux-x64.tar.gz         binary + .desktop + icon + install.sh
#   dist\CloudTunnelManager-linux-arm64.tar.gz
#   dist\CloudTunnelManager-osx-arm64.tar.gz         "Cloud Tunnel Manager.app"  (Apple Silicon)
#   dist\CloudTunnelManager-osx-x64.tar.gz           "Cloud Tunnel Manager.app"  (Intel)

param(
    [string[]]$Targets = @('win-x64', 'linux-x64', 'linux-arm64', 'osx-arm64', 'osx-x64'),
    [switch]$Test,
    [switch]$Live,
    [switch]$SkipPackages
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
New-Item -ItemType Directory -Force $dist | Out-Null

# --- Icons, regenerated when the drawing code changes ---
$iconSource = Get-Item (Join-Path $root 'tools\IconFactory.cs')
$icns = Join-Path $root 'assets\app.icns'
if (-not (Test-Path $icns) -or (Get-Item $icns).LastWriteTimeUtc -lt $iconSource.LastWriteTimeUtc) {
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tools\make-icons.ps1') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Generating the icons failed.' }
}

function Publish($project, $rid, $out) {
    dotnet publish $project -c Release -r $rid -o $out --nologo -v q 2>&1 | ForEach-Object {
        $line = "$_"
        if ($line -match 'error|warning MSB') { Write-Output $line }
    }
    if ($LASTEXITCODE -ne 0) { throw "Publishing $project for $rid failed." }
}

function ThisRid {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    if ($IsWindows) { return "win-$arch" }
    if ($IsMacOS) { return "osx-$arch" }
    return "linux-$arch"
}

# --- tar.gz writer that keeps Unix permissions (zip made on Windows would not) ---
function Write-TarGz([string]$archive, [string]$sourceDir, [string[]]$executables) {
    $fs = [System.IO.File]::Create($archive)
    $gz = New-Object System.IO.Compression.GZipStream($fs, [System.IO.Compression.CompressionLevel]::Optimal)
    $tar = New-Object System.Formats.Tar.TarWriter($gz, [System.Formats.Tar.TarEntryFormat]::Pax, $false)
    try {
        $files = Get-ChildItem $sourceDir -Recurse -File | Sort-Object FullName
        foreach ($f in $files) {
            $rel = $f.FullName.Substring($sourceDir.Length).TrimStart('\', '/').Replace('\', '/')
            $entry = New-Object System.Formats.Tar.PaxTarEntry([System.Formats.Tar.TarEntryType]::RegularFile, $rel)
            $exec = $executables | Where-Object { $rel -eq $_ -or $rel -like "*/$_" }
            $entry.Mode = if ($exec) { [System.IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute' } `
                          else      { [System.IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead' }
            $entry.DataStream = [System.IO.File]::OpenRead($f.FullName)
            $tar.WriteEntry($entry)
            $entry.DataStream.Dispose()
        }
    }
    finally { $tar.Dispose(); $gz.Dispose(); $fs.Dispose() }
}

function Write-Lf([string]$from, [string]$to, [hashtable]$replace = @{}) {
    $text = [System.IO.File]::ReadAllText($from) -replace "`r`n", "`n"
    foreach ($k in $replace.Keys) { $text = $text.Replace($k, $replace[$k]) }
    [System.IO.File]::WriteAllText($to, $text, (New-Object System.Text.UTF8Encoding($false)))
}

foreach ($rid in $Targets) {
    $out = Join-Path $dist $rid
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    "== $rid"
    Publish (Join-Path $root 'src\App\App.csproj') $rid $out
    Get-ChildItem $out -Recurse -File | Where-Object { $_.Name -like '*.pdb' } | Remove-Item -Force
    if ($SkipPackages) { continue }

    if ($rid -like 'win-*') {
        Copy-Item (Join-Path $out 'CloudTunnelManager.exe') (Join-Path $dist "CloudTunnelManager-$rid.exe") -Force
    }
    elseif ($rid -like 'linux-*') {
        $stage = Join-Path $dist "stage-$rid\cloud-tunnel-manager"
        if (Test-Path (Split-Path $stage)) { Remove-Item (Split-Path $stage) -Recurse -Force }
        New-Item -ItemType Directory -Force $stage | Out-Null
        Copy-Item (Join-Path $out 'CloudTunnelManager') $stage
        Copy-Item (Join-Path $root 'assets\app-256.png') (Join-Path $stage 'cloud-tunnel-manager.png')
        # Text files for Linux get Unix line endings whatever the checkout did to them.
        foreach ($name in 'cloud-tunnel-manager.desktop', 'install.sh', 'README.txt') {
            Write-Lf (Join-Path $root "packaging\linux\$name") (Join-Path $stage $name)
        }
        Write-TarGz (Join-Path $dist "CloudTunnelManager-$rid.tar.gz") (Split-Path $stage) @('CloudTunnelManager', 'install.sh')
        Remove-Item (Split-Path $stage) -Recurse -Force
    }
    elseif ($rid -like 'osx-*') {
        $stageRoot = Join-Path $dist "stage-$rid"
        $app = Join-Path $stageRoot 'Cloud Tunnel Manager.app'
        if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
        New-Item -ItemType Directory -Force "$app\Contents\MacOS", "$app\Contents\Resources" | Out-Null
        Copy-Item (Join-Path $out 'CloudTunnelManager') "$app\Contents\MacOS\"
        Copy-Item (Join-Path $root 'assets\app.icns') "$app\Contents\Resources\app.icns"
        Write-Lf (Join-Path $root 'packaging\macos\Info.plist') "$app\Contents\Info.plist" @{ '{VERSION}' = $version }
        Write-Lf (Join-Path $root 'packaging\macos\README.txt') (Join-Path $stageRoot 'README.txt')
        Write-TarGz (Join-Path $dist "CloudTunnelManager-$rid.tar.gz") $stageRoot @('CloudTunnelManager')
        Remove-Item $stageRoot -Recurse -Force
    }
}

if ($Test) {
    $rid = ThisRid
    $testOut = Join-Path $dist "tests-$rid"
    if (Test-Path $testOut) { Remove-Item $testOut -Recurse -Force }
    "== tests ($rid)"
    Publish (Join-Path $root 'tests\Tests.csproj') $rid $testOut
    # The stand-in ssh is one self-contained file; it must not share the runner's runtime files.
    Publish (Join-Path $root 'tests\FakeSsh\FakeSsh.csproj') $rid "$testOut\fake"
    Move-Item "$testOut\fake\fakessh*" $testOut -Force
    Remove-Item "$testOut\fake" -Recurse -Force
    $testArgs = @(); if ($Live) { $testArgs += '--live' }
    & (Join-Path $testOut ('TunnelTests' + $(if ($IsWindows) { '.exe' } else { '' }))) @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
}

''
Get-ChildItem $dist -File | ForEach-Object { "{0,-44} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB) }
