using System.Net;
using Fleans.Application;
using Fleans.Infrastructure;
using Fleans.Persistence.PostgreSql;
using Fleans.Persistence.Sqlite;
using Fleans.ServiceDefaults;
using Fleans.ServiceDefaults.Authorization;
using Fleans.ServiceDefaults.Clustering;
using Fleans.Web.Components;
using Fleans.Web.Security;
using Fleans.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Orleans.Dashboard;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// Add service defaults first (includes service discovery for Aspire)
builder.AddServiceDefaults();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Add Fluent UI services
builder.Services.AddFluentUIComponents();
builder.Services.AddScoped<ThemeService>();

builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    string[] cultures = ["en", "ru"];
    options.SetDefaultCulture("en")
        .AddSupportedCultures(cultures)
        .AddSupportedUICultures(cultures);
    // English until explicitly selected; browser headers and query strings must not
    // silently override a saved preference or the default language (#971).
    options.RequestCultureProviders = [new CookieRequestCultureProvider()];
    options.ApplyCurrentCultureToResponseHeaders = true;
});

// Add Application and Infrastructure services
builder.Services.AddApplication();
builder.Services.AddInfrastructure();

// EF Core persistence — provider selected by Persistence:Provider config key (default: Sqlite)
builder.AddFleansPersistence();

// The orleans-redis client (and its /health check) only when the membership table is on Redis.
var redisRegistered = builder.AddFleansRedisClient(FleansHostKind.Client);

// Orleans client with Dashboard UI. The gateway list comes from the same membership table as the
// silos (Fleans:Clustering:Provider, #885); under Aspire, Orleans' own config wires it instead.
builder.UseOrleansClient(clientBuilder =>
{
    clientBuilder.AddFleansClustering(builder.Configuration);
    clientBuilder.AddDashboard();
});

// Authentication — opt-in: only enabled when both Authority and ClientId are configured.
// Single source of truth (D2a). Mirrors Fleans.Api's Authentication section name so the
// same Aspire parameter block can configure both services against the same IdP.
var authAuthority = builder.Configuration["Authentication:Authority"];
var authClientId = builder.Configuration["Authentication:ClientId"];
var authEnabled = !string.IsNullOrEmpty(authAuthority) && !string.IsNullOrEmpty(authClientId);
// An Authority without a ClientId is a half-configured sign-in, never a wish to run open (#1176).
if (!string.IsNullOrEmpty(authAuthority) && !authEnabled)
    throw new InvalidOperationException(
        "Fleans.Web: Authentication:Authority is set but Authentication:ClientId is not; the Admin UI needs both to sign users in.");
// Outside Development a host without authentication must say so (Authentication:AllowAnonymous).
var anonymous = FleansAuthorizationExtensions.EnsureAuthenticationOrOptOut(
    builder.Configuration, builder.Environment, authEnabled, "Fleans.Web",
    "Authentication:Authority and Authentication:ClientId");
// The editor's AI assistant panel (#1015) — shown only when a backend endpoint is configured.
var assistantEnabled = !string.IsNullOrWhiteSpace(builder.Configuration[$"{AssistantOptions.SectionName}:Endpoint"]);

builder.Services.AddSingleton(new AuthOptions(authEnabled, authAuthority ?? "", authClientId ?? ""));

