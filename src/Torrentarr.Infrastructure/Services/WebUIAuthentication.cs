using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public static class WebUIAuthentication
{
    private const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    private const string OidcScheme = OpenIdConnectDefaults.AuthenticationScheme;
    private const string OidcStamp = "torrentarr:oidc";
    private const string LocalStamp = "torrentarr:local";
    private const string SessionId = "torrentarr:session";
    private const string CsrfHeader = "X-CSRF-Token";

    public static void AddWebUIAuthentication(this IServiceCollection services, TorrentarrConfig config, string basePath)
    {
        var oidcPolicy = new OidcPolicy(config);
        services.AddSingleton(oidcPolicy);
        var sessions = new BrowserSessions();
        services.AddSingleton(sessions);
        var keyPath = Directory.CreateDirectory(Path.Combine(basePath, "data-protection-keys"));
        services.AddDataProtection().PersistKeysToFileSystem(keyPath).SetApplicationName("Torrentarr");
        services.AddLogging(logging => logging.AddFilter(
            "Microsoft.AspNetCore.Authentication.OpenIdConnect", LogLevel.Warning));
        services.AddAntiforgery(options =>
        {
            options.HeaderName = CsrfHeader;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });

        services.AddAuthentication(CookieScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "torrentarr_session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                var urlBase = UrlBaseHelper.NormalizeUrlBase(config.WebUI.UrlBase);
                if (urlBase.Length > 0) options.Cookie.Path = urlBase + "/";
                options.LoginPath = UrlBaseHelper.WithUrlBase(urlBase, "/login");
                options.AccessDeniedPath = options.LoginPath;
                options.Events.OnSigningIn = context =>
                {
                    if (context.Properties.Items.ContainsKey(OidcStamp))
                        context.CookieOptions.Secure = true;
                    var expires = context.Properties.ExpiresUtc ?? DateTimeOffset.UtcNow + options.ExpireTimeSpan;
                    context.Properties.ExpiresUtc = expires;
                    context.Properties.Items[SessionId] = sessions.Create(expires);
                    return Task.CompletedTask;
                };
                options.SlidingExpiration = false;
                options.Events.OnValidatePrincipal = context =>
                {
                    var items = context.Properties.Items;
                    bool valid;
                    if (items.TryGetValue(OidcStamp, out var stamp))
                    {
                        var generation = oidcPolicy.Current();
                        valid = context.Request.IsHttps && ConfiguredOidc(config.LatestWebUI) != null &&
                            stamp == generation.Id && context.Properties.ExpiresUtc != null;
                        if (valid)
                            AttachStream(generation.Revoked.Token);
                    }
                    else
                    {
                        var local = oidcPolicy.CurrentLocal();
                        valid = config.LatestWebUI.LocalAuthEnabled && items.TryGetValue(LocalStamp, out stamp)
                            && stamp == local.Stamp;
                        if (valid)
                            AttachStream(local.Revoked);
                    }
                    if (!valid) context.RejectPrincipal();
                    return Task.CompletedTask;

                    void AttachStream(CancellationToken policy)
                    {
                        if (!items.TryGetValue(SessionId, out var id) || context.Properties.ExpiresUtc is not { } expires
                            || expires <= DateTimeOffset.UtcNow
                            || !sessions.TryGet(id, out var session) || policy.IsCancellationRequested)
                        {
                            valid = false;
                            return;
                        }
                        context.HttpContext.Features.Set(new WebUIStreamAuthorization(policy, expires, session));
                    }
                };
            })
            .AddOpenIdConnect(OidcScheme, options =>
            {
                var generation = oidcPolicy.Current();
                var oidc = ConfiguredOidc(generation.Settings);
                options.Authority = oidc?.Authority.TrimEnd('/') ?? "https://localhost";
                options.ClientId = oidc?.ClientId ?? "disabled";
                options.ClientSecret = oidc?.ClientSecret;
                options.CallbackPath = oidc?.CallbackPath ?? "/signin-oidc";
                options.RemoteSignOutPath = PathString.Empty;
                options.SignedOutCallbackPath = PathString.Empty;
                options.SignInScheme = CookieScheme;
                options.ResponseType = "code";
                options.UsePkce = true;
                options.RequireHttpsMetadata = true;
                options.BackchannelHttpHandler = new HttpsOidcBackchannel();
                options.SaveTokens = false;
                options.MapInboundClaims = false;
                options.Scope.Clear();
                foreach (var scope in Scopes(oidc))
                    options.Scope.Add(scope);
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    if (context.Request.IsHttps && ConfiguredOidc(config.LatestWebUI) != null &&
                        MatchesOidcSettings(context.Properties, generation, oidcPolicy) &&
                        IsHttpsEndpoint(context.ProtocolMessage.IssuerAddress))
                        return Task.CompletedTask;

                    context.HandleResponse();
                    return Results.Problem("OIDC sign-in is unavailable.", statusCode: StatusCodes.Status400BadRequest)
                        .ExecuteAsync(context.HttpContext);
                };
                options.Events.OnMessageReceived = context =>
                {
                    if (!context.Request.IsHttps || ConfiguredOidc(config.LatestWebUI) == null)
                        context.Fail("OIDC sign-in is unavailable.");
                    else if (!string.IsNullOrEmpty(context.ProtocolMessage?.IdToken) ||
                             !string.IsNullOrEmpty(context.ProtocolMessage?.AccessToken))
                        context.Fail("OIDC sign-in requires an authorization code.");
                    return Task.CompletedTask;
                };
                options.Events.OnAuthorizationCodeReceived = context =>
                {
                    if (!MatchesOidcSettings(context.Properties, generation, oidcPolicy))
                        context.Fail("OIDC settings changed during sign-in.");
                    return Task.CompletedTask;
                };
                options.Events.OnTokenValidated = context =>
                {
                    // The framework permits unsigned ID tokens from a TLS token endpoint by default.
                    if (string.IsNullOrEmpty(context.SecurityToken.RawSignature))
                        context.Fail("OIDC sign-in requires a signed ID token.");
                    return Task.CompletedTask;
                };
                options.Events.OnTicketReceived = context =>
                {
                    var current = config.LatestWebUI;
                    var policy = ConfiguredOidc(current);
                    if (policy == null || !MatchesOidcSettings(context.Properties, generation, oidcPolicy)
                        || context.Principal?.HasClaim(claim => claim.Type == policy.AdminClaimType &&
                                                               claim.Value == policy.AdminClaimValue) != true)
                    {
                        context.HandleResponse();
                        return Results.Problem("OIDC sign-in is unavailable for this identity.",
                            statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context.HttpContext);
                    }

                    context.Properties!.ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8);
                    context.Properties.AllowRefresh = false;
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse();
                    return Results.Problem("OIDC sign-in failed.", statusCode: StatusCodes.Status400BadRequest)
                        .ExecuteAsync(context.HttpContext);
                };
            });
    }

    public static void WatchWebUIAuthentication(this IServiceProvider services)
    {
        services.GetRequiredService<IConfigReloader>().ConfigReloaded += (_, args) =>
        {
            if (args.Success) services.RefreshWebUIAuthentication();
        };
    }

    public static void RefreshWebUIAuthentication(this IServiceProvider services)
    {
        services.GetRequiredService<OidcPolicy>().Current();
        services.GetRequiredService<OidcPolicy>().CurrentLocal();
        services.GetRequiredService<OidcPolicy>().CurrentBearer();
        services.GetRequiredService<IOptionsMonitorCache<OpenIdConnectOptions>>().Clear();
        services.GetRequiredService<IOptionsMonitorCache<CookieAuthenticationOptions>>().Clear();
    }

    public static CancellationTokenSource CreateWebUIStreamLifetime(this HttpContext context,
        CancellationToken additionalCancellation = default)
    {
        var authorization = context.Features.Get<WebUIStreamAuthorization>();
        if (authorization == null)
            return CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, additionalCancellation);

        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, additionalCancellation, authorization.PolicyRevoked, authorization.SessionRevoked);
        if (authorization.ExpiresUtc is { } expires)
        {
            var remaining = expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) lifetime.Cancel();
            else lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
        }
        return lifetime;
    }

    internal static bool HasCurrentWebUIStreamPolicy(this HttpContext context)
    {
        var authorization = context.Features.Get<WebUIStreamAuthorization>();
        if (authorization == null) return true;
        var policy = context.RequestServices.GetRequiredService<OidcPolicy>();
        policy.Current();
        policy.CurrentLocal();
        policy.CurrentBearer();
        return !authorization.PolicyRevoked.IsCancellationRequested && !authorization.SessionRevoked.IsCancellationRequested
            && (authorization.ExpiresUtc == null || authorization.ExpiresUtc > DateTimeOffset.UtcNow);
    }

    private static bool AllowsOpenAccess(HttpContext context, WebUIConfig web) =>
        context.Features.Get<LiveWebConfiguration>()?.AllowsOpenAccess(web,
            context.Connection.LocalIpAddress, context.Connection.LocalPort) ?? web.AuthDisabled;

    public static void UseWebUIAccessControl(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var web = context.RequestServices.GetRequiredService<TorrentarrConfig>().WebUI;
        var request = context.Request;
        var path = request.Path.Value ?? "";
        var api = path.StartsWith("/api", StringComparison.OrdinalIgnoreCase);
        var openAccess = AllowsOpenAccess(context, web);
        var bearer = WebUIAuthHelpers.GetBearerToken(request);
        var headerToken = request.Headers.ContainsKey("Authorization");
        var token = headerToken ? bearer : WebUIAuthHelpers.TryGetQueryToken(request, web);
        var bearerPolicy = context.RequestServices.GetService<OidcPolicy>()?.CurrentBearer();
        if (bearerPolicy is { } current && MatchesToken(token, current.Settings)
            && (headerToken || current.Settings.AllowsInsecureTokenQuery)
            && !current.Revoked.IsCancellationRequested && (headerToken || !current.QueryRevoked.IsCancellationRequested))
        {
            context.Features.Set(new WebUIStreamAuthorization(current.Revoked,
                SessionRevoked: headerToken ? default : current.QueryRevoked));
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "api")], "Bearer"));
            await next(context);
            return;
        }

        if (!api)
        {
            var authenticated = context.User.Identity?.IsAuthenticated == true;
            var logout = request.Path.Equals("/web/logout", StringComparison.OrdinalIgnoreCase);
            if (authenticated && (!openAccess || logout)
                && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
                && !HttpMethods.IsOptions(request.Method)
                && !request.Path.Equals("/web/auth/set-password", StringComparison.OrdinalIgnoreCase)
                && !await ValidateAntiforgeryAsync(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Invalid antiforgery token" });
                return;
            }

            var admitted = authenticated || WebUIAuthHelpers.IsPublicPath(path, request.Method);
            if (!admitted && openAccess)
            {
                var policyRevoked = context.RequestServices.GetRequiredService<OidcPolicy>().GetOpenAccessToken();
                if (!policyRevoked.IsCancellationRequested)
                {
                    context.Features.Set(new WebUIStreamAuthorization(policyRevoked));
                    admitted = true;
                }
            }

            if (admitted)
            {
                await next(context);
                return;
            }
        }

        if (api || request.Headers.Accept.Any(value => value?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
            return;
        }

        context.Response.Redirect(UrlBaseHelper.WithUrlBase(UrlBaseHelper.NormalizeUrlBase(web.UrlBase), "/login"));
    });

    public static void MapWebUIAuthentication(this IEndpointRouteBuilder app)
    {
        app.MapGet("/web/session", (HttpContext context, IAntiforgery antiforgery, TorrentarrConfig config) =>
        {
            var authenticated = context.User.Identity?.IsAuthenticated == true;
            var cookieAuthenticated = authenticated && context.User.Identity?.AuthenticationType != "Bearer";
            var csrfToken = cookieAuthenticated ? antiforgery.GetAndStoreTokens(context).RequestToken : null;
            var web = config.WebUI;
            var authenticationRequired = !AllowsOpenAccess(context, web);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                authenticated,
                cookieAuthenticated,
                csrfToken,
                auth_required = authenticationRequired,
                local_auth_enabled = web.LocalAuthEnabled,
                oidc_enabled = web.OIDCEnabled,
                setup_required = authenticationRequired && web.LocalAuthEnabled && string.IsNullOrEmpty(web.PasswordHash),
                url_base = UrlBaseHelper.NormalizeUrlBase(web.UrlBase)
            });
        });

        app.MapGet("/web/token", ApiTokenResponse);
        app.MapGet("/api/token", ApiTokenResponse);

        app.MapGet("/web/logout", (HttpContext context) =>
        {
            context.Response.Headers.Allow = "POST";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        });
        app.MapPost("/web/logout", async (HttpContext context, TorrentarrConfig config) =>
        {
            var ticket = await context.AuthenticateAsync(CookieScheme);
            if (ticket.Properties?.Items.TryGetValue(SessionId, out var id) == true)
                context.RequestServices.GetRequiredService<BrowserSessions>().Revoke(id);
            await context.SignOutAsync(CookieScheme);
            return Results.Redirect(UrlBaseHelper.WithUrlBase(UrlBaseHelper.NormalizeUrlBase(config.WebUI.UrlBase), "/login"));
        });

        app.MapGet("/web/auth/oidc/challenge", async Task<IResult> (HttpContext context) =>
        {
            var generation = context.RequestServices.GetRequiredService<OidcPolicy>().Current();
            var web = generation.Settings;
            if (ConfiguredOidc(web) == null)
                return Results.BadRequest(new { error = ConfigValidationHelper.ValidateOidc(web) ?? "OIDC not configured" });
            if (!context.Request.IsHttps)
                return Results.BadRequest(new { error = "OIDC requires HTTPS" });

            var pathBase = context.Request.PathBase;
            if (pathBase.Value?.StartsWith("//", StringComparison.Ordinal) == true || pathBase.Value?.Contains('\\') == true)
                return Results.BadRequest(new { error = "OIDC requires a local URL base" });
            var properties = new AuthenticationProperties { RedirectUri = pathBase.ToUriComponent() + "/ui" };
            properties.Items[OidcStamp] = generation.Id;
            try
            {
                await context.ChallengeAsync(OidcScheme, properties);
                return Results.Empty;
            }
            catch (Exception exception) when (!context.Response.HasStarted
                && !context.RequestAborted.IsCancellationRequested
                && exception is InvalidOperationException or HttpRequestException or TaskCanceledException or OpenIdConnectProtocolException)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(WebUIAuthentication))
                    .LogWarning("OIDC sign-in challenge failed ({FailureType}); check provider connectivity, TLS and client configuration.",
                        exception.GetType().Name);
                return Results.Problem("The OIDC sign-in provider is unavailable.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }

    public static async Task<IResult> SignInLocalAsync(HttpContext context, string username, string password, IPasswordHasher hasher)
    {
        var policy = context.RequestServices.GetRequiredService<OidcPolicy>();
        var verified = policy.CurrentLocal();
        if (!verified.Settings.LocalAuthEnabled)
            return Results.Json(new { error = "Local login not configured" }, statusCode: 400);
        if (string.IsNullOrEmpty(verified.Settings.PasswordHash))
            return Results.Json(new { error = "Password not set", code = "SETUP_REQUIRED" }, statusCode: 403);

        // Always verify the password, even if the username differs.
        var passwordValid = hasher.VerifyPassword(password, verified.Settings.PasswordHash);
        var usernameMatch = string.Equals(username.Trim(), verified.Settings.Username?.Trim(), StringComparison.Ordinal);
        if (!usernameMatch || !passwordValid || verified.Stamp != policy.CurrentLocal().Stamp)
            return Results.Json(new { error = "Unauthorized" }, statusCode: 401);

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, username.Trim())], CookieScheme));
        var properties = new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7) };
        // Never relabel a password proof with credentials published while it was being verified.
        properties.Items[LocalStamp] = verified.Stamp;
        await context.SignInAsync(CookieScheme, principal, properties);
        return Results.Ok(new { success = true });
    }

    public static async Task<IResult> ChangeLocalPasswordAsync(HttpContext context, TorrentarrConfig config, ConfigurationLoader loader,
        string username, string password, string? setupToken, IPasswordHasher hasher)
    {
        // Bind authorization and publication to the same policy, even across awaited antiforgery validation.
        var revision = config.LatestRevision;
        var web = config.LatestWebUI;
        var authorization = PasswordChangePolicyStamp(web);
        if (!context.HasCurrentWebUIStreamPolicy() || !await IsPasswordChangeAuthorizedAsync(context, web, setupToken)
            || !context.HasCurrentWebUIStreamPolicy())
            return Results.Json(new
            {
                error = string.IsNullOrEmpty(web.PasswordHash)
                    ? "Setup token required. Use TORRENTARR_SETUP_TOKEN or the WebUI.Token value from config.toml."
                    : "Set password not allowed"
            }, statusCode: 403);

        try
        {
            if (ConfigurationLoader.LegacyStorageEnvironmentSaveError() is { } storageEnvError)
                return Results.BadRequest(new { error = storageEnvError });
            bool AuthorizationCurrent() => context.HasCurrentWebUIStreamPolicy() && config.LatestRevision == revision
                && PasswordChangePolicyStamp(config.LatestWebUI) == authorization;
            if (!AuthorizationCurrent()) return PasswordChangeConflict();
            var updated = loader.LoadSnapshot(out var persistedContent);
            if (PasswordChangePolicyStamp(updated.WebUI) != authorization) return PasswordChangeConflict();
            updated.WebUI.Username = username.Trim();
            updated.WebUI.PasswordHash = hasher.HashPassword(password);
            updated.WebUI.AuthDisabled = false;
            updated.WebUI.LocalAuthEnabled = true;
            var reloader = context.RequestServices.GetRequiredService<IConfigReloader>();
            var validation = reloader.Validate(updated);
            if (!validation.Ok) return Results.BadRequest(new { error = validation.Error });
            if (!AuthorizationCurrent() || !loader.TrySaveConfigIfUnchanged(updated, persistedContent))
                return PasswordChangeConflict();
            // Publish only persisted credentials; never modify a password proof's previous snapshot.
            if (!reloader.Apply(updated))
            {
                // The password is durable even if the worker snapshot could not be published yet.
                config.WebUI = updated.WebUI;
                context.RequestServices.RefreshWebUIAuthentication();
                return Results.Json(new { error = "Password saved but configuration publication failed" }, statusCode: 503);
            }
            context.RequestServices.RefreshWebUIAuthentication();
            return Results.Ok(new { success = true });
        }
        catch (Exception ex)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(WebUIAuthentication))
                .LogError("Failed to save configuration after password change ({ErrorType})", ex.GetType().Name);
            return Results.Json(new { error = "Failed to save configuration" }, statusCode: 500);
        }
    }

    private static IResult PasswordChangeConflict() => Results.Json(new { error = "Configuration changed. Reload it and retry the password change." }, statusCode: 409);

    private static string PasswordChangePolicyStamp(WebUIConfig web) =>
        SettingsStamp(new { web.Token, Local = LocalSettingsStamp(web), Oidc = OidcSettingsStamp(web) });

    private static async Task<bool> IsPasswordChangeAuthorizedAsync(HttpContext context, WebUIConfig web, string? setupToken)
    {
        var bearer = WebUIAuthHelpers.GetBearerToken(context.Request);
        if (WebUIAuthHelpers.IsSetPasswordAllowed(web, setupToken, false, bearer))
            return true;
        return context.User.Identity is { IsAuthenticated: true, AuthenticationType: not "Bearer" }
            && await ValidateAntiforgeryAsync(context);
    }

    private static IResult ApiTokenResponse(HttpContext context, TorrentarrConfig config)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!MatchesToken(WebUIAuthHelpers.GetBearerToken(context.Request), config.WebUI))
            return Results.Unauthorized();
        return Results.Ok(new { token = config.WebUI.Token });
    }

    private static bool MatchesToken(string? provided, WebUIConfig web) =>
        !string.IsNullOrEmpty(provided) && !string.IsNullOrEmpty(web.Token) &&
        WebUIAuthHelpers.TokenEquals(provided, web.Token);

    private static async Task<bool> ValidateAntiforgeryAsync(HttpContext context)
    {
        if (!context.Request.Headers.ContainsKey(CsrfHeader)) return false;
        return await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context);
    }

    private static OIDCConfig? ConfiguredOidc(WebUIConfig web) =>
        web.OIDCEnabled && !web.AuthDisabled && ConfigValidationHelper.ValidateOidc(web) == null ? web.OIDC : null;

    private static bool IsHttpsEndpoint(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

    private static bool MatchesOidcSettings(AuthenticationProperties? properties, OidcGeneration generation, OidcPolicy policy) =>
        properties?.Items.TryGetValue(OidcStamp, out var stamp) == true &&
        stamp == generation.Id && generation == policy.Current();

    private sealed record WebUIStreamAuthorization(CancellationToken PolicyRevoked,
        DateTimeOffset? ExpiresUtc = null, CancellationToken SessionRevoked = default);

    private sealed class BrowserSessions
    {
        private sealed record Session(DateTimeOffset Expires, CancellationTokenSource Revoked);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Session> _sessions = new();

        public string Create(DateTimeOffset expires)
        {
            foreach (var (id, session) in _sessions)
                if (session.Expires <= DateTimeOffset.UtcNow) Revoke(id);
            var key = Guid.NewGuid().ToString("N");
            _sessions[key] = new(expires, new());
            return key;
        }

        public bool TryGet(string? id, out CancellationToken token)
        {
            token = default;
            if (id == null || !_sessions.TryGetValue(id, out var session)) return false;
            if (session.Expires <= DateTimeOffset.UtcNow)
            {
                Revoke(id);
                return false;
            }
            token = session.Revoked.Token;
            return !token.IsCancellationRequested;
        }

        public void Revoke(string? id)
        {
            if (id != null && _sessions.TryRemove(id, out var session)) session.Revoked.Cancel();
        }
    }

    internal sealed record OidcGeneration(string Fingerprint, WebUIConfig Settings)
    {
        // A restart also invalidates old tickets, including when policy changed while offline.
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Revoked { get; } = new();
    }

    internal sealed class OidcPolicy(TorrentarrConfig config)
    {
        private readonly object _gate = new();
        private OidcGeneration _current = new(OidcSettingsStamp(config.LatestWebUI), config.LatestWebUI);
        private string _localFingerprint = LocalSettingsStamp(config.LatestWebUI);
        private string _localStamp = Guid.NewGuid().ToString("N");
        private CancellationTokenSource _localRevoked = new();

        public (string Stamp, CancellationToken Revoked, WebUIConfig Settings) CurrentLocal()
        {
            lock (_gate)
            {
                var web = config.LatestWebUI;
                var stamp = LocalSettingsStamp(web);
                if (stamp != _localFingerprint)
                {
                    var previous = _localRevoked;
                    _localFingerprint = stamp;
                    _localStamp = Guid.NewGuid().ToString("N");
                    _localRevoked = new();
                    previous.Cancel();
                }
                return (_localStamp, _localRevoked.Token, web);
            }
        }

        private string _bearerToken = config.LatestWebUI.Token;
        private bool _queryAllowed = config.LatestWebUI.AllowsInsecureTokenQuery;
        private CancellationTokenSource _bearerRevoked = new();
        private CancellationTokenSource _queryRevoked = new();

        public (WebUIConfig Settings, CancellationToken Revoked, CancellationToken QueryRevoked) CurrentBearer()
        {
            lock (_gate)
            {
                var web = config.LatestWebUI;
                if (web.Token != _bearerToken)
                {
                    var previous = _bearerRevoked;
                    _bearerToken = web.Token;
                    _bearerRevoked = new();
                    previous.Cancel();
                }
                if (web.AllowsInsecureTokenQuery != _queryAllowed)
                {
                    var previous = _queryRevoked;
                    _queryAllowed = web.AllowsInsecureTokenQuery;
                    _queryRevoked = new();
                    previous.Cancel();
                }
                return (web, _bearerRevoked.Token, _queryRevoked.Token);
            }
        }

        private CancellationTokenSource? _openAccess = config.LatestWebUI.AuthDisabled ? new() : null;

        public CancellationToken GetOpenAccessToken()
        {
            lock (_gate)
            {
                Current();
                return _openAccess?.Token ?? new CancellationToken(canceled: true);
            }
        }

        public OidcGeneration Current()
        {
            lock (_gate)
            {
                var web = config.LatestWebUI;
                var fingerprint = OidcSettingsStamp(web);
                if (_current.Fingerprint == fingerprint) return _current;

                var previous = _current;
                _current = new(fingerprint, web);
                if (web.AuthDisabled)
                {
                    _openAccess ??= new();
                }
                else
                {
                    var previousOpenAccess = _openAccess;
                    _openAccess = null;
                    previousOpenAccess?.Cancel();
                }

                // Reload observers must wait until cancellation reaches the old streams.
                previous.Revoked.Cancel();
                return _current;
            }
        }
    }

    private sealed class HttpsOidcBackchannel() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            IsHttpsEndpoint(request.RequestUri?.AbsoluteUri)
                ? base.SendAsync(request, cancellationToken)
                : throw new HttpRequestException("OIDC backchannel requires HTTPS.");
    }

    private static string[] Scopes(OIDCConfig? oidc) =>
        (oidc?.Scopes ?? "openid profile").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string LocalSettingsStamp(WebUIConfig web) =>
        SettingsStamp(new { web.AuthDisabled, web.LocalAuthEnabled, web.Username, web.PasswordHash });

    private static string OidcSettingsStamp(WebUIConfig web) =>
        SettingsStamp(new { web.AuthDisabled, web.OIDCEnabled, web.OIDC, web.UrlBase });

    private static string SettingsStamp<T>(T settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings)));
}
