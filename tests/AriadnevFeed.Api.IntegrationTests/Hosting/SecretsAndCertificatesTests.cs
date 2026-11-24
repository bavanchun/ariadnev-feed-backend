using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AriadnevFeed.Api.Identity;
using AriadnevFeed.Infrastructure.Identity;
using AriadnevFeed.Infrastructure.Persistence;
using AriadnevFeed.Infrastructure.Platform;
using AriadnevFeed.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace AriadnevFeed.Api.IntegrationTests.Hosting;

public sealed class SecretsAndCertificatesTests(PlatformContainers platform) : IClassFixture<PlatformContainers>
{
    private const string PublicIssuer = "https://feed-api.ariadnev.com/v1/";

    [Fact]
    public async Task KeyPerFileSecretsDirectorySuppliesConnectionStringAndClientSecretAndFailsWhenMissing()
    {
        var token = TestContext.Current.CancellationToken;
        using var setA = CertificateBundle.Create("SetA");
        var fileWebSecret = "file-web-secret-" + Guid.NewGuid().ToString("N");
        var secretsDir = CreateTempDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "ConnectionStrings__platform"), platform.Postgres, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__Clients__Web__ClientSecret"), fileWebSecret, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__SigningCertificates__0__Pkcs12Base64"), setA.SigningBase64, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__SigningCertificates__0__Password"), setA.Password, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__EncryptionCertificates__0__Pkcs12Base64"), setA.EncryptionBase64, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__EncryptionCertificates__0__Password"), setA.Password, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__DataProtectionCertificates__0__Pkcs12Base64"), setA.DataProtectionBase64, token);
            await File.WriteAllTextAsync(Path.Combine(secretsDir, "Identity__DataProtectionCertificates__0__Password"), setA.Password, token);

            await using var factory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.UseSetting("ConnectionStrings:platform", "Host=127.0.0.1;Port=1;Database=wrong;Username=wrong;Password=wrong");
                builder.UseSetting("ConnectionStrings:valkey", platform.ConnectionSettings["ConnectionStrings:valkey"]);
                builder.UseSetting("ConnectionStrings:broker", platform.Broker.AbsoluteUri);
                builder.UseSetting("Identity:Issuer", PublicIssuer);
                builder.UseSetting("Identity:Clients:Web:ClientSecret", "fallback-secret-must-be-overridden");
                builder.UseSetting("SecretsDirectory", secretsDir);
            });

            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://feed-api.ariadnev.com/"),
            });
            using var discovery = await client.GetAsync("/v1/.well-known/openid-configuration", token);
            Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);

            var resolvedOptions = factory.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;
            Assert.Equal(fileWebSecret, resolvedOptions.Clients.Web.ClientSecret);

            var missingDir = Path.Combine(secretsDir, "missing");
            await using var missingFactory = new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.UseSetting("SecretsDirectory", missingDir);
            });
            Assert.Throws<DirectoryNotFoundException>(() => _ = missingFactory.CreateClient());
        }
        finally
        {
            Directory.Delete(secretsDir, recursive: true);
        }
    }

    [Fact]
    public async Task Base64Pkcs12CertificatesStartHostAndBadSecretOrBase64FailsWithoutEchoingValues()
    {
        var token = TestContext.Current.CancellationToken;
        using var setA = CertificateBundle.Create("Base64Start");

        var settings = BuildProductionSettings(platform.Postgres, setA);
        await using (var factory = CreateProductionFactory(settings))
        {
            using var client = CreateApiClient(factory);
            using var discovery = await client.GetAsync("/v1/.well-known/openid-configuration", token);
            Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        }

        string[] certPrefixes =
        [
            "Identity:SigningCertificates:0",
            "Identity:EncryptionCertificates:0",
            "Identity:DataProtectionCertificates:0",
        ];

        foreach (var prefix in certPrefixes)
        {
            var wrongPassword = "WrongSecret-" + Guid.NewGuid().ToString("N");
            var wrongPwSettings = BuildProductionSettings(platform.Postgres, setA);
            wrongPwSettings[$"{prefix}:Password"] = wrongPassword;

            await using var wrongPwFactory = CreateProductionFactory(wrongPwSettings);
            var pwEx = Assert.Throws<InvalidOperationException>(() => _ = wrongPwFactory.CreateClient());
            Assert.Contains(prefix, pwEx.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(wrongPassword, pwEx.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(setA.SigningBase64[..24], pwEx.ToString(), StringComparison.Ordinal);

            var invalidBase64 = "Not!Valid!Base64!" + Guid.NewGuid().ToString("N");
            var badBase64Settings = BuildProductionSettings(platform.Postgres, setA);
            badBase64Settings[$"{prefix}:Pkcs12Base64"] = invalidBase64;

            await using var badBase64Factory = CreateProductionFactory(badBase64Settings);
            var b64Ex = Assert.Throws<InvalidOperationException>(() => _ = badBase64Factory.CreateClient());
            Assert.Contains(prefix, b64Ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(invalidBase64, b64Ex.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DataProtectionKeyRowPersistedInProductionIsEncryptedAndNeverPlaintext()
    {
        var token = TestContext.Current.CancellationToken;
        await using var isolatedDb = await IsolatedDatabase.CreateAsync(platform.Postgres, token);
        using var setA = CertificateBundle.Create("DpEncrypt");

        await using var factory = CreateProductionFactory(BuildProductionSettings(isolatedDb.ConnectionString, setA));
        using var client = CreateApiClient(factory);
        using var discovery = await client.GetAsync("/v1/.well-known/openid-configuration", token);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);

        var protector = factory.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("AriadnevFeed.KeyEncryptionCheck");
        var protectedPayload = protector.Protect("sensitive-cookie-material");
        Assert.False(string.IsNullOrWhiteSpace(protectedPayload));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var rows = await db.DataProtectionKeys.AsNoTracking().ToListAsync(token);
        Assert.NotEmpty(rows);

        var expectedCertBase64 = Convert.ToBase64String(setA.DataProtectionCertificate.RawData);
        foreach (var row in rows)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.Xml));
            Assert.Contains("<encryptedSecret", row.Xml, StringComparison.Ordinal);
            Assert.Contains("EncryptedXmlDecryptor", row.Xml, StringComparison.Ordinal);
            Assert.Contains("<EncryptedData", row.Xml, StringComparison.Ordinal);
            Assert.Contains("<EncryptedKey", row.Xml, StringComparison.Ordinal);
            Assert.Contains(expectedCertBase64, row.Xml, StringComparison.Ordinal);
            Assert.DoesNotContain("<masterKey", row.Xml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RolloverPreservesValidationAndDecryptionUntilPreviousCertificateIsRemoved()
    {
        var token = TestContext.Current.CancellationToken;
        await using var isolatedDb = await IsolatedDatabase.CreateAsync(platform.Postgres, token);
        using var setA = CertificateBundle.Create("RollA");
        using var setB = CertificateBundle.Create("RollB");

        var (accessTokenFromA, idTokenFromA, userId, protectedPayloadFromA) =
            await SeedTokensAndPayloadUnderCurrentSetAsync(isolatedDb.ConnectionString, setA, token);

        var protectedPayloadFromB = await VerifyRolloverUnderNewAndPreviousAsync(
            isolatedDb.ConnectionString,
            setB,
            setA,
            userId,
            accessTokenFromA,
            idTokenFromA,
            protectedPayloadFromA,
            token);

        await VerifyPreviousRemovalBreaksOldPayloadAndTokenAsync(
            isolatedDb.ConnectionString,
            setB,
            accessTokenFromA,
            protectedPayloadFromA,
            protectedPayloadFromB,
            token);
    }

    private async Task<(string AccessToken, string IdToken, Guid UserId, string ProtectedPayload)> SeedTokensAndPayloadUnderCurrentSetAsync(
        string connectionString,
        CertificateBundle setA,
        CancellationToken token)
    {
        var hostA = CreateProductionFactory(BuildProductionSettings(connectionString, setA));
        await using (hostA.ConfigureAwait(false))
        {
            using var clientA = CreateApiClient(hostA);
            using var discoveryA = await clientA.GetAsync("/v1/.well-known/openid-configuration", token).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, discoveryA.StatusCode);

            var protectedPayloadFromA = hostA.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("AriadnevFeed.Rollover")
                .Protect("payload-protected-with-cert-a");

            var userId = await SeedUserAsync(hostA.Services, token).ConfigureAwait(false);
            var (accessTokenFromA, idTokenFromA) = CreateTokensSignedAndEncryptedBy(hostA.Services, userId);

            using var meA = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
            meA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessTokenFromA);
            using var meResponseA = await clientA.SendAsync(meA, token).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, meResponseA.StatusCode);

            return (accessTokenFromA, idTokenFromA, userId, protectedPayloadFromA);
        }
    }

    private async Task<string> VerifyRolloverUnderNewAndPreviousAsync(
        string connectionString,
        CertificateBundle setB,
        CertificateBundle setA,
        Guid userId,
        string accessTokenFromA,
        string idTokenFromA,
        string protectedPayloadFromA,
        CancellationToken token)
    {
        var rolloverSettings = BuildProductionSettings(connectionString, setB, previous: setA);
        var hostRollover = CreateProductionFactory(rolloverSettings);
        await using (hostRollover.ConfigureAwait(false))
        {
            using var clientRollover = CreateApiClient(hostRollover);

            await AssertJwksAndIdTokenValidAsync(clientRollover, idTokenFromA, token).ConfigureAwait(false);

            // Bearer token encrypted and signed by A must still validate against /v1/me under [B, A].
            using var meRollover = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
            meRollover.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessTokenFromA);
            using var meResponseRollover = await clientRollover.SendAsync(meRollover, token).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, meResponseRollover.StatusCode);
            using var meBody = JsonDocument.Parse(await meResponseRollover.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            Assert.Equal(userId.ToString("D"), meBody.RootElement.GetProperty("id").GetString());

            // Data Protection payload encrypted by A still decrypts under [B, A], while new keys encrypt with B.
            var dpRollover = hostRollover.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("AriadnevFeed.Rollover");
            Assert.Equal("payload-protected-with-cert-a", dpRollover.Unprotect(protectedPayloadFromA));

            var keyManager = hostRollover.Services.GetRequiredService<IKeyManager>();
            var now = DateTimeOffset.UtcNow;
            var newKey = keyManager.CreateNewKey(now.AddMilliseconds(-1), now.AddDays(90));
            await AssertDataProtectionKeyEncryptedWithCurrentAsync(hostRollover.Services, newKey.KeyId, setB, setA, token)
                .ConfigureAwait(false);
        }

        // A fresh host loading the updated key ring uses newKey (protected with B) as its default encryption key.
        var freshRollover = CreateProductionFactory(rolloverSettings);
        await using (freshRollover.ConfigureAwait(false))
        {
            var freshDp = freshRollover.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("AriadnevFeed.Rollover");
            Assert.Equal("payload-protected-with-cert-a", freshDp.Unprotect(protectedPayloadFromA));
            return freshDp.Protect("payload-protected-with-cert-b");
        }
    }

    private static async Task AssertDataProtectionKeyEncryptedWithCurrentAsync(
        IServiceProvider services,
        Guid keyId,
        CertificateBundle currentSet,
        CertificateBundle previousSet,
        CancellationToken token)
    {
        var expectedKeyName = string.Create(CultureInfo.InvariantCulture, $"key-{keyId:D}");
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var newKeyRow = await db.DataProtectionKeys
                .AsNoTracking()
                .SingleAsync(k => k.FriendlyName == expectedKeyName, token)
                .ConfigureAwait(false);
            Assert.NotNull(newKeyRow.Xml);
            Assert.Contains(Convert.ToBase64String(currentSet.DataProtectionCertificate.RawData), newKeyRow.Xml, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(previousSet.DataProtectionCertificate.RawData), newKeyRow.Xml, StringComparison.Ordinal);
        }
    }

    private static async Task AssertJwksAndIdTokenValidAsync(HttpClient clientRollover, string idTokenFromA, CancellationToken token)
    {
        using var jwksResponse = await clientRollover.GetAsync("/v1/.well-known/jwks", token).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, jwksResponse.StatusCode);
        var jwks = new JsonWebKeySet(await jwksResponse.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        Assert.Equal(2, jwks.Keys.Count);

        var idValidation = await new JsonWebTokenHandler().ValidateTokenAsync(
            idTokenFromA,
            new TokenValidationParameters
            {
                ValidIssuer = PublicIssuer,
                ValidAudience = IdentityOptions.DefaultApiScope,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = jwks.Keys,
                ValidateLifetime = true,
            }).ConfigureAwait(false);
        Assert.True(idValidation.IsValid, idValidation.Exception?.Message);
    }

    private async Task VerifyPreviousRemovalBreaksOldPayloadAndTokenAsync(
        string connectionString,
        CertificateBundle setB,
        string accessTokenFromA,
        string protectedPayloadFromA,
        string protectedPayloadFromB,
        CancellationToken token)
    {
        var hostBOnly = CreateProductionFactory(BuildProductionSettings(connectionString, setB));
        await using (hostBOnly.ConfigureAwait(false))
        {
            using var clientBOnly = CreateApiClient(hostBOnly);
            var dpBOnly = hostBOnly.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("AriadnevFeed.Rollover");

            Assert.Throws<CryptographicException>(() => dpBOnly.Unprotect(protectedPayloadFromA));
            Assert.Equal("payload-protected-with-cert-b", dpBOnly.Unprotect(protectedPayloadFromB));

            using var rejectedMe = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
            rejectedMe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessTokenFromA);
            using var rejectedResponse = await clientBOnly.SendAsync(rejectedMe, token).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Unauthorized, rejectedResponse.StatusCode);
        }
    }

    [Fact]
    public void StartupGuardRejectsMissingDataProtectionAndOutOfValidityCurrentCertificates()
    {
        using var setA = CertificateBundle.Create("ValidBase");
        using var expiredCert = CertificateBundle.CreateSelfSignedPkcs12(
            "CN=Expired",
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            DateTimeOffset.UtcNow.AddDays(-10),
            DateTimeOffset.UtcNow.AddDays(-1),
            setA.Password);
        using var futureCert = CertificateBundle.CreateSelfSignedPkcs12(
            "CN=Future",
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            DateTimeOffset.UtcNow.AddDays(2),
            DateTimeOffset.UtcNow.AddDays(30),
            setA.Password);

        // Missing Data Protection certificate
        var missingDp = BuildProductionSettings(platform.Postgres, setA);
        missingDp.Remove("Identity:DataProtectionCertificates:0:Pkcs12Base64");
        missingDp.Remove("Identity:DataProtectionCertificates:0:Password");
        using (var factory = CreateProductionFactory(missingDp))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
            Assert.Contains("Identity:DataProtectionCertificates", ex.Message, StringComparison.Ordinal);
        }

        // Expired current certificates
        foreach (var section in new[] { "SigningCertificates", "EncryptionCertificates", "DataProtectionCertificates" })
        {
            var expiredSettings = BuildProductionSettings(platform.Postgres, setA);
            expiredSettings[$"Identity:{section}:0:Pkcs12Base64"] = expiredCert.Base64;
            using var factory = CreateProductionFactory(expiredSettings);
            var ex = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
            Assert.Contains("validity period", ex.Message, StringComparison.Ordinal);
        }

        // Not-yet-valid current certificate
        var futureSettings = BuildProductionSettings(platform.Postgres, setA);
        futureSettings["Identity:SigningCertificates:0:Pkcs12Base64"] = futureCert.Base64;
        using (var factory = CreateProductionFactory(futureSettings))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
            Assert.Contains("validity period", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LegacySingleCertificateKeysStillStartHostInProduction()
    {
        var token = TestContext.Current.CancellationToken;
        using var setA = CertificateBundle.Create("LegacyKeys");

        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:platform"] = platform.Postgres,
            ["ConnectionStrings:valkey"] = platform.ConnectionSettings["ConnectionStrings:valkey"],
            ["ConnectionStrings:broker"] = platform.Broker.AbsoluteUri,
            ["Identity:Issuer"] = PublicIssuer,
            ["Identity:Clients:Web:ClientSecret"] = "legacy-test-web-secret",
            ["Identity:SigningCertificate:Path"] = setA.SigningPath,
            ["Identity:SigningCertificate:Password"] = setA.Password,
            ["Identity:EncryptionCertificate:Path"] = setA.EncryptionPath,
            ["Identity:EncryptionCertificate:Password"] = setA.Password,
            ["Identity:DataProtectionCertificates:0:Path"] = setA.DataProtectionPath,
            ["Identity:DataProtectionCertificates:0:Password"] = setA.Password,
        };

        await using var factory = CreateProductionFactory(settings);
        using var client = CreateApiClient(factory);
        using var discovery = await client.GetAsync("/v1/.well-known/openid-configuration", token);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
    }

    private static Dictionary<string, string?> BuildProductionSettings(
        string postgresConnectionString,
        CertificateBundle current,
        CertificateBundle? previous = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:platform"] = postgresConnectionString,
            ["ConnectionStrings:valkey"] = null,
            ["ConnectionStrings:broker"] = null,
            ["Identity:Issuer"] = PublicIssuer,
            ["Identity:Clients:Web:ClientSecret"] = "test-prod-web-secret",
            ["Identity:SigningCertificates:0:Pkcs12Base64"] = current.SigningBase64,
            ["Identity:SigningCertificates:0:Password"] = current.Password,
            ["Identity:EncryptionCertificates:0:Pkcs12Base64"] = current.EncryptionBase64,
            ["Identity:EncryptionCertificates:0:Password"] = current.Password,
            ["Identity:DataProtectionCertificates:0:Pkcs12Base64"] = current.DataProtectionBase64,
            ["Identity:DataProtectionCertificates:0:Password"] = current.Password,
        };

        if (previous is not null)
        {
            settings["Identity:SigningCertificates:1:Pkcs12Base64"] = previous.SigningBase64;
            settings["Identity:SigningCertificates:1:Password"] = previous.Password;
            settings["Identity:EncryptionCertificates:1:Pkcs12Base64"] = previous.EncryptionBase64;
            settings["Identity:EncryptionCertificates:1:Password"] = previous.Password;
            settings["Identity:DataProtectionCertificates:1:Pkcs12Base64"] = previous.DataProtectionBase64;
            settings["Identity:DataProtectionCertificates:1:Password"] = previous.Password;
        }

        return settings;
    }

    private WebApplicationFactory<ApiHost> CreateProductionFactory(Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:valkey"] ??= platform.ConnectionSettings["ConnectionStrings:valkey"];
        settings["ConnectionStrings:broker"] ??= platform.Broker.AbsoluteUri;

        return new WebApplicationFactory<ApiHost>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Production);
            foreach (var pair in settings)
            {
                if (pair.Value is not null)
                {
                    builder.UseSetting(pair.Key, pair.Value);
                }
            }
        });
    }

    private static HttpClient CreateApiClient(WebApplicationFactory<ApiHost> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://feed-api.ariadnev.com/"),
        });

    private static async Task<Guid> SeedUserAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var userId = Guid.CreateVersion7();
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            db.Users.Add(new ApplicationUser
            {
                Id = userId,
                UserName = $"github_rollover_{userId:N}",
                NormalizedUserName = $"GITHUB_ROLLOVER_{userId:N}",
                DisplayName = "Rollover Member",
                GitHubLogin = "rollover-member",
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return userId;
        }
    }

    private static (string AccessToken, string IdToken) CreateTokensSignedAndEncryptedBy(IServiceProvider services, Guid userId)
    {
        var serverOptions = services.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;
        var signingCredentials = serverOptions.SigningCredentials[0];
        var encryptingCredentials = serverOptions.EncryptionCredentials[0];

        var handler = new JsonWebTokenHandler();
        var now = DateTime.UtcNow;

        var accessDescriptor = new SecurityTokenDescriptor
        {
            TokenType = JsonWebTokenTypes.AccessToken,
            Issuer = PublicIssuer,
            Audience = IdentityOptions.DefaultApiAudience,
            Subject = new ClaimsIdentity(
            [
                new Claim(Claims.Subject, userId.ToString("D")),
                new Claim(Claims.Scope, IdentityOptions.DefaultApiScope),
                new Claim(Claims.Private.TokenId, Guid.NewGuid().ToString("N")),
            ]),
            NotBefore = now.AddMinutes(-1),
            IssuedAt = now.AddMinutes(-1),
            Expires = now.AddMinutes(10),
            SigningCredentials = signingCredentials,
            EncryptingCredentials = encryptingCredentials,
        };

        var idDescriptor = new SecurityTokenDescriptor
        {
            TokenType = "JWT",
            Issuer = PublicIssuer,
            Audience = IdentityOptions.DefaultApiScope,
            Subject = new ClaimsIdentity(
            [
                new Claim(Claims.Subject, userId.ToString("D")),
                new Claim(Claims.Name, "Rollover Member"),
                new Claim(Claims.PreferredUsername, "rollover-member"),
            ]),
            NotBefore = now.AddMinutes(-1),
            IssuedAt = now.AddMinutes(-1),
            Expires = now.AddMinutes(10),
            SigningCredentials = signingCredentials,
        };

        return (handler.CreateToken(accessDescriptor), handler.CreateToken(idDescriptor));
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ariadnev-secrets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class CertificateBundle : IDisposable
    {
        private readonly string _directory;

        private CertificateBundle(
            string directory,
            string password,
            GeneratedCert signing,
            GeneratedCert encryption,
            GeneratedCert dataProtection)
        {
            _directory = directory;
            Password = password;
            SigningPath = signing.Path;
            SigningBase64 = signing.Base64;
            EncryptionPath = encryption.Path;
            EncryptionBase64 = encryption.Base64;
            DataProtectionPath = dataProtection.Path;
            DataProtectionBase64 = dataProtection.Base64;
            DataProtectionCertificate = dataProtection.Certificate;
            _signing = signing.Certificate;
            _encryption = encryption.Certificate;
        }

        private readonly X509Certificate2 _signing;
        private readonly X509Certificate2 _encryption;

        public string Password { get; }
        public string SigningPath { get; }
        public string SigningBase64 { get; }
        public string EncryptionPath { get; }
        public string EncryptionBase64 { get; }
        public string DataProtectionPath { get; }
        public string DataProtectionBase64 { get; }
        public X509Certificate2 DataProtectionCertificate { get; }

        public static CertificateBundle Create(string label)
        {
            var directory = CreateTempDirectory();
            var password = "PfxPw-" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;

            var signing = CreateGenerated(directory, "signing.pfx", $"CN=Signing {label}", X509KeyUsageFlags.DigitalSignature, now.AddMinutes(-5), now.AddDays(30), password);
            var encryption = CreateGenerated(directory, "encryption.pfx", $"CN=Encryption {label}", X509KeyUsageFlags.KeyEncipherment, now.AddMinutes(-5), now.AddDays(30), password);
            var dp = CreateGenerated(directory, "dp.pfx", $"CN=DP {label}", X509KeyUsageFlags.KeyEncipherment, now.AddMinutes(-5), now.AddDays(30), password);

            return new CertificateBundle(directory, password, signing, encryption, dp);
        }

        public static GeneratedCert CreateSelfSignedPkcs12(
            string subject,
            X509KeyUsageFlags usage,
            DateTimeOffset notBefore,
            DateTimeOffset notAfter,
            string password)
        {
            var directory = CreateTempDirectory();
            return CreateGenerated(directory, "cert.pfx", subject, usage, notBefore, notAfter, password, directoryToClean: directory);
        }

        private static GeneratedCert CreateGenerated(
            string directory,
            string fileName,
            string subject,
            X509KeyUsageFlags usage,
            DateTimeOffset notBefore,
            DateTimeOffset notAfter,
            string password,
            string? directoryToClean = null)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
            using var generated = request.CreateSelfSigned(notBefore, notAfter);
            var pfxBytes = generated.Export(X509ContentType.Pkcs12, password);
            var path = Path.Combine(directory, fileName);
            File.WriteAllBytes(path, pfxBytes);
            var loaded = X509CertificateLoader.LoadPkcs12(pfxBytes, password, X509KeyStorageFlags.EphemeralKeySet);
            return new GeneratedCert(path, Convert.ToBase64String(pfxBytes), loaded, directoryToClean);
        }

        public void Dispose()
        {
            _signing.Dispose();
            _encryption.Dispose();
            DataProtectionCertificate.Dispose();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }

    private sealed class GeneratedCert(
        string path,
        string base64,
        X509Certificate2 certificate,
        string? directoryToClean) : IDisposable
    {
        public string Path { get; } = path;
        public string Base64 { get; } = base64;
        public X509Certificate2 Certificate { get; } = certificate;

        public void Dispose()
        {
            Certificate.Dispose();
            if (directoryToClean is not null && Directory.Exists(directoryToClean))
            {
                Directory.Delete(directoryToClean, recursive: true);
            }
        }
    }

    private sealed class IsolatedDatabase(string adminConnectionString, string databaseName, string connectionString) : IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;

        public static async Task<IsolatedDatabase> CreateAsync(string baseConnectionString, CancellationToken cancellationToken)
        {
            var dbName = $"test_dp_{Guid.NewGuid():N}";
            var adminBuilder = new NpgsqlConnectionStringBuilder(baseConnectionString);
            var adminConnStr = adminBuilder.ConnectionString;

            var conn = new NpgsqlConnection(adminConnStr);
            await using (conn.ConfigureAwait(false))
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                var cmd = conn.CreateCommand();
                await using (cmd.ConfigureAwait(false))
                {
                    cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            var targetBuilder = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = dbName };
            var targetConnStr = targetBuilder.ConnectionString;

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection([new KeyValuePair<string, string?>("ConnectionStrings:platform", targetConnStr)])
                .Build();
            var provider = new ServiceCollection()
                .AddSingleton<IConfiguration>(config)
                .AddPlatform()
                .BuildServiceProvider();
            await using (provider.ConfigureAwait(false))
            {
                var scope = provider.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            return new IsolatedDatabase(adminConnStr, dbName, targetConnStr);
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            var conn = new NpgsqlConnection(adminConnectionString);
            await using (conn.ConfigureAwait(false))
            {
                await conn.OpenAsync(CancellationToken.None).ConfigureAwait(false);
                var terminate = conn.CreateCommand();
                await using (terminate.ConfigureAwait(false))
                {
                    terminate.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @name AND pid <> pg_backend_pid()";
                    terminate.Parameters.AddWithValue("name", databaseName);
                    await terminate.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                var drop = conn.CreateCommand();
                await using (drop.ConfigureAwait(false))
                {
                    drop.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\"";
                    await drop.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }
}
