# Compila il plugin, crea gli zip in dist/ e aggiorna manifest.json.
# Funziona con Windows PowerShell 5.1 e con PowerShell 7 (GitHub Actions).
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$DownloadBaseUrl,
    [string]$Changelog = "Versione $Version",
    [string]$Owner = 'Version Merge',
    [string]$ManifestPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $ManifestPath) { $ManifestPath = Join-Path $root 'manifest.json' }
$dist = Join-Path $root 'dist'
$project = Join-Path $root 'src/Jellyfin.Plugin.VersionMerge'
$assembly = 'Jellyfin.Plugin.VersionMerge.dll'

# La build per la 12 ha un numero più alto: il server sceglie la versione maggiore che può caricare.
$targets = @(
    @{ Framework = 'net10.0'; Revision = '1200'; Abi = '12.0.0.0' },
    @{ Framework = 'net9.0'; Revision = '1011'; Abi = '10.11.0.0' }
)

if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory $dist | Out-Null

$entries = @()
foreach ($target in $targets) {
    $full = "$Version.$($target.Revision)"
    $output = Join-Path $dist $target.Framework
    dotnet publish $project -c Release -f $target.Framework -o $output "-p:BaseVersion=$Version" --nologo -v q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Compilazione non riuscita per $($target.Framework)" }

    $zipName = "version-merge_$full.zip"
    $zip = Join-Path $dist $zipName
    Compress-Archive -Path (Join-Path $output $assembly) -DestinationPath $zip
    Remove-Item -Recurse -Force $output

    $entries += [ordered]@{
        version   = $full
        changelog = $Changelog
        targetAbi = $target.Abi
        sourceUrl = "$($DownloadBaseUrl.TrimEnd('/'))/$zipName"
        checksum  = (Get-FileHash $zip -Algorithm MD5).Hash.ToLowerInvariant()
        timestamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    }
}

# Conserva le versioni già pubblicate.
$previous = @()
if (Test-Path $ManifestPath) {
    $current = Get-Content $ManifestPath -Raw -Encoding utf8 | ConvertFrom-Json
    $new = $entries | ForEach-Object { $_.version }
    $previous = @(@($current)[0].versions | Where-Object { $_ -and $new -notcontains $_.version } | ForEach-Object {
        # PowerShell 7 converte le date in oggetti: le riporto al formato del manifest.
        $stamp = if ($_.timestamp -is [datetime]) { $_.timestamp.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') } else { $_.timestamp }
        [ordered]@{
            version = $_.version; changelog = $_.changelog; targetAbi = $_.targetAbi
            sourceUrl = $_.sourceUrl; checksum = $_.checksum; timestamp = $stamp
        }
    })
}

$plugin = [ordered]@{
    guid        = '6f0c2b0e-6d0b-4a53-9b5e-2f6f3c1d7a48'
    name        = 'Version Merge'
    description = 'Unisce le versioni multiple dello stesso film o episodio, anche quando i file sono in cartelle diverse. Con anteprima, esclusioni e separazione.'
    overview    = 'Unisce le versioni multiple di film ed episodi'
    owner       = $Owner
    category    = 'General'
    versions    = @($entries + $previous)
}

# -InputObject mantiene l'array esterno richiesto da Jellyfin; senza BOM per compatibilità.
$json = ConvertTo-Json -InputObject @($plugin) -Depth 6
[IO.File]::WriteAllText($ManifestPath, $json + "`n", (New-Object Text.UTF8Encoding $false))
Write-Host "Creati $($entries.Count) pacchetti e aggiornato $ManifestPath"
