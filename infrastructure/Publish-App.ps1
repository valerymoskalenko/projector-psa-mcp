<#
.SYNOPSIS
  Build and zip-deploy the Projector MCP server to Azure App Service.

.PARAMETER SettingsFile
  Deployment settings (.psd1). Default: deploy.settings.psd1 next to this script.

.PARAMETER Configuration
  Build configuration. Default: Release.
#>
[CmdletBinding()]
param(
    [string] $SettingsFile = '',
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
. (Join-Path $scriptDir 'DeploySettings.ps1')
if (-not $SettingsFile) { $SettingsFile = Join-Path $scriptDir 'deploy.settings.psd1' }
$cfg = Import-DeploySettings -Path $SettingsFile

$ResourceGroup = $cfg.ResourceGroup
$SubscriptionId = $cfg.SubscriptionId
$WebAppName = $cfg.WebAppName
$KeyVaultName = $cfg.KeyVaultName

Write-Host "=== Projector MCP Publish-App ===" -ForegroundColor Cyan

$accountJson = az account show -o json 2>$null
if (-not $accountJson) {
    throw "Not logged in to Azure CLI. Run: az login"
}
if ($SubscriptionId) {
    az account set --subscription $SubscriptionId | Out-Null
}

# A tool switched off on the site must not come back with a release: the settings file has to say the same.
$liveDisabledTools = az webapp config appsettings list -g $ResourceGroup -n $WebAppName --query "[?name=='Projector__DisabledTools'].value | [0]" -o tsv
if ($LASTEXITCODE -ne 0) { throw "Can't read the App Service settings of $WebAppName" }
if ($liveDisabledTools -and $liveDisabledTools.Trim() -ne $cfg.DisabledTools.Trim()) {
    throw "Projector__DisabledTools is '$liveDisabledTools' on the site but '$($cfg.DisabledTools)' in the settings file. Put the value you want in the file, and to switch a tool on again, first clear the setting on the site."
}

# Safety: never delete RG / vault
az group show -n $ResourceGroup -o none
az keyvault show -n $KeyVaultName -o none

$project = Join-Path $repoRoot 'src\Projector.Mcp.Server\Projector.Mcp.Server.csproj'
$publishDir = Join-Path $repoRoot 'artifacts\publish'
$zipPath = Join-Path $repoRoot 'artifacts\projector-mcp.zip'

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path (Split-Path $zipPath) -Force | Out-Null

Write-Host "dotnet publish $project ..."
dotnet publish $project -c $Configuration -o $publishDir --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

if ($cfg.CatalogsPath) {
    if (-not (Test-Path $cfg.CatalogsPath)) { throw "CatalogsPath not found: $($cfg.CatalogsPath)" }
    $catalogTarget = Join-Path $publishDir 'resources\catalogs'
    $catalogFiles = Get-ChildItem -Path $cfg.CatalogsPath -Filter '*.json' -File
    Write-Host "Replacing sample catalogs with $($catalogFiles.Count) file(s) from $($cfg.CatalogsPath)"
    $catalogFiles | Copy-Item -Destination $catalogTarget -Force
}

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Write-Host "Creating zip $zipPath (forward-slash entries for Linux)..."
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
# ZipFile.CreateFromDirectory on Windows embeds backslashes; Linux Kudu rsync then fails (EINVAL).
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
$zipStream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::Create)
try {
    $archive = new-object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $root = (Resolve-Path $publishDir).Path.TrimEnd('\')
        Get-ChildItem -Path $publishDir -Recurse -File | ForEach-Object {
            $rel = $_.FullName.Substring($root.Length).TrimStart('\').Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally { $archive.Dispose() }
}
finally { $zipStream.Dispose() }

# az webapp deploy can fail (Kudu 400) when the path contains spaces; copy to a short temp path.
$deployZip = Join-Path $env:TEMP 'projector-mcp-deploy.zip'
Copy-Item -Path $zipPath -Destination $deployZip -Force

Write-Host "Deploying zip to $WebAppName ..."
$publicBaseUrl = "https://$WebAppName.azurewebsites.net"
$subscriptionTenantId = (az account show --query tenantId -o tsv)
$tenantId = Resolve-EntraTenant -Settings $cfg -SubscriptionTenantId $subscriptionTenantId
$entraAppId = az keyvault secret show --vault-name $KeyVaultName --name ProjectorMcpEntraClientId --query value -o tsv 2>$null
if (-not $cfg.EntraAppManagedByScript -and -not $entraAppId) {
    throw "The sign-in app is not managed by these scripts, and Key Vault $KeyVaultName has no ProjectorMcpEntraClientId."
}
$mcpClientId = az keyvault secret show --vault-name $KeyVaultName --name ProjectorMcpOAuthClientId --query value -o tsv 2>$null
$sqlConn = "Server=tcp:$($cfg.SqlServerName).database.windows.net,1433;Database=$($cfg.SqlDatabaseName);Authentication=Active Directory Managed Identity;Encrypt=True;TrustServerCertificate=False;"
$teamsRedirect = 'https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect'
# Preserve APIM / BYO redirects already on the site (do not wipe to Teams-only).
$existingRedirectCsv = az webapp config appsettings list -g $ResourceGroup -n $WebAppName --query "[?name=='Projector__AllowedMcpRedirectUrisCsv'].value | [0]" -o tsv 2>$null
$redirectSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
[void]$redirectSet.Add($teamsRedirect)
foreach ($u in @($cfg.AllowedMcpRedirectUris)) {
    if ($u) { [void]$redirectSet.Add($u.Trim()) }
}
if ($existingRedirectCsv) {
    foreach ($p in ($existingRedirectCsv -split '[;,]')) {
        $t = $p.Trim()
        if ($t) { [void]$redirectSet.Add($t) }
    }
}
# The server splits this setting on ';' (and ',').
$allowedRedirectCsv = ($redirectSet | Sort-Object) -join ';'

# Prefer connection string from the Bicep-managed App Insights resource (same PUT bag as Projector settings).
$aiConn = ''
$aiKey = ''
$prev = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$aiJson = az monitor app-insights component show -g $ResourceGroup -a "${WebAppName}-ai" -o json 2>$null
$ErrorActionPreference = $prev
if ($LASTEXITCODE -eq 0 -and $aiJson) {
    $ai = $aiJson | ConvertFrom-Json
    $aiConn = $ai.connectionString
    $aiKey = $ai.instrumentationKey
}

# Merge full critical settings — portal App Insights applies have wiped Projector__* before.
$settingsArgs = @(
    "SCM_DO_BUILD_DURING_DEPLOYMENT=false",
    "WEBSITE_RUN_FROM_PACKAGE=1",
    "ASPNETCORE_ENVIRONMENT=Production",
    "WEBSITE_HEALTHCHECK_PATH=/health",
    "Projector__AccountCode=$($cfg.AccountCode)",
    "Projector__KeyVaultUri=https://$KeyVaultName.vault.azure.net/",
    "Projector__ClientIdSecretName=ProjectorPSAOauthClientID",
    "Projector__ClientSecretSecretName=ProjectorPSAOauthSecret",
    "Projector__JwtSigningKeySecretName=ProjectorMcpJwtSigningKey",
    "Projector__TokenEncryptionKeySecretName=ProjectorTokenEncryptionKey",
    "Projector__PublicBaseUrl=$publicBaseUrl",
    "Projector__McpAudience=projector-mcp",
    "Projector__RedirectUri=$publicBaseUrl/oauth/projector/callback",
    "Projector__McpScope=projector.mcp",
    "Projector__RequestedScopes=allowFullPermissions",
    "Projector__SqlConnectionString=$sqlConn",
    "Projector__UseSqlTokenStore=true",
    "Projector__AllowedMcpRedirectUrisCsv=$allowedRedirectCsv",
    "Projector__EntraTenantId=$tenantId",
    "Projector__ManagedIdentityTenantId=$subscriptionTenantId",
    "Projector__EntraUserCheck=$($cfg.EntraUserCheck)",
    "Projector__DisabledTools=$($cfg.DisabledTools)",
    "Projector__RequireSameBrowserSignIn=$("$($cfg.RequireSameBrowserSignIn)".ToLowerInvariant())"
)
if ($entraAppId) { $settingsArgs += "Projector__EntraClientId=$entraAppId" }
# Who sees get_report ('*' = everyone, or Entra object ids). Kept here so a settings wipe plus redeploy restores it.
if ($cfg.GetReportUsers) { $settingsArgs += "Projector__GetReportUsers=$($cfg.GetReportUsers)" }
if ($mcpClientId) { $settingsArgs += "Projector__McpOAuthClientId=$mcpClientId" }
if ($aiConn) {
    $settingsArgs += "APPLICATIONINSIGHTS_CONNECTION_STRING=$aiConn"
    $settingsArgs += "APPINSIGHTS_INSTRUMENTATIONKEY=$aiKey"
    # Never enable ~3 — the codeless site extension rewrites/wipes app settings (see infrastructure/README.md).
    $settingsArgs += "ApplicationInsightsAgent_EXTENSION_VERSION=disabled"
    $settingsArgs += "XDT_MicrosoftApplicationInsights_Mode=disabled"
}

# The site runs from a package (WEBSITE_RUN_FROM_PACKAGE=1): App Service mounts the zip that packagename.txt names, read-only.
# The new zip is stored next to the running one, so the old process keeps its own files until the restart. Unpacking over
# wwwroot replaced the DLLs under the running process and gave its last callers HTTP 500 (BadImageFormatException).
# Entra token of the signed-in az account, not the publishing password: basic authentication is turned off on the site.
$scmToken = az account get-access-token --resource https://management.azure.com --query accessToken -o tsv
if (-not $scmToken) { throw "No Azure access token for the deployment. Run 'az login'." }
$packages = "https://$WebAppName.scm.azurewebsites.net/api/vfs/data/SitePackages"
$scmHeaders = @{ Authorization = "Bearer $scmToken"; 'If-Match' = '*' }
$packageName = "projector-mcp-$(Get-Date -Format 'yyyyMMdd-HHmmss').zip"
$previousPackage = try { "$(Invoke-RestMethod -Uri "$packages/packagename.txt" -Headers $scmHeaders -TimeoutSec 60)".Trim() } catch { '' }
Write-Host "Uploading package $packageName (running now: $(if ($previousPackage) { $previousPackage } else { 'files in wwwroot' }))"
$uploaded = $false
for ($attempt = 1; $attempt -le 4 -and -not $uploaded; $attempt++) {
    curl.exe -sS -X PUT "$packages/$packageName" -H "Authorization: Bearer $scmToken" -H "If-Match: *" -H "Content-Type: application/octet-stream" --data-binary "@$deployZip" -f -o NUL -w "HTTP:%{http_code}\n"
    if ($LASTEXITCODE -eq 0) { $uploaded = $true }
    elseif ($attempt -lt 4) {
        Write-Warning "Upload attempt $attempt failed; retrying in 20 s..."
        Start-Sleep -Seconds 20
    }
}
if (-not $uploaded) { throw "The package could not be uploaded. The site is unchanged." }

# A cut-off upload would leave the site without a server, so compare the size before it is named as the one to run.
$stored = @(Invoke-RestMethod -Uri "$packages/" -Headers $scmHeaders -TimeoutSec 60)
$storedSize = ($stored | Where-Object { $_.name -eq $packageName }).size
$localSize = (Get-Item $deployZip).Length
if ($storedSize -ne $localSize) { throw "The uploaded package has $storedSize bytes instead of $localSize. The site is unchanged." }
Invoke-RestMethod -Uri "$packages/packagename.txt" -Method Put -Headers $scmHeaders -Body $packageName -ContentType 'text/plain' -TimeoutSec 60 | Out-Null

az webapp config appsettings set `
    --resource-group $ResourceGroup `
    --name $WebAppName `
    --settings @settingsArgs `
    -o none
if ($LASTEXITCODE -ne 0) { throw "Failed to merge App Service settings" }

# Validate MI wiring still present after settings merge
$miPrincipalId = az webapp identity show -g $ResourceGroup -n $WebAppName --query principalId -o tsv
$sqlCheck = az webapp config appsettings list -g $ResourceGroup -n $WebAppName --query "[?name=='Projector__SqlConnectionString'].value | [0]" -o tsv
if ($sqlCheck -notmatch 'Managed Identity') {
    throw "SQL connection string must use Managed Identity after publish."
}
Write-Host "Managed Identity principalId: $miPrincipalId (SQL uses AD Managed Identity)"

az webapp config set --resource-group $ResourceGroup --name $WebAppName --startup-file "dotnet Projector.Mcp.Server.dll serve --http" -o none

Write-Host "Restarting web app..."
az webapp restart --resource-group $ResourceGroup --name $WebAppName -o none

$baseUrl = "https://$WebAppName.azurewebsites.net"
# Right after the restart the old process still answers /health for a minute or two, so "200" is not enough:
# wait until /health reports the version that was just built.
$versionFile = Join-Path $repoRoot 'src\Projector.Mcp.Server\Hosting\ServerVersion.cs'
$expectedVersion = if ((Get-Content $versionFile -Raw) -match 'Current\s*=\s*"([^"]+)"') { $Matches[1] } else { throw "No version found in $versionFile" }
Write-Host "Waiting for $baseUrl/health to report version $expectedVersion ..."
$ok = $false
$seen = ''
for ($i = 0; $i -lt 30 -and -not $ok; $i++) {
    try {
        $health = Invoke-RestMethod -Uri "$baseUrl/health" -TimeoutSec 15
        $seen = "status=$($health.status) version=$($health.version)"
        if ($health.version -eq $expectedVersion) {
            Write-Host "Health OK: $seen" -ForegroundColor Green
            $ok = $true
        }
    }
    catch {
        $seen = $_.Exception.Message
    }
    if (-not $ok) {
        Write-Host "  not yet ($seen)"
        Start-Sleep -Seconds 10
    }
}
if (-not $ok) {
    $back = if ($previousPackage) {
        "Go back: write '$previousPackage' into $packages/packagename.txt and restart the site."
    }
    else {
        "Go back: az webapp config appsettings set -g $ResourceGroup -n $WebAppName --settings WEBSITE_RUN_FROM_PACKAGE=0 (the previous version is still in wwwroot)."
    }
    throw "After 5 minutes $baseUrl/health does not report version $expectedVersion (last: $seen). Inspect logs: az webapp log tail -g $ResourceGroup -n $WebAppName. $back"
}

# Keep the last five packages (about 30 MB each), always with the running and the previous one.
$stored | Where-Object { $_.name -like 'projector-mcp-*.zip' -and $_.name -notin $packageName, $previousPackage } |
    Sort-Object -Property name -Descending | Select-Object -Skip 3 | ForEach-Object {
        try { Invoke-RestMethod -Uri "$packages/$($_.name)" -Method Delete -Headers $scmHeaders -TimeoutSec 60 | Out-Null; Write-Host "Old package deleted: $($_.name)" }
        catch { Write-Warning "Old package $($_.name) could not be deleted: $($_.Exception.Message)" }
    }

Write-Host ""
Write-Host "Published: $baseUrl"
Write-Host "MCP:       $baseUrl/mcp"
Write-Host "Key Vault $KeyVaultName and RG $ResourceGroup were not deleted."
