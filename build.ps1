# Builds Vide.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
# No Visual Studio, SDK or NuGet needed.
#   powershell -ExecutionPolicy Bypass -File .\build.ps1            -> bin\Vide.exe
#   powershell -ExecutionPolicy Bypass -File .\build.ps1 -OutDir X  -> X\Vide.exe
param([string]$OutDir = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is part of Windows 10/11)." }

function Test-Writable([string]$dir) {
    try {
        New-Item -ItemType Directory -Force $dir -ErrorAction Stop | Out-Null
        $probe = Join-Path $dir ('.probe-' + [guid]::NewGuid().ToString('N'))
        [IO.File]::WriteAllText($probe, 'x')
        Remove-Item $probe -Force
        return $true
    } catch { return $false }
}

# Windows Security "Controlled folder access" blocks PowerShell/csc from writing inside Documents.
# In that case build to %LOCALAPPDATA%\Vide instead of weakening the protection.
if (-not (Test-Writable $OutDir)) {
    $fallback = Join-Path $env:LOCALAPPDATA 'Vide'
    Write-Host "Cannot write to $OutDir (probably Controlled folder access protecting Documents)." -ForegroundColor Yellow
    Write-Host "Building to $fallback instead." -ForegroundColor Yellow
    $OutDir = $fallback
    if (-not (Test-Writable $OutDir)) { throw "Cannot write to $OutDir either." }
}
$exe = Join-Path $OutDir 'Vide.exe'

# A running Vide locks Vide.exe. Ask it to exit cleanly (named event), or close it if it is an older
# build without that, then start the new build afterwards. The virtual monitor stays on either way.
$running = @(Get-Process Vide -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
if ($running.Count -gt 0) {
    Write-Host "Closing the running Vide so it can be replaced..." -ForegroundColor Yellow
    try {
        $evt = [System.Threading.EventWaitHandle]::OpenExisting('Local\Vide.VirtualDesktopExtend.Exit')
        [void]$evt.Set(); $evt.Dispose()
    } catch { }
    foreach ($p in $running) {
        if (-not $p.WaitForExit(3000)) { Stop-Process -Id $p.Id -Force }
    }
    Start-Sleep -Milliseconds 300   # let Windows release the file
}

$sources = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
$cscArgs = @(
    '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warn:4',
    "/out:$exe",
    "/win32manifest:$(Join-Path $root 'src\app.manifest')",
    '/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    '/r:System.Xml.dll', '/r:System.Security.dll'
) + $sources

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Write-Host "Built $exe" -ForegroundColor Green

if ($running.Count -gt 0) {
    Start-Process $exe
    Write-Host "Restarted Vide with the new build." -ForegroundColor Green
}
