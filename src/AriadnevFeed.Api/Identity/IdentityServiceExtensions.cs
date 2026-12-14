using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AriadnevFeed.Api.Hosting;
using AriadnevFeed.Api.Hypermedia;
using AriadnevFeed.Application;
using AriadnevFeed.Application.Identity;
using AriadnevFeed.Infrastructure.Identity;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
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

        var dataProtectionCertificates = CreateDataProtectionCertificateStore(configuration, environment);
        if (dataProtectionCertificates is not null)
        {
            services.AddSingleton(dataProtectionCertificates);
            services.AddIdentityModule(dataProtection =>
            {
                dataProtection.ProtectKeysWithCertificate(dataProtectionCertificates.PrimaryCertificate);
                dataProtection.UnprotectKeysWithAnyCertificate(dataProtectionCertificates.Certificates);
            });
        }
        else
        {
            services.AddIdentityModule();
        }

#if DEBUG
        if (environment.IsDevelopment())
        {
            services.AddScoped<DevelopmentAdminGrant>();
        }
#endif

        ConfigureOpenIddict(services, environment);
        services.AddHostedService<IdentityStartupGuard>();
        services.AddHostedService<OpenIddictClientSeeder>();
        services.AddHostedService<TokenPruningService>();
        return services;
    }

    internal static bool IsOpenApiDocumentGeneration() =>
        string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "GetDocument.Insider", StringComparison.Ordinal);

    private static void ValidateStartupGuard(
        IdentityOptions options,
        IHostEnvironment environment,
        KeyManagementOptions keyManagementOptions)
    {
        ValidateDevelopmentAdmins(options, environment);
        if (environment.IsDevelopment())
        {
            return;
        }

        ValidateDevelopmentOnlySettingsRemoved(options);
        ValidateIssuer(options.Issuer);
        ValidateAllCertificates(options, keyManagementOptions);

        if (string.IsNullOrWhiteSpace(options.Clients.Web.ClientSecret))
        {
            throw new InvalidOperationException(
                "Setting Identity:Clients:Web:ClientSecret is required outside the Development environment.");
        }
    }

    // The development admin grant is compiled into Debug builds only; the container image is a
    // Release build, so the setting can never take effect there and is refused instead.
    private static bool IsDebugBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    private static void ValidateDevelopmentAdmins(IdentityOptions options, IHostEnvironment environment)
    {
        if (options.DevelopmentAdminGitHubIds.Count == 0)
        {
            return;
        }

        if (!IsDebugBuild())
        {
            throw new InvalidOperationException(
                $"Setting {IdentityOptions.DevelopmentAdminGitHubIdsKey} is not supported in a Release build.");
        }

        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                $"Setting {IdentityOptions.DevelopmentAdminGitHubIdsKey} is only allowed in the Development environment.");
        }

        // Real GitHub account ids must never match: the grant needs the stand-in's user endpoint.
        if (string.IsNullOrWhiteSpace(options.GitHub.UserInformationEndpoint))
        {
            throw new InvalidOperationException(
                $"Setting {IdentityOptions.DevelopmentAdminGitHubIdsKey} requires the development GitHub stand-in (Identity:GitHub:UserInformationEndpoint).");
        }
    }

    private static void ValidateDevelopmentOnlySettingsRemoved(IdentityOptions options)
    {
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
    }

    private static void ValidateAllCertificates(IdentityOptions options, KeyManagementOptions keyManagementOptions)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        ValidateCertificateGroup(
            options.SigningCertificates,
            options.SigningCertificate,
            "Identity:SigningCertificates",
            "Identity:SigningCertificate",
            nowUtc);
        ValidateCertificateGroup(
            options.EncryptionCertificates,
            options.EncryptionCertificate,
            "Identity:EncryptionCertificates",
            "Identity:EncryptionCertificate",
            nowUtc);
        ValidateCertificateGroup(
            options.DataProtectionCertificates,
            legacyEntry: null,
            "Identity:DataProtectionCertificates",
            legacyKey: null,
            nowUtc);

        if (keyManagementOptions.XmlEncryptor is null)
        {
            throw new InvalidOperationException(
                "Data Protection key encryption requires Identity:DataProtectionCertificates:0 outside the Development environment.");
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

    private static void ValidateCertificateGroup(
        IList<IdentityOptions.CertificateOptions> entries,
        IdentityOptions.CertificateOptions? legacyEntry,
        string listKey,
        string? legacyKey,
        DateTimeOffset nowUtc)
    {
        var resolved = ResolveCertificateEntries(entries, legacyEntry, listKey, legacyKey);
        if (resolved.Count == 0)
        {
            throw new InvalidOperationException(
                $"Setting {listKey}:0 is required outside the Development environment.");
        }

        for (var i = 0; i < resolved.Count; i++)
        {
            var (entry, entryKey) = resolved[i];
            using var certificate = LoadCertificate(entry, entryKey);
            if (i == 0)
            {
                EnsureWithinValidityPeriod(certificate, nowUtc, entryKey);
            }
        }
    }

    private static List<(IdentityOptions.CertificateOptions Entry, string SettingKey)> ResolveCertificateEntries(
        IList<IdentityOptions.CertificateOptions> entries,
        IdentityOptions.CertificateOptions? legacyEntry,
        string listKey,
        string? legacyKey)
    {
        if (entries.Count > 0)
        {
            var resolved = new List<(IdentityOptions.CertificateOptions, string)>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var entryKey = string.Create(CultureInfo.InvariantCulture, $"{listKey}:{i}");
                if (i == 0 && entry.IsEmpty)
                {
                    throw new InvalidOperationException(
                        $"Setting {entryKey} is required outside the Development environment.");
                }

                if (i > 0 && entry.IsEmpty)
                {
                    continue;
                }

                resolved.Add((entry, entryKey));
            }

            return resolved;
        }

        if (legacyEntry is not null && !legacyEntry.IsEmpty)
        {
            return [(legacyEntry, legacyKey ?? listKey)];
        }

        return [];
    }

    private static X509Certificate2 LoadCertificate(IdentityOptions.CertificateOptions entry, string settingKey)
    {
        var hasPath = !string.IsNullOrWhiteSpace(entry.Path);
        var hasBase64 = !string.IsNullOrWhiteSpace(entry.Pkcs12Base64);
        if (hasPath && hasBase64)
        {
            throw new InvalidOperationException(
                $"Setting '{settingKey}' cannot specify both Path and Pkcs12Base64.");
        }

        if (!hasPath && !hasBase64)
        {
            throw new InvalidOperationException(
                $"Setting '{settingKey}' must specify either Path or Pkcs12Base64.");
        }

        var certificate = hasBase64
            ? LoadCertificateFromBase64(entry.Pkcs12Base64!, entry.Password, settingKey)
            : LoadCertificateFromFile(entry.Path!, entry.Password, settingKey);

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                $"Certificate configured at '{settingKey}' does not include a private key.");
        }

        return certificate;
    }

    private static X509Certificate2 LoadCertificateFromBase64(string pkcs12Base64, string? password, string settingKey)
    {
        var trimmed = pkcs12Base64.Trim();
        var buffer = new byte[trimmed.Length];
        if (!Convert.TryFromBase64String(trimmed, buffer, out var bytesWritten))
        {
            throw new InvalidOperationException(
                $"Failed to load PKCS#12 certificate configured at '{settingKey}': invalid base64 data.");
        }

        try
        {
            return X509CertificateLoader.LoadPkcs12(
                buffer.AsSpan(0, bytesWritten),
                password,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                $"Failed to load PKCS#12 certificate configured at '{settingKey}'.",
                ex);
        }
    }

    private static X509Certificate2 LoadCertificateFromFile(string path, string? password, string settingKey)
    {
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath))
        {
            throw new InvalidOperationException(
                $"Certificate file configured at '{settingKey}' was not found.");
        }

        try
        {
            return X509CertificateLoader.LoadPkcs12FromFile(
                fullPath,
                password,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                $"Failed to load PKCS#12 certificate configured at '{settingKey}'.",
                ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Failed to read PKCS#12 certificate file configured at '{settingKey}'.",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(
                $"Access denied reading PKCS#12 certificate file configured at '{settingKey}'.",
                ex);
        }
    }

    private static void EnsureWithinValidityPeriod(X509Certificate2 certificate, DateTimeOffset nowUtc, string settingKey)
    {
        var notBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (nowUtc < notBefore || nowUtc > notAfter)
        {
            throw new InvalidOperationException(
                $"Current certificate configured at '{settingKey}' is outside its validity period.");
        }
    }

    private static DataProtectionCertificateStore? CreateDataProtectionCertificateStore(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            return null;
        }

        var options = new IdentityOptions();
        configuration.GetSection(IdentityOptions.SectionName).Bind(options);
        if (options.DataProtectionCertificates.Count == 0)
        {
            return null;
        }

        var loaded = new List<X509Certificate2>(options.DataProtectionCertificates.Count);
        try
        {
            var resolved = ResolveCertificateEntries(
                options.DataProtectionCertificates,
                legacyEntry: null,
                "Identity:DataProtectionCertificates",
                legacyKey: null);
            if (resolved.Count == 0)
            {
                return null;
            }

            foreach (var (entry, entryKey) in resolved)
            {
                loaded.Add(LoadCertificate(entry, entryKey));
            }

            return new DataProtectionCertificateStore([.. loaded]);
        }
        catch (InvalidOperationException)
        {
            // Defer reporting missing or invalid Data Protection certificates to IdentityStartupGuard so startup validation order stays consistent.
            foreach (var cert in loaded)
            {
                cert.Dispose();
            }

            return null;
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
        server.ConfigureOAuthRateLimiting();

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

        var encryptionEntries = ResolveCertificateEntries(
            identity.EncryptionCertificates,
            identity.EncryptionCertificate,
            "Identity:EncryptionCertificates",
            "Identity:EncryptionCertificate");
        var signingEntries = ResolveCertificateEntries(
            identity.SigningCertificates,
            identity.SigningCertificate,
            "Identity:SigningCertificates",
            "Identity:SigningCertificate");
        if (encryptionEntries.Count == 0 || signingEntries.Count == 0)
        {
            return;
        }

        foreach (var (entry, entryKey) in encryptionEntries)
        {
            encryptionCredentials.Add(new X509EncryptingCredentials(LoadCertificate(entry, entryKey)));
        }

        foreach (var (entry, entryKey) in signingEntries)
        {
            signingCredentials.Add(new X509SigningCredentials(LoadCertificate(entry, entryKey)));
        }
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

    private sealed class DataProtectionCertificateStore(X509Certificate2[] certificates) : IDisposable
    {
        public X509Certificate2 PrimaryCertificate => certificates[0];

        public X509Certificate2[] Certificates => certificates;

        public void Dispose()
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    private sealed class IdentityStartupGuard(
        IOptions<IdentityOptions> options,
        IHostEnvironment environment,
        IOptions<KeyManagementOptions> keyManagementOptions,
        IOptionsMonitor<OpenIddictServerOptions> serverOptions,
        IOptionsMonitor<OpenIddictClientOptions> clientOptions) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            ValidateStartupGuard(options.Value, environment, keyManagementOptions.Value);
            if (!environment.IsDevelopment())
            {
                _ = serverOptions.CurrentValue;
                _ = clientOptions.CurrentValue;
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
