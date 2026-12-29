using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Server;
using OpenTelemetry.Instrumentation.Http;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Projector.ApiClient;
using Projector.Application;
using Projector.Application.Persistence;
using Projector.Mcp.Server.Auth;
using Projector.Mcp.Server.Cli;
using Projector.Mcp.Server.Hosting;
using Projector.Mcp.Server.Tools;

namespace Projector.Mcp.Server;

/// <summary>
/// Builds the Streamable HTTP MCP host. Used by CLI <c>serve --http</c> and tests.
/// </summary>
public static class ProjectorMcpHttpHost
{
    public static async Task<WebApplication> CreateAsync(
        string[]? args = null,
        Action<IWebHostBuilder>? configureWebHost = null,
        CancellationToken cancellationToken = default)
    {
        var onAppService = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID"));

        // App Service must run as Production even if app settings were wiped (defaults localhost otherwise).
        var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? (onAppService ? "Production" : "Development");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args ?? [],
            EnvironmentName = environmentName
        });

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);
        configureWebHost?.Invoke(builder.WebHost);

        if (configureWebHost is null
            && !onAppService
            && !string.Equals(
                System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name,
                "testhost",
                StringComparison.OrdinalIgnoreCase))
        {
            builder.WebHost.UseUrls("http://127.0.0.1:5180");
        }

        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        // Application Insights via Azure Monitor OpenTelemetry (HTTP + SQL Client dependencies).
        var aiConnection = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]
            ?? builder.Configuration["ApplicationInsights:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(aiConnection))
        {
            // Keep every trace. The distro's default is rate-limited sampling at 5 traces per second, and the logs of a
            // dropped trace are dropped with it: a client that calls several tools at once lost whole calls in the logs
            // (15 parallel calls, 5 without any log line). Traffic is small, so sample 100% instead.
            builder.Services.AddOpenTelemetry()
                .UseAzureMonitor(o =>
                {
                    o.ConnectionString = aiConnection;
                    o.SamplingRatio = 1.0F;
                    o.TracesPerSecond = null;
                })
                .WithTracing(t => t.AddSqlClientInstrumentation());

            // Scopes (tool, client, user; see ToolCallLogFilter) become custom dimensions on every log line of a call.
            builder.Services.Configure<OpenTelemetryLoggerOptions>(o => o.IncludeScopes = true);

            // Every Projector call goes to the same URL; name the dependency after its SOAP action instead.
            builder.Services.Configure<HttpClientTraceInstrumentationOptions>(o =>
                o.EnrichWithHttpRequestMessage = ProjectorTelemetry.EnrichProjectorCall);
        }

        await ConfigureServicesAsync(builder.Services, builder.Configuration, builder.Environment);

        var projectorOptions = builder.Configuration.GetSection(ProjectorOptions.SectionName).Get<ProjectorOptions>()
            ?? new ProjectorOptions();

        EnsurePublicOriginAllowed(projectorOptions);
        builder.Services.PostConfigure<ProjectorOptions>(EnsurePublicOriginAllowed);

        if (builder.Environment.IsProduction()
            && string.IsNullOrWhiteSpace(projectorOptions.JwtSigningKey))
        {
            throw new InvalidOperationException(
                "Production requires Projector:JwtSigningKey from Key Vault (ProjectorMcpJwtSigningKey).");
        }

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient("EntraToken");
        builder.Services.AddHttpClient(EntraUserCheck.HttpClientName);
        builder.Services.AddSingleton<IGraphTokenSource, GraphTokenSource>();
        builder.Services.AddSingleton<EntraUserCheck>();
        builder.Services.AddSingleton<McpJwtIssuer>();
        builder.Services.AddSingleton<ReceiptUploadTickets>();
        builder.Services.AddSingleton<Projector.Application.Tools.IReceiptUploadTickets>(sp => sp.GetRequiredService<ReceiptUploadTickets>());
        builder.Services.AddComponentHealth();

        builder.Services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
            })
            .AddJwtBearer()
            .AddMcp(options =>
            {
                var baseUrl = projectorOptions.PublicBaseUrl.TrimEnd('/');
                options.ResourceMetadata = new()
                {
                    Resource = projectorOptions.McpAudience.Contains("://", StringComparison.Ordinal)
                        ? projectorOptions.McpAudience
                        : $"{baseUrl}/mcp",
                    AuthorizationServers = { baseUrl },
                    ScopesSupported = { projectorOptions.McpScope, "mcp:tools" }
                };
            });

        builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<McpJwtIssuer>((options, issuer) =>
            {
                options.TokenValidationParameters = issuer.CreateValidationParameters();
            });

        builder.Services.AddAuthorization();

        builder.Services.AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = ServerVersion.Name, Version = ServerVersion.Current };
            })
            .WithHttpTransport(options =>
            {
                options.SessionMode = HttpServerSessionMode.Stateless;
            })
            .AddAuthorizationFilters()
            .WithToolsFromAssembly()
            .WithRequestFilters(filters => filters.AddCallToolFilter(ToolCallLogFilter.Filter).AddCallToolFilter(CopilotToolNameFilter.Filter).AddCallToolFilter(ReportAccessFilter.CallFilter).AddCallToolFilter(ToolSwitchFilter.CallFilter).AddCallToolFilter(ToolArgumentFilter.Filter).AddListToolsFilter(ReportAccessFilter.ListFilter).AddListToolsFilter(ToolSwitchFilter.ListFilter).AddListToolsFilter(FileInputSchemaFilter.ListFilter))
            .WithResourcesFromAssembly()
            .WithPromptsFromAssembly();

        builder.Services.AddCors(options =>
        {
            options.AddPolicy("McpCors", policy =>
            {
                policy.SetIsOriginAllowed(origin =>
                    {
                        if (string.IsNullOrEmpty(origin) || origin == "null")
                        {
                            return true;
                        }

                        return projectorOptions.AllowedOrigins.Any(a =>
                            string.Equals(a, origin, StringComparison.OrdinalIgnoreCase));
                    })
                    .AllowAnyHeader()
                    .AllowAnyMethod();
            });
        });

        var app = builder.Build();

        projectorOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ProjectorOptions>>().Value;

        if (projectorOptions.UseSqlTokenStore)
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetService<ProjectorTokenDbContext>();
            if (db is not null)
            {
                await db.Database.EnsureCreatedAsync(cancellationToken);
            }
        }

        var publicHttps = projectorOptions.PublicBaseUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;
        app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            // The OAuth callbacks carry codes in the URL: never send it on to another site.
            headers["Referrer-Policy"] = "no-referrer";
            if (publicHttps)
            {
                headers.StrictTransportSecurity = "max-age=31536000";
            }

            return next(context);
        });

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                var origin = context.Request.Headers.Origin.ToString();
                if (!string.IsNullOrEmpty(origin)
                    && origin != "null"
                    && !projectorOptions.AllowedOrigins.Any(a =>
                        string.Equals(a, origin, StringComparison.OrdinalIgnoreCase)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Invalid Origin", context.RequestAborted);
                    return;
                }
            }

            await next();
        });

        app.UseCors("McpCors");
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet("/", () => Results.Json(new
        {
            name = ServerVersion.Name,
            version = ServerVersion.Current,
            mcp = "/mcp",
            oauthAuthorize = "/oauth/authorize",
            oauthToken = "/oauth/token",
            entraCallback = "/oauth/entra/callback",
            projectorCallback = "/oauth/projector/callback",
            requestedScopes = projectorOptions.RequestedScopes,
            docs = "See README.md and infrastructure/README.md"
        }));

        // The version is public (the repository and its releases are), so one call without a token shows what runs.
        // Liveness only (App Service health check path): it links to the component checks but never runs them.
        app.MapGet("/health", () => Results.Ok(new { status = "ok", version = ServerVersion.Current, components = ComponentHealth.Path }));
        app.MapComponentHealth();

        app.MapOAuthBroker();
        app.MapReceiptUpload();
        app.MapMcp("/mcp").RequireAuthorization().RequireCors("McpCors");

        return app;
    }

    private static void EnsurePublicOriginAllowed(ProjectorOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.PublicBaseUrl))
        {
            return;
        }

        var baseUrl = options.PublicBaseUrl.TrimEnd('/');
        if (options.AllowedOrigins.Any(a => string.Equals(a, baseUrl, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        options.AllowedOrigins = options.AllowedOrigins
            .Append(baseUrl)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static async Task ConfigureServicesAsync(
        IServiceCollection services,
        ConfigurationManager configuration,
        IHostEnvironment? environment = null)
    {
        using var bootstrapLoggerFactory = LoggerFactory.Create(b => b
            // stderr: in stdio mode stdout carries the MCP messages, and the pws / tool CLIs print their result there.
            .AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace)
            .SetMinimumLevel(LogLevel.Information));
        var bootstrapLogger = bootstrapLoggerFactory.CreateLogger("KeyVault");
        await KeyVaultSecretsLoader.ApplyAsync(configuration, bootstrapLogger, environment);

        services.AddOptions<ProjectorOptions>()
            .Bind(configuration.GetSection(ProjectorOptions.SectionName))
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.AccountCode),
                "Projector:AccountCode is required (your Projector account/company code).")
            .ValidateOnStart();
        services.AddProjectorApplication(configuration);
        services.AddProjectorApiClient();
        services.AddSingleton<ToolCliRunner>();
        services.AddSingleton<PwsCliRunner>();
        services.AddSingleton<ConnectionResolver>();
        services.AddSingleton<Projector.Mcp.Server.Resources.ProjectorLiveResources>();
        services.AddHttpContextAccessor();
    }
}
