# Runs the Linux build inside a container with a virtual display, a real sshd,
# a fake database and a stand-in gcloud: the test suite, then the window driven
# by xdotool with screenshots saved to -OutDir. Needs Docker Desktop running and
# .\build.ps1 -Targets linux-x64 done first. The first run builds a ~550 MB image.
#
#   .\tests\linux\run.ps1 -OutDir $env:TEMP\ctm-linux

param([Parameter(Mandatory = $true)][string]$OutDir)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$image = 'cloud-tunnel-manager-test'
$name = 'ctm-linux-test'
$work = Join-Path $OutDir 'work'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force "$work\app", "$work\tests", "$work\out" | Out-Null

"== Linux test binaries"
dotnet publish (Join-Path $root 'tests\Tests.csproj') -c Release -r linux-x64 -o "$work\tests" --nologo -v q 2>&1 | Where-Object { "$_" -match 'error' }
if ($LASTEXITCODE -ne 0) { throw 'Publishing the tests for linux-x64 failed.' }
dotnet publish (Join-Path $root 'tests\FakeSsh\FakeSsh.csproj') -c Release -r linux-x64 -o "$work\fake" --nologo -v q 2>&1 | Where-Object { "$_" -match 'error' }
if ($LASTEXITCODE -ne 0) { throw 'Publishing the stand-in ssh for linux-x64 failed.' }
Move-Item "$work\fake\fakessh" "$work\tests\fakessh" -Force
Remove-Item "$work\fake" -Recurse -Force
Copy-Item (Join-Path $root 'dist\linux-x64\CloudTunnelManager') "$work\app\"
# Scripts must have Unix line endings inside the container.
foreach ($f in 'setup.sh', 'inside.sh', 'fake-gcloud.sh') {
    [System.IO.File]::WriteAllText("$work\$f", ([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot $f)) -replace "`r`n", "`n"))
}

"== test image"
docker build -q -t $image $PSScriptRoot | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Building the test image failed.' }

"== run"
docker rm -f $name 2>$null | Out-Null
docker run -d --name $name -v "${work}:/work" $image sleep infinity | Out-Null
docker exec $name sh /work/setup.sh | Out-Null
docker exec $name sh /work/inside.sh
$code = $LASTEXITCODE
docker rm -f $name | Out-Null
Copy-Item "$work\out\*" $OutDir -Force
"screenshots and logs in $OutDir"
exit $code