if (authEnabled)
{
    var cookieMinutes = builder.Configuration.GetValue("Authentication:CookieExpireMinutes", 60);

    builder.Services
        .AddAuthentication(o =>
        {
            o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(o =>
        {
            o.ExpireTimeSpan = TimeSpan.FromMinutes(cookieMinutes);
            o.SlidingExpiration = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            // A signed-in user without the page's role (#720) — not the default /Account/AccessDenied.
            o.AccessDeniedPath = "/access-denied";
        })
        .AddOpenIdConnect(o =>
        {
            o.Authority = authAuthority;
            o.ClientId = authClientId;
            o.ClientSecret = builder.Configuration["Authentication:ClientSecret"];
            o.ResponseType = "code";
            o.UsePkce = true;
            // The only token consumer is the assistant panel, which forwards the access token to its
            // backend (AssistantTokenHandler); without it, keep the cookie small. No refresh wiring (D13).
            o.SaveTokens = assistantEnabled;
            // Keycloak omits email/name from the ID token in default config — backfill from UserInfo.
            o.GetClaimsFromUserInfoEndpoint = true;
            o.RequireHttpsMetadata = builder.Configuration.GetValue("Authentication:RequireHttpsMetadata", true);
            o.Scope.Add("openid");
            o.Scope.Add("profile");
            o.Scope.Add("email");
            o.TokenValidationParameters.NameClaimType = "preferred_username";
            // Role policies (#720): same claim as the API (Authentication:RoleClaim, default `roles`).
            // Kept when it only arrives from UserInfo, like the groups claim below.
            var roleClaim = FleansAuthorizationExtensions.ResolveRoleClaim(builder.Configuration);
            o.TokenValidationParameters.RoleClaimType = roleClaim;
            o.ClaimActions.MapJsonKey(roleClaim, roleClaim);
            // Deploy reviewer groups (#900): keep the groups claim when it only arrives from UserInfo
            // (array values become one claim each). Same claim name as the API's group resolver.
            var groupsClaim = builder.Configuration["Authentication:GroupsClaim"] ?? "groups";
            o.ClaimActions.MapJsonKey(groupsClaim, groupsClaim);
        });

    builder.Services.AddAuthorizationBuilder()
        .SetFallbackPolicy(new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build());

    // Multi-instance support: persist Data Protection keys to the keyed orleans-redis multiplexer
    // so cookies issued by replica A decrypt on replica B (D10). Configured via
    // KeyManagementOptions because PersistKeysToStackExchangeRedis lacks an
    // IServiceProvider-aware overload for keyed Redis resolution. Without Redis the keys stay
    // in the pod (ASP.NET Core's default key ring), so run a single Web replica.
    builder.Services.AddDataProtection().SetApplicationName("Fleans.Web");
    if (redisRegistered)
    {
        builder.Services.AddOptions<KeyManagementOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
            {
                var multiplexer = sp.GetRequiredKeyedService<IConnectionMultiplexer>(FleansRedisExtensions.ConnectionName);
                opts.XmlRepository = new RedisXmlRepository(
                    () => multiplexer.GetDatabase(),
                    "fleans-web-dataprotection-keys");
            });
    }
}

// Role policies (#720) on pages and admin-only actions. Registered either way — pages name the
// policies — but with auth off every policy allows everyone.
builder.Services.AddFleansRolePolicies(builder.Configuration, authEnabled);
builder.Services.AddCascadingAuthenticationState();

// Deploy approvals + promotion to other environments (#900). The approval policy
// (Fleans:Deployments) is bound by AddApplication; Fleans:Environment is Admin-UI-only.
builder.Services.AddScoped<ActingUser>();
builder.Services.AddOptions<EnvironmentOptions>()
    .BindConfiguration(EnvironmentOptions.SectionName)
    .Validate(o => o.PromotionTargets.All(t =>
            !string.IsNullOrWhiteSpace(t.Name) && Uri.TryCreate(t.ApiUrl, UriKind.Absolute, out _)),
        "Every Fleans:Environment:PromotionTargets entry needs a Name and an absolute ApiUrl.")
    .Validate(o => o.PromotionTargets.Select(t => t.Name).Distinct().Count() == o.PromotionTargets.Count,
        "Fleans:Environment:PromotionTargets names must be unique.")
    .Validate(o => o.PromotionTargets.All(t =>
            !t.UsesClientCredentials || Uri.TryCreate(t.TokenUrl, UriKind.Absolute, out _)),
        "A Fleans:Environment:PromotionTargets entry with a ClientId needs an absolute TokenUrl.")
    .ValidateOnStart();
builder.Services.AddHttpClient(EnvironmentClient.HttpClientName);
builder.Services.AddSingleton<EnvironmentClient>();

// AI assistant backend (#1015): reached over HTTP + SSE, like the environments above.
builder.Services.AddOptions<AssistantOptions>()
    .BindConfiguration(AssistantOptions.SectionName)
    .Validate(o => !o.IsEnabled || (Uri.TryCreate(o.Endpoint, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)),
        "Fleans:Assistant:Endpoint must be an absolute http(s) URL.")
    .Validate(o => o.Timeout > TimeSpan.Zero, "Fleans:Assistant:Timeout must be positive.")
    .ValidateOnStart();
// No standard resilience handler: a chat call is long and not idempotent — retrying a 429 or 5xx
// would bill the backend's model twice, and its 10 s attempt timeout cuts slow first tokens.
// AssistantOptions.Timeout bounds the whole response, event stream included.
// RemoveAllResilienceHandlers is [Experimental]; tuning the standard pipeline instead would mean
// re-validating its timeout/sampling rules for every option.
#pragma warning disable EXTEXP0001
var assistantHttp = builder.Services.AddHttpClient(HttpAssistantClient.HttpClientName)
    .RemoveAllResilienceHandlers()
    .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan);
#pragma warning restore EXTEXP0001
if (authEnabled)
{
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddTransient<AssistantTokenHandler>();
    assistantHttp.AddHttpMessageHandler<AssistantTokenHandler>();
}
builder.Services.AddSingleton<HttpAssistantClient>();
builder.Services.AddScoped<EditorAssistant>();
builder.Services.AddScoped<KnowledgeAccess>();

var app = builder.Build();

if (anonymous)
    app.Logger.LogWarning(
        "Fleans.Web runs WITHOUT authentication: anyone who reaches it can deploy and run processes. " +
        "Use this only on a trusted network.");

await app.EnsureDatabaseSchemaAsync();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

