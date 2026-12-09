# Fabrique l'installateur Windows de CheckCar avec Velopack.
#
# Usage (depuis le dossier du projet) :
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
#
# Résultat dans artifacts\installer :
#   CheckCarApp-win-Setup.exe     l'installateur à donner aux utilisateurs
#   CheckCarApp-win-Portable.zip  version sans installation (à dézipper)
#   *.nupkg + releases.win.json   fichiers pour les mises à jour automatiques
#
# Mises à jour automatiques : copiez tout le dossier artifacts\installer à l'adresse choisie
# (site web, dossier partagé) ou publiez-le sur GitHub (dotnet vpk upload github ...).
param(
    # Par défaut : la version de Directory.Build.props
    [string]$Version = "",
    # Pour aller plus vite quand les tests viennent d'être lancés
    [switch]$SkipTests,
    # Adresse des mises à jour intégrée à l'appli (sinon celle de Directory.Build.props, ou aucune)
    [string]$UpdateSource = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

if (-not $Version) {
    [xml]$props = Get-Content (Join-Path $root "Directory.Build.props")
    $Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ }) | Select-Object -First 1
}
Write-Host "== CheckCar $Version ==" -ForegroundColor Cyan

function Invoke-Step([string]$title, [scriptblock]$action) {
    Write-Host "`n-- $title" -ForegroundColor Cyan
    & $action
    if ($LASTEXITCODE -ne 0) { throw "Échec : $title (code $LASTEXITCODE)" }
}

$publish = Join-Path $root "artifacts\publish"
$output = Join-Path $root "artifacts\installer"

if (-not $SkipTests) {
    Invoke-Step "Tests" { dotnet test CheckCar.slnx -c Release --nologo -v q }
}

# Publication « autonome » : .NET est embarqué, l'ordinateur de destination n'a rien à installer.
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
# L'adresse des mises à jour n'est passée que si elle est donnée (sinon celle de Directory.Build.props).
$updateArgs = @()
if ($UpdateSource) { $updateArgs += "-p:CheckCarUpdateSource=$UpdateSource" }
Invoke-Step "Publication (Windows 64 bits, .NET embarqué)" {
    dotnet publish src\CheckCar.App\CheckCar.App.csproj -c Release -r win-x64 --self-contained true `
        -o $publish -p:Version=$Version @updateArgs --nologo -v q
}

Invoke-Step "Outil Velopack" { dotnet tool restore }

# Velopack refuse de refaire une version déjà fabriquée (pour protéger les mises à jour) :
# en relançant le script avec le même numéro, on retire donc seulement cette version.
# Les autres sont gardées : Velopack s'en sert pour fabriquer les mises à jour partielles.
if (Test-Path (Join-Path $output "CheckCarApp-$Version-full.nupkg")) {
    Write-Host "La version $Version existe déjà dans artifacts\installer : elle est remplacée (les autres versions sont gardées)." -ForegroundColor Yellow
    Get-ChildItem $output -Filter "CheckCarApp-$Version-*.nupkg" | Remove-Item -Force
    $feed = Join-Path $output "releases.win.json"
    if (Test-Path $feed) {
        $json = Get-Content $feed -Raw | ConvertFrom-Json
        $json.Assets = @($json.Assets | Where-Object { $_.Version -ne $Version })
        $json | ConvertTo-Json -Depth 5 -Compress | Set-Content $feed -Encoding utf8
    }
    $legacy = Join-Path $output "RELEASES"
    if (Test-Path $legacy) {
        $pattern = "CheckCarApp-" + [regex]::Escape($Version) + "-"
        @(Get-Content $legacy | Where-Object { $_ -notmatch $pattern }) | Set-Content $legacy -Encoding utf8
    }
}

# Identifiant d'installation « CheckCarApp » : le programme va dans %LOCALAPPDATA%\CheckCarApp.
# Surtout pas « CheckCar » : ce dossier contient l'historique des check-ups, et la désinstallation
# efface entièrement le dossier du programme.
Invoke-Step "Fabrication de l'installateur" {
    dotnet vpk pack `
        --packId CheckCarApp `
        --runtime win-x64 `
        --packVersion $Version `
        --packDir $publish `
        --mainExe CheckCar.exe `
        --packTitle CheckCar `
        --packAuthors CheckCar `
        --icon src\CheckCar.App\Assets\CheckCar.ico `
        --shortcuts "Desktop,StartMenuRoot" `
        --outputDir $output
}

Write-Host "`nInstallateur prêt :" -ForegroundColor Green
Get-ChildItem $output -File | Sort-Object Name |
    Format-Table Name, @{ n = "Taille (Mo)"; e = { [Math]::Round($_.Length / 1MB, 1) } } -AutoSize
