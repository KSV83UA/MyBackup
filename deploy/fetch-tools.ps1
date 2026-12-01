<#
.SYNOPSIS
  Скачивает restic и rclone закреплённых версий в tools\ (в git они не хранятся).

.DESCRIPTION
  Каждый архив проверяется по контрольной сумме, записанной здесь же: подменённый файл в сборку не попадёт.
  Чтобы обновить версию, поменяйте адрес и сумму (суммы публикуются рядом с архивами: SHA256SUMS).

.EXAMPLE
  .\deploy\fetch-tools.ps1          # скачать то, чего нет
  .\deploy\fetch-tools.ps1 -Force   # скачать заново
#>
param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot),
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$tools = @(
    @{
        Name   = 'restic 0.20.0'
        Url    = 'https://github.com/restic/restic/releases/download/v0.20.0/restic_0.20.0_windows_amd64.zip'
        Sha256 = 'bba9061c3dce081701ab353ec8cb73a78be73b71a538aad560f2d1067602b7fe'
        Entry  = 'restic_0.20.0_windows_amd64.exe'
        Target = 'tools\restic\restic.exe'
    },
    @{
        Name   = 'rclone 1.76.0'
        Url    = 'https://downloads.rclone.org/v1.76.0/rclone-v1.76.0-windows-amd64.zip'
        Sha256 = '8b4fd2737ade4e70c057ef4a49deb7cffe94b0fb9d7587c189d149823f21a1dc'
        Entry  = 'rclone-v1.76.0-windows-amd64/rclone.exe'
        Target = 'tools\rclone\rclone.exe'
    }
)

foreach ($tool in $tools) {
    $target = Join-Path $Root $tool.Target
    if ((Test-Path $target) -and -not $Force) {
        Write-Host "$($tool.Name): уже есть ($target)"
        continue
    }

    # Каждый архив — в свою пустую временную папку.
    $temp = Join-Path ([IO.Path]::GetTempPath()) ('mybackup-tools-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $temp | Out-Null
    try {
        $zip = Join-Path $temp 'download.zip'
        Write-Host "$($tool.Name): скачивание $($tool.Url)"
        Invoke-WebRequest -Uri $tool.Url -OutFile $zip -UseBasicParsing

        $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $tool.Sha256) {
            throw "$($tool.Name): контрольная сумма не совпадает (ожидалась $($tool.Sha256), получена $actual) — файл не используется"
        }

        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $entry = $archive.Entries | Where-Object { $_.FullName -eq $tool.Entry } | Select-Object -First 1
            if (-not $entry) { throw "$($tool.Name): в архиве нет $($tool.Entry)" }
            New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
        finally {
            $archive.Dispose()
        }

        Write-Host "$($tool.Name): проверен и сохранён в $target"
    }
    finally {
        Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}
