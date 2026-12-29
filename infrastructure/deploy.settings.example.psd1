# Copy to deploy.settings.psd1 (git-ignored) and fill in. Used by Deploy-Infrastructure.ps1 and Publish-App.ps1.
@{
    # --- Required ---
    ResourceGroup = 'rg-projector-mcp'          # must already exist
    WebAppName    = 'contoso-projector-mcp'     # globally unique -> https://<WebAppName>.azurewebsites.net
    KeyVaultName  = 'contoso-projector-kv'      # must already exist and hold the Projector OAuth secrets
    SqlServerName = 'contoso-projector-mcp-sql' # globally unique
    AccountCode   = 'Contoso'                   # your Projector account (company) code

    # --- Optional (empty = default) ---
    SubscriptionId     = ''                     # default: current `az account show`
    Location           = ''                     # default: resource group region
    SqlLocation        = ''                     # default: Location
    AppServicePlanName = ''                     # default: <WebAppName>-plan
    AppServiceSku      = 'B1'
    SqlDatabaseName    = 'ProjectorMcp'
    EntraHopAppName    = 'Projector-MCP-EntraHop'     # Entra app for the optional tenant sign-in step
    McpOAuthAppName    = 'Projector-MCP-OAuthClient'  # Entra app used as the static client for M365 Copilot

    # Extra MCP client redirect URIs to allow (e.g. a Copilot Studio connector callback).
    AllowedMcpRedirectUris = @()

    # Microsoft Graph application roles for the web app's managed identity, e.g. @('User.Read.All').
    # Assigned by Deploy-Infrastructure.ps1 (needs Privileged Role Administrator or Global Administrator);
    # a failure only warns. Empty = none.
    ManagedIdentityGraphAppRoles = @()

    # Who sees the get_report tool: '*' = everyone, or Entra object ids separated by ';'. Empty = nobody
    # (Publish-App.ps1 then leaves the App Service setting as it is).
    GetReportUsers = ''

    # Tools switched off for everyone, separated by ';', e.g. 'save_booking'. 'save_booking.create_task' switches off
    # only the creation of project tasks. Empty = every tool is on.
    # In a hurry: az webapp config appsettings set ... --settings "Projector__DisabledTools=save_booking"; then put
    # the same value here, or Publish-App.ps1 stops.
    DisabledTools = ''

    # Accept a sign-in only in the browser that started it. $false only when a client can't keep cookies.
    RequireSameBrowserSignIn = $true

    # Folder with your own reference catalogs (*.json) that replace the samples in
    # src/Projector.Mcp.Server/resources/catalogs at publish time. Relative to this file.
    CatalogsPath = ''
}
