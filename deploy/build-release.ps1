<#
.SYNOPSIS
  Готовый к установке архив MyBackup-<версия>-win-x64.zip: restic и rclone, тесты, сборка, упаковка.

.DESCRIPTION
  Этот же скрипт выполняет GitHub Actions при публикации версии (.github\workflows\release.yml).
  Результат — в папке artifacts\: архив и файл .sha256 с его контрольной суммой.

.EXAMPLE
  .\deploy\build-release.ps1              # с тестами
  .\deploy\build-release.ps1 -SkipTests   # быстрее, без тестов
#>
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Invoke-Checked([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what завершилось с кодом $LASTEXITCODE" }
}

$version = (Select-Xml -Path (Join-Path $root 'Directory.Build.props') -XPath '//Version').Node.InnerText
if (-not $version) { throw 'Не найдена версия в Directory.Build.props' }
Write-Host "MyBackup $version"

& (Join-Path $PSScriptRoot 'fetch-tools.ps1') -Root $root

if (-not $SkipTests) {
    Invoke-Checked 'Тесты' { dotnet test (Join-Path $root 'MyBackup.slnx') -c Release --nologo }
}

$artifacts = Join-Path $root 'artifacts'
$name = "MyBackup-$version-win-x64"
$folder = Join-Path $artifacts $name
$zip = Join-Path $artifacts "$name.zip"
Remove-Item $folder, $zip, "$zip.sha256" -Recurse -Force -ErrorAction SilentlyContinue

Invoke-Checked 'Сборка' { dotnet publish (Join-Path $root 'src\MyBackup.Service') -c Release -o $folder --nologo }

foreach ($file in 'MyBackup.exe', 'restic.exe', 'rclone.exe', 'config.example.json', 'install-service.ps1', 'Восстановление.cmd') {
    if (-not (Test-Path (Join-Path $folder $file))) { throw "В сборке нет $file" }
}

Compress-Archive -Path (Join-Path $folder '*') -DestinationPath $zip
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$zip.sha256" -Value "$hash  $name.zip" -Encoding ASCII

Write-Host ""
Write-Host "Готово: $zip"
Write-Host "SHA256: $hash"
