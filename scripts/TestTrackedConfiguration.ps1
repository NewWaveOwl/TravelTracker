$ErrorActionPreference = 'Stop'

function Assert-CredentialFree {
    param(
        [AllowNull()]
        $Value,
        [string] $Setting,
        [string] $File
    )

    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($name in $Value.Keys) {
            Assert-CredentialFree -Value $Value[$name] -Setting "$($Setting):$($name -replace '__', ':')" -File $File
        }
        return
    }

    if ($Value -is [array]) {
        foreach ($item in $Value) {
            Assert-CredentialFree -Value $item -Setting $Setting -File $File
        }
        return
    }

    if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string] $Value)) {
        return
    }

    $sensitiveSetting = $Setting -match '(?:^|:)(?:ConnectionStrings|Secrets)(?:$|:)' -or
        $Setting -match '(?:Password|Secret|PrivateKey|AccessToken|ServiceToken|ServiceRoleKey|ApiKey|ServiceEmail)$'
    $credentialContent = [string] $Value -match '-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----|\bsb_secret_|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|[a-z][a-z0-9+.-]*://[^/\s?#]+:[^/\s?#]+@'

    if ($sensitiveSetting -or $credentialContent) {
        throw "Credential material in tracked configuration: $File. Supply credentials at runtime."
    }
}

$files = git ls-files -- ':(icase,glob)**/appsettings*.json' ':(icase,glob)**/launchSettings.json'
if ($LASTEXITCODE -ne 0 -or -not $files) {
    throw 'Could not locate tracked application configuration.'
}

foreach ($file in $files) {
    try {
        $settings = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json -AsHashtable -NoEnumerate
    }
    catch {
        throw "Could not parse tracked configuration: $file."
    }

    Assert-CredentialFree -Value $settings -Setting '' -File $file
}

Write-Host "Checked $($files.Count) tracked application configuration files."
