# Buduje samodzielną paczkę FinTeczka dla systemu Windows (bez konieczności instalacji .NET na docelowym komputerze).
# Użycie w PowerShell: .\deploy\publish-windows.ps1 [-Rid win-x64] [-Edition auto|full|core]
param(
    [string]$Rid = "win-x64",
    [ValidateSet("auto", "full", "core")]
    [string]$Edition = "auto"
)

$ErrorActionPreference = "Stop"
$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$PlusHost = Join-Path $Root "plus\src\FinTeczka.Plus.Host\FinTeczka.Plus.Host.csproj"
$CoreHost = Join-Path $Root "src\FinTeczka.Web\FinTeczka.Web.csproj"

if ($Edition -eq "auto") {
    $Edition = if (Test-Path $PlusHost) { "full" } else { "core" }
}

if ($Edition -eq "full") {
    if (-not (Test-Path $PlusHost)) {
        throw "Wariant 'full' wymaga projektu $PlusHost (w repozytorium Core użyj -Edition core)."
    }
    $Project = $PlusHost
    $BinName = "FinTeczka.Plus.Host"
    $LicenseFile = Join-Path $Root "LICENSE.md"
} else {
    $Project = $CoreHost
    $BinName = "FinTeczka.Web"
    $LicenseFile = Join-Path $Root "LICENSE"
}

$OutDir = Join-Path $Root "deploy\out\finteczka-$Rid"
$ZipPath = Join-Path $Root "deploy\out\finteczka-$Rid.zip"
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }

dotnet publish $Project -c Release -r $Rid --self-contained true `
    -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true -o $OutDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$Bat = (Get-Content (Join-Path $Root "deploy\windows\Uruchom-FinTeczke.bat") -Raw -Encoding UTF8) -replace "FinTeczka\.Web\.exe", "$BinName.exe"
$Bat = ($Bat -replace "`r?`n", "`r`n")
[System.IO.File]::WriteAllText((Join-Path $OutDir "Uruchom-FinTeczke.bat"), $Bat, (New-Object System.Text.UTF8Encoding($false)))

$Readme = (Get-Content (Join-Path $Root "deploy\windows\CZYTAJ-TO.txt") -Raw -Encoding UTF8) -replace "`r?`n", "`r`n"
[System.IO.File]::WriteAllText((Join-Path $OutDir "CZYTAJ-TO.txt"), $Readme, (New-Object System.Text.UTF8Encoding($false)))

Copy-Item $LicenseFile, (Join-Path $Root "THIRD-PARTY-NOTICES.md") $OutDir

$Nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME ".nuget\packages" }
$DepsJson = Get-Content (Join-Path $OutDir "$BinName.deps.json") -Raw
foreach ($Pack in @("Microsoft.NETCore.App", "Microsoft.AspNetCore.App")) {
    $Pattern = [regex]::Escape("runtimepack.$Pack.Runtime.$Rid/") + '([^"]+)"'
    $Match = [regex]::Match($DepsJson, $Pattern)
    if ($Match.Success) {
        $Ver = $Match.Groups[1].Value
        $Notice = Join-Path $Nuget ("$Pack.Runtime.$Rid".ToLowerInvariant()) $Ver "THIRD-PARTY-NOTICES.TXT"
        if (Test-Path $Notice) {
            Copy-Item $Notice (Join-Path $OutDir "THIRD-PARTY-NOTICES-$Pack.txt")
        } else {
            Write-Warning "Brak wykazu składników osób trzecich $Pack ($Notice)"
        }
    } else {
        Write-Warning "Nie znaleziono wersji runtime pack $Pack w $BinName.deps.json"
    }
}

Compress-Archive -Path $OutDir -DestinationPath $ZipPath -CompressionLevel Optimal
Write-Host "Gotowe ($Edition): $ZipPath"
