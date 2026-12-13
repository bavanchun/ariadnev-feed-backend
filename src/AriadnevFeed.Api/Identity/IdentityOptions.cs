namespace AriadnevFeed.Api.Identity;

public sealed class IdentityOptions
{
    public const string SectionName = "Identity";
    public const string DefaultApiScope = "api";
    public const string DefaultApiAudience = "ariadnev-feed-api";
    public const string SignInCookieScheme = "AriadnevFeed.SignIn";
    public const string SignInCookieName = "__Host-ariadnev-signin";
    public const string GitHubProviderName = "GitHub";
    public const string ApiScopePolicy = "ApiScope";

    public const string DevelopmentAdminGitHubIdsKey = SectionName + ":" + nameof(DevelopmentAdminGitHubIds);

    public string Issuer { get; set; } = string.Empty;

    /// <summary>
    /// GitHub account ids that receive the admin role when they sign in through the local GitHub
    /// stand-in. Only a Debug build in the Development environment, with the stand-in's user
    /// endpoint configured, accepts it; the startup guard refuses it everywhere else.
    /// </summary>
    public IList<long> DevelopmentAdminGitHubIds { get; } = [];

    public bool UseEphemeralKeys { get; set; }

    public TimeSpan TokenPruningInterval { get; set; } = TimeSpan.FromHours(6);

    public TimeSpan? RefreshTokenReuseLeeway { get; set; }

    public TimeSpan? AuthorizationCodeLifetime { get; set; }

    public ClientsOptions Clients { get; set; } = new();

    public GitHubOptions GitHub { get; set; } = new();

    public CertificateOptions SigningCertificate { get; set; } = new();

    public CertificateOptions EncryptionCertificate { get; set; } = new();

    public IList<CertificateOptions> SigningCertificates { get; } = [];

    public IList<CertificateOptions> EncryptionCertificates { get; } = [];

    public IList<CertificateOptions> DataProtectionCertificates { get; } = [];

    public sealed class ClientsOptions
    {
        public WebClientOptions Web { get; set; } = new();
    }

    public sealed class WebClientOptions
    {
        public string ClientId { get; set; } = "ariadnev-feed-web";

        public string ClientSecret { get; set; } = string.Empty;

        public IList<string> RedirectUris { get; } = [];

        public IList<string> PostLogoutRedirectUris { get; } = [];
    }

    public sealed class GitHubOptions
    {
        public string ClientId { get; set; } = string.Empty;

        public string ClientSecret { get; set; } = string.Empty;

        public string? AuthorizationEndpoint { get; set; }

        public string? TokenEndpoint { get; set; }

        public string? UserInformationEndpoint { get; set; }

        public bool HasEndpointOverride =>
            !string.IsNullOrWhiteSpace(AuthorizationEndpoint) ||
            !string.IsNullOrWhiteSpace(TokenEndpoint) ||
            !string.IsNullOrWhiteSpace(UserInformationEndpoint);

        public bool HasCredentials =>
            !string.IsNullOrWhiteSpace(ClientId) &&
            !string.IsNullOrWhiteSpace(ClientSecret);
    }

    public sealed class CertificateOptions
    {
        public string? Path { get; set; }

        public string? Pkcs12Base64 { get; set; }

        public string? Password { get; set; }

        public bool HasSource =>
            !string.IsNullOrWhiteSpace(Path) ||
            !string.IsNullOrWhiteSpace(Pkcs12Base64);

        public bool IsEmpty =>
            !HasSource &&
            string.IsNullOrWhiteSpace(Password);
    }
}