if (authEnabled)
{
    // D12 — Forwarded headers for reverse-proxy deployments. Empty allowlists = headers ignored
    // (avoids spoofing from untrusted networks). CIDR strings parsed by System.Net.IPNetwork
    // (the canonical .NET 8+ type; Microsoft.AspNetCore.HttpOverrides.IPNetwork is deprecated).
    var fwdOptions = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
    };
    foreach (var ip in builder.Configuration.GetSection("Authentication:KnownProxies").Get<string[]>() ?? [])
    {
        fwdOptions.KnownProxies.Add(IPAddress.Parse(ip));
    }
    foreach (var net in builder.Configuration.GetSection("Authentication:KnownNetworks").Get<string[]>() ?? [])
    {
        fwdOptions.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(net));
    }
    app.UseForwardedHeaders(fwdOptions);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseRequestLocalization();

app.UseAntiforgery();

if (authEnabled)
    app.UseAuthentication();
// Always on: pages carry [Authorize(Policy = ...)] (#720), which endpoint routing refuses to run
// without this middleware. With auth off the policies allow everyone.
app.UseAuthorization();

app.MapStaticAssets();
// A real HTTP response is required to write a cookie; an interactive Blazor circuit
// cannot change response headers. Reloading also creates the circuit in the new culture.
app.MapGet("/Culture/Set", (string culture, string? returnUrl, HttpContext context,
    IOptions<RequestLocalizationOptions> localization) =>
{
    if (localization.Value.SupportedUICultures?.Any(c => c.Name == culture) != true)
        return Results.BadRequest("Unsupported language.");

    context.Response.Cookies.Append(
        CookieRequestCultureProvider.DefaultCookieName,
        CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
        new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddYears(1),
            IsEssential = true,
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/"
        });
    return Results.LocalRedirect(IsLocalUrl(returnUrl) ? returnUrl! : "/settings");
});
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (authEnabled)
{
    // D6 — Login challenge (anonymous, externally reachable).
    app.MapGet("/Account/Login", (string? returnUrl, HttpContext ctx) =>
    {
        var safe = IsLocalUrl(returnUrl) ? returnUrl! : "/";
        return Results.Challenge(
            new AuthenticationProperties { RedirectUri = safe },
            [OpenIdConnectDefaults.AuthenticationScheme]);
    }).AllowAnonymous();

    // D6 — Logout (antiforgery-protected POST per D8; the NavMenu form binds the token).
    app.MapPost("/Account/Logout", (HttpContext ctx) =>
        Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme,
             OpenIdConnectDefaults.AuthenticationScheme]));

    // D4 — Orleans Dashboard does not honour [Authorize]; gate it explicitly before MapOrleansDashboard.
    // Admin only (#1180): it shows the cluster's topology, grain types and call statistics.
    app.UseWhen(
        ctx => ctx.Request.Path.StartsWithSegments("/dashboard"),
        branch => branch.Use(async (ctx, next) =>
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
            {
                await ctx.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme);
                return;
            }
            var authorization = ctx.RequestServices.GetRequiredService<IAuthorizationService>();
            if (!(await authorization.AuthorizeAsync(ctx.User, FleansPolicies.RequireAdmin)).Succeeded)
            {
                await ctx.ForbidAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }
            await next();
        }));

    // Orleans Dashboard at /dashboard — mapped only when the explicit auth gate
    // above is installed. With auth off, MapOrleansDashboard would expose silo
    // membership, grain counts, and live call graphs to anyone reachable.
    app.MapOrleansDashboard(routePrefix: "/dashboard");
}
else if (app.Environment.IsDevelopment())
{
    // Development convenience: keep the dashboard available for local debugging
    // (Aspire dev loop, Combined silo). Log a loud warning so an operator who
    // accidentally points a Development build at a multi-tenant cluster notices
    // what they just shipped. Staging/Production with auth disabled get no
    // dashboard at all — the only way to expose it is to enable auth.
    app.Logger.LogWarning(
        "Orleans Dashboard is mounted at /dashboard WITHOUT authentication " +
        "(Development environment, auth disabled). Do not expose this listener " +
        "to untrusted networks.");
    app.MapOrleansDashboard(routePrefix: "/dashboard");
}

app.MapDefaultEndpoints();

app.Run();

// D6 — local-URL predicate. Same shape as Microsoft.AspNetCore.Mvc.IUrlHelper.IsLocalUrl,
// expressed as a free static so the minimal-API delegate compiles without an IUrlHelper dependency.
// Rejects null/empty, paths without a leading '/', protocol-relative ("//evil.com"), and
// back-slash-escape ("/\evil.com") shapes. '\\' in source is one backslash character.
static bool IsLocalUrl(string? url) =>
    !string.IsNullOrEmpty(url)
    && url[0] == '/'
    && (url.Length == 1
        || (url[1] != '/' && url[1] != '\\'));
