using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using AriadnevFeed.Infrastructure.Identity;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Client;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.Identity;

internal static class IdentityServiceExtensions
{
    public static IServiceCollection AddApiIdentity(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        services.Configure<IdentityOptions>(configuration.GetSection(IdentityOptions.SectionName));
        ConfigureAuthenticationAndAuthorization(services);
        if (IsOpenApiDocumentGeneration())
        {
            return services;
        }

        services.AddIdentityModule();
        ConfigureOpenIddict(services, environment);
        services.AddHostedService<IdentityStartupGuard>();
        services.AddHostedService<OpenIddictClientSeeder>();
        services.AddHostedService<TokenPruningService>();
        return services;
    }

    internal static bool IsOpenApiDocumentGeneration() =>
        string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "GetDocument.Insider", StringComparison.Ordinal);

    private static void ValidateStartupGuard(IdentityOptions options, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.GitHub.AuthorizationEndpoint))
        {
            throw new InvalidOperationException(
                "Setting Identity:GitHub:AuthorizationEndpoint is only allowed in the Development environment.");
        }

        if (!string.IsNullOrWhiteSpace(options.GitHub.TokenEndpoint))
        {
            throw new InvalidOperationException(
                "Setting Identity:GitHub:TokenEndpoint is only allowed in the Development environment.");
        }

        if (!string.IsNullOrWhiteSpace(options.GitHub.UserInformationEndpoint))
        {
            throw new InvalidOperationException(
                "Setting Identity:GitHub:UserInformationEndpoint is only allowed in the Development environment.");
        }

        if (options.UseEphemeralKeys)
        {
            throw new InvalidOperationException(
                "Setting Identity:UseEphemeralKeys is only allowed in the Development environment.");
        }

        if (options.AuthorizationCodeLifetime is not null)
        {
            throw new InvalidOperationException(
                "Setting Identity:AuthorizationCodeLifetime is only allowed in the Development environment.");
        }

        if (options.RefreshTokenReuseLeeway is not null)
        {
            throw new InvalidOperationException(
                "Setting Identity:RefreshTokenReuseLeeway is only allowed in the Development environment.");
        }

        ValidateIssuer(options.Issuer);
        ValidateCertificateConfig(options.SigningCertificate, "Identity:SigningCertificate:Path");
        ValidateCertificateConfig(options.EncryptionCertificate, "Identity:EncryptionCertificate:Path");

        if (string.IsNullOrWhiteSpace(options.Clients.Web.ClientSecret))
        {
            throw new InvalidOperationException(
                "Setting Identity:Clients:Web:ClientSecret is required outside the Development environment.");
        }
    }

    private static void ValidateIssuer(string? issuer)
    {
        if (string.IsNullOrWhiteSpace(issuer) ||
            !Uri.TryCreate(issuer.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !uri.AbsolutePath.EndsWith("/v1/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Setting Identity:Issuer is required outside the Development environment and must be an absolute HTTPS URI ending in '/v1/'.");
        }
    }

    private static void ValidateCertificateConfig(IdentityOptions.CertificateOptions certificate, string settingName)
    {
        if (string.IsNullOrWhiteSpace(certificate.Path))
        {
            throw new InvalidOperationException($"Setting {settingName} is required outside the Development environment.");
        }
    }

    private static void ConfigureAuthenticationAndAuthorization(IServiceCollection services)
    {
        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
            })
            .AddCookie(IdentityOptions.SignInCookieScheme, options =>
            {
                options.Cookie.Name = IdentityOptions.SignInCookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.Path = "/";
                options.Cookie.IsEssential = true;
                options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
                options.SlidingExpiration = false;
                options.Events = new CookieAuthenticationEvents
                {
                    OnRedirectToLogin = static ctx =>
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    },
                    OnRedirectToAccessDenied = static ctx =>
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    },
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(IdentityOptions.ApiScopePolicy, policy =>
            {
                policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    context.User.HasScope(IdentityOptions.DefaultApiScope) &&
                    context.User.HasAudience(IdentityOptions.DefaultApiAudience));
            });
    }

    private static void ConfigureOpenIddict(IServiceCollection services, IHostEnvironment environment)
    {
        services.AddOpenIddict()
            .AddCore(core =>
            {
                core.UseEntityFrameworkCore()
                    .UseDbContext<IdentityDbContext>()
                    .ReplaceDefaultEntities<Guid>();
            })
            .AddServer(server => ConfigureServer(server, environment))
            .AddClient(client => ConfigureClient(client, environment))
            .AddValidation(validation =>
            {
                validation.UseLocalServer();
                validation.UseAspNetCore();
            });

        ConfigureDynamicServerOptions(services, environment);
        ConfigureDynamicClientOptions(services, environment);
    }

    private static void ConfigureServer(OpenIddictServerBuilder server, IHostEnvironment environment)
    {
        server.SetConfigurationEndpointUris("/v1/.well-known/openid-configuration")
            .SetJsonWebKeySetEndpointUris("/v1/.well-known/jwks")
            .SetAuthorizationEndpointUris(AuthorizationEndpoints.AuthorizePath)
            .SetTokenEndpointUris("/v1/connect/token")
            .SetUserInfoEndpointUris("/v1/connect/userinfo")
            .SetRevocationEndpointUris("/v1/connect/revoke")
            .SetEndSessionEndpointUris(AuthorizationEndpoints.EndSessionPath)
            .AllowAuthorizationCodeFlow()
            .AllowRefreshTokenFlow()
            .RequireProofKeyForCodeExchange()
            .RegisterScopes(Scopes.OpenId, Scopes.Profile, Scopes.OfflineAccess, IdentityOptions.DefaultApiScope)
            .RegisterClaims(Claims.Subject, Claims.Name, Claims.PreferredUsername, Claims.Picture)
            .SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2))
            .SetAccessTokenLifetime(TimeSpan.FromMinutes(15))
            .SetIdentityTokenLifetime(TimeSpan.FromMinutes(15))
            .SetRefreshTokenLifetime(TimeSpan.FromDays(14));

        if (environment.IsDevelopment() && !OperatingSystem.IsMacOS())
        {
            server.AddDevelopmentEncryptionCertificate().AddDevelopmentSigningCertificate();
        }

        ConfigureServerEventHandlers(server);

        var aspNetCore = server.UseAspNetCore()
            .EnableAuthorizationEndpointPassthrough()
            .EnableEndSessionEndpointPassthrough();
        if (environment.IsDevelopment())
        {
            aspNetCore.DisableTransportSecurityRequirement();
        }
    }

    private static void ConfigureDynamicServerOptions(IServiceCollection services, IHostEnvironment environment)
    {
        services.AddOptions<OpenIddictServerOptions>()
            .Configure<IOptions<IdentityOptions>>((serverOptions, identityAccessor) =>
            {
                var identity = identityAccessor.Value;
                if (!string.IsNullOrWhiteSpace(identity.Issuer))
                {
                    serverOptions.Issuer = new Uri(identity.Issuer.Trim(), UriKind.Absolute);
                }

                if (environment.IsDevelopment())
                {
                    if (identity.AuthorizationCodeLifetime is { } codeLifetime)
                    {
                        serverOptions.AuthorizationCodeLifetime = codeLifetime;
                    }

                    if (identity.RefreshTokenReuseLeeway is { } leeway)
                    {
                        serverOptions.RefreshTokenReuseLeeway = leeway;
                    }
                }

                ApplyCredentials(
                    serverOptions.EncryptionCredentials,
                    serverOptions.SigningCredentials,
                    identity,
                    environment);
            });

        services.PostConfigure<OpenIddictServerOptions>(serverOptions =>
        {
            serverOptions.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain);
        });
    }

    private static void ConfigureServerEventHandlers(OpenIddictServerBuilder server)
    {
        server.AddEventHandler<OpenIddictServerEvents.HandleUserInfoRequestContext>(builder =>
            builder.UseScopedHandler<UserInfoClaimHandler>()
                .SetOrder(OpenIddictServerHandlers.UserInfo.AttachClaims.Descriptor.Order - 1));

        server.AddEventHandler<OpenIddictServerEvents.ApplyEndSessionResponseContext>(builder =>
            builder.UseInlineHandler(static async context =>
            {
                if (string.IsNullOrEmpty(context.Error) || !string.IsNullOrEmpty(context.PostLogoutRedirectUri))
                {
                    return;
                }

                var httpContext = context.Transaction.GetHttpRequest()?.HttpContext;
                if (httpContext is null)
                {
                    return;
                }

                var result = Problems.BadRequest(
                    "Invalid end-session request",
                    context.Response.ErrorDescription ?? "The end-session request could not be validated.");
                await result.ExecuteAsync(httpContext).ConfigureAwait(false);
                context.HandleRequest();
            }).SetOrder(OpenIddictServerAspNetCoreHandlers.ProcessLocalErrorResponse<OpenIddictServerEvents.ApplyEndSessionResponseContext>.Descriptor.Order - 1));
    }

    private static void ConfigureClient(OpenIddictClientBuilder client, IHostEnvironment environment)
    {
        client.AllowAuthorizationCodeFlow()
            .SetRedirectionEndpointUris(AuthorizationEndpoints.GitHubCallbackPath);
        if (environment.IsDevelopment() && !OperatingSystem.IsMacOS())
        {
            client.AddDevelopmentEncryptionCertificate().AddDevelopmentSigningCertificate();
        }

        var aspNetCore = client.UseAspNetCore()
            .EnableRedirectionEndpointPassthrough();
        if (environment.IsDevelopment())
        {
            aspNetCore.DisableTransportSecurityRequirement();
        }

        client.UseSystemNetHttp();
        client.UseWebProviders()
            .AddGitHub(github =>
            {
                github.SetProviderName(IdentityOptions.GitHubProviderName)
                    .SetRedirectUri(AuthorizationEndpoints.GitHubCallbackPath);
            });
    }

    private static void ConfigureDynamicClientOptions(IServiceCollection services, IHostEnvironment environment)
    {
        services.AddOptions<OpenIddictClientOptions>()
            .Configure<IOptions<IdentityOptions>>((clientOptions, identityAccessor) =>
            {
                var identity = identityAccessor.Value;
                ApplyCredentials(
                    clientOptions.EncryptionCredentials,
                    clientOptions.SigningCredentials,
                    identity,
                    environment);

                var registration = clientOptions.Registrations.FirstOrDefault(r =>
                    string.Equals(r.ProviderName, IdentityOptions.GitHubProviderName, StringComparison.Ordinal));
                if (registration is null)
                {
                    return;
                }

                if (!identity.GitHub.HasCredentials)
                {
                    clientOptions.Registrations.Remove(registration);
                    return;
                }

                registration.ClientId = identity.GitHub.ClientId;
                registration.ClientSecret = identity.GitHub.ClientSecret;
            })
            .PostConfigure<IOptions<IdentityOptions>>((clientOptions, identityAccessor) =>
            {
                var github = identityAccessor.Value.GitHub;
                if (!github.HasEndpointOverride)
                {
                    return;
                }

                var registration = clientOptions.Registrations.FirstOrDefault(r =>
                    string.Equals(r.ProviderName, IdentityOptions.GitHubProviderName, StringComparison.Ordinal));
                if (registration is null)
                {
                    return;
                }

                registration.Configuration ??= new OpenIddictConfiguration();
                if (!string.IsNullOrWhiteSpace(github.AuthorizationEndpoint))
                {
                    registration.Configuration.AuthorizationEndpoint = new Uri(github.AuthorizationEndpoint, UriKind.Absolute);
                }

                if (!string.IsNullOrWhiteSpace(github.TokenEndpoint))
                {
                    registration.Configuration.TokenEndpoint = new Uri(github.TokenEndpoint, UriKind.Absolute);
                }

                if (!string.IsNullOrWhiteSpace(github.UserInformationEndpoint))
                {
                    registration.Configuration.UserInfoEndpoint = new Uri(github.UserInformationEndpoint, UriKind.Absolute);
                }
            });
    }

    private static void ApplyCredentials(
        List<EncryptingCredentials> encryptionCredentials,
        List<SigningCredentials> signingCredentials,
        IdentityOptions identity,
        IHostEnvironment environment)
    {
        if (environment.IsDevelopment() && identity.UseEphemeralKeys)
        {
            encryptionCredentials.Clear();
            signingCredentials.Clear();
            encryptionCredentials.Add(new EncryptingCredentials(
                new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)),
                SecurityAlgorithms.Aes256KW,
                SecurityAlgorithms.Aes256CbcHmacSha512));
            var rsa = RSA.Create(2048);
            signingCredentials.Add(new SigningCredentials(
                new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") },
                SecurityAlgorithms.RsaSha256));
            return;
        }

        if (environment.IsDevelopment())
        {
            if (OperatingSystem.IsMacOS())
            {
                encryptionCredentials.Add(new X509EncryptingCredentials(
                    CreateDevelopmentCertificate("CN=AriadnevFeed Development Encryption Certificate", X509KeyUsageFlags.KeyEncipherment)));
                signingCredentials.Add(new X509SigningCredentials(
                    CreateDevelopmentCertificate("CN=AriadnevFeed Development Signing Certificate", X509KeyUsageFlags.DigitalSignature)));
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(identity.EncryptionCertificate.Path) ||
            string.IsNullOrWhiteSpace(identity.SigningCertificate.Path))
        {
            return;
        }

        var encryption = X509CertificateLoader.LoadPkcs12FromFile(
            identity.EncryptionCertificate.Path,
            identity.EncryptionCertificate.Password);
        var signing = X509CertificateLoader.LoadPkcs12FromFile(
            identity.SigningCertificate.Path,
            identity.SigningCertificate.Password);
        encryptionCredentials.Add(new X509EncryptingCredentials(encryption));
        signingCredentials.Add(new X509SigningCredentials(signing));
    }

    private static X509Certificate2 CreateDevelopmentCertificate(string subjectName, X509KeyUsageFlags usage)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
        return X509Certificate2.CreateFromPem(generated.ExportCertificatePem(), rsa.ExportRSAPrivateKeyPem());
    }

    private sealed class IdentityStartupGuard(
        IOptions<IdentityOptions> options,
        IHostEnvironment environment,
        IOptionsMonitor<OpenIddictServerOptions> serverOptions) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            ValidateStartupGuard(options.Value, environment);
            if (!environment.IsDevelopment())
            {
                _ = serverOptions.CurrentValue;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UserInfoClaimHandler(Dispatcher dispatcher)
        : IOpenIddictServerHandler<OpenIddictServerEvents.HandleUserInfoRequestContext>
    {
        public async ValueTask HandleAsync(OpenIddictServerEvents.HandleUserInfoRequestContext context)
        {
            var subject = context.AccessTokenPrincipal?.GetClaim(Claims.Subject);
            if (!Guid.TryParse(subject, out var userId))
            {
                context.Reject(Errors.InvalidToken, "The access token does not contain a valid subject.");
                return;
            }

            var user = await dispatcher.QueryAsync<GetCurrentUser, CurrentUserView?>(
                new GetCurrentUser(userId),
                context.CancellationToken).ConfigureAwait(false);
            if (user is null)
            {
                context.Reject(Errors.InvalidToken, "The user account no longer exists.");
                return;
            }

            context.Subject = user.Id.ToString("D");
            if (context.AccessTokenPrincipal?.HasScope(Scopes.Profile) == true)
            {
                context.Claims[Claims.Name] = user.DisplayName;
                context.Claims[Claims.PreferredUsername] = user.GitHubLogin;
                if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
                {
                    context.Claims[Claims.Picture] = user.AvatarUrl;
                }
            }
        }
    }
}
