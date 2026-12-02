# Inspect publish-only artifacts. No Azure account or application credentials are required.
param(
    [Parameter(Mandatory)] [string] $TemplateDirectory,
    [string] $Bicep
)
$ErrorActionPreference = 'Stop'

function Read-Template([string] $path) {
    $json = if ($Bicep) { & $Bicep build $path --stdout }
            else { az bicep build --file $path --stdout --only-show-errors }
    if ($LASTEXITCODE -ne 0) { throw "Bicep build failed for $path." }
    return ($json -join [Environment]::NewLine | ConvertFrom-Json -AsHashtable)
}

function Assert-Setting([bool] $condition, [string] $description) {
    if (-not $condition) { throw "Published template failed check for $description." }
}

# Resolve cross-module references, then inspect each independently deployed app.
$null = Read-Template (Join-Path $TemplateDirectory 'main.bicep')
$apis = 'users', 'attractions', 'transport', 'accommodations', 'settings', 'trips'
foreach ($name in @('frontend') + $apis) {
    $template = Read-Template (Join-Path $TemplateDirectory "$name/$name.bicep")
    $app = @($template.resources | Where-Object type -eq 'Microsoft.App/containerApps')
    Assert-Setting ($app.Count -eq 1 -and $app[0].name -eq "traveltracker-$name") "$name app name"
    $props = $app[0].properties
    $config = $props.configuration
    $container = $props.template.containers[0]
    $frontend = $name -eq 'frontend'
    Assert-Setting ($config.ingress.external -eq $frontend -and $config.ingress.allowInsecure -eq $false) "$name HTTPS ingress"
    Assert-Setting ($config.ingress.targetPort -eq 8080) "$name ingress port"
    Assert-Setting ($config.activeRevisionsMode -eq 'Single' -and $props.template.scale.maxReplicas -eq 1 -and
        $props.template.scale.minReplicas -eq [int](-not $frontend)) "$name replicas"
    Assert-Setting ($app[0].identity.type -eq 'UserAssigned' -and $config.registries[0].identity) "$name managed registry access"
    $ready = @($container.probes | Where-Object type -eq 'Readiness')
    Assert-Setting ($ready.Count -eq 1 -and $ready[0].httpGet.path -eq '/ready' -and $ready[0].httpGet.port -eq 8080) "$name readiness"

    $secrets = @{}
    foreach ($secret in $config.secrets) {
        Assert-Setting ($secret.value -match "^\[parameters\('([^']+)'\)\]$") "$name secret reference"
        Assert-Setting ($template.parameters[$Matches[1]].type -eq 'securestring') "$name secure ARM parameter"
        $secrets[$secret.name] = $true
    }
    $settings = @{}
    foreach ($setting in $container.env) { $settings[$setting.name] = $setting }
    Assert-Setting ($settings['Supabase__PublishableKey'].secretRef -eq 'publishable-key') "$name provider key"
    Assert-Setting ([bool]$settings['Deployment__ServiceCredentialVersion'].value) "$name credential rotation"
    if ($frontend) {
        Assert-Setting ($config.ingress.stickySessions.affinity -eq 'sticky') 'frontend session affinity'
        foreach ($api in $apis) {
            Assert-Setting ($settings["Services__$api"].value -like "*https://traveltracker-$api.internal.*") "$api internal origin"
        }
    } else {
        Assert-Setting ($settings["ConnectionStrings__$name"].secretRef -eq 'database' -and
            $settings['Database__ApplyMigrations'].value -eq 'false' -and
            $settings['Database__SeedExamples'].value -eq 'false') "$name database configuration"
        Assert-Setting ($secrets['database-certificate'] -and $props.template.volumes[0].secrets[0].path -eq 'supabase.crt' -and
            $container.volumeMounts[0].mountPath -eq '/app/certs') "$name certificate mount"
        if ($name -ne 'users') {
            Assert-Setting ($secrets['users-token'] -and $secrets['service-password']) "$name service credentials"
        }
    }
    Write-Output "Verified $name."
}
