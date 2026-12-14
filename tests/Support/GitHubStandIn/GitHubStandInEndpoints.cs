using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.WebUtilities;

namespace AriadnevFeed.Tests.GitHubStandIn;

public static class GitHubStandInEndpoints
{
    public static WebApplication MapGitHubStandIn(this WebApplication app, GitHubStandInState state)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(state);

        app.MapGet("/health", static () => Results.Text("Healthy", "text/plain"));
        app.MapGet("/feeds/development.xml", HandleDevelopmentFeed);
        app.MapGet("/login/oauth/authorize", (HttpContext context) => HandleAuthorize(context, state));
        app.MapPost("/login/oauth/authorize", (HttpContext context, CancellationToken ct) => HandleChoiceAsync(context, state, ct));
        app.MapPost("/login/oauth/access_token", (HttpContext context, CancellationToken ct) => HandleTokenAsync(context, state, ct));
        app.MapGet("/user", (HttpContext context) => HandleUser(context, state));
        app.MapPost("/graphql", (HttpContext context, CancellationToken ct) =>
            GitHubStandInRepositoryEndpoints.HandleGraphQlAsync(context, state, ct));
        app.MapGet("/search/repositories", (HttpContext context, CancellationToken ct) =>
            GitHubStandInRepositoryEndpoints.HandleSearchAsync(context, state, ct));
        app.MapGet("/gharchive/{file}", (string file) =>
            state.ArchiveFiles.TryGetValue(file, out var content)
                ? Results.Bytes(content, "application/gzip")
                : Results.NotFound());
        app.MapGet("/development/star-history", () => Results.Json(state.Repositories.Select(repository =>
            new { nodeId = repository.NodeId, stars = RepositoryFixtures.StarSeries(repository) })));
        return app;
    }

    private static IResult HandleDevelopmentFeed(HttpContext context)
    {
        var etag = DevelopmentFeedFixture.ETag;
        context.Response.Headers.ETag = etag;

        if (context.Request.Headers.IfNoneMatch.Any(tag => string.Equals(tag, etag, StringComparison.Ordinal)))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Text(DevelopmentFeedFixture.Xml, "application/rss+xml; charset=utf-8");
    }

    private static IResult HandleAuthorize(HttpContext context, GitHubStandInState state)
    {
        var query = context.Request.Query;
        var clientId = query["client_id"].ToString();
        var redirectUri = query["redirect_uri"].ToString();
        var oauthState = query["state"].ToString();
        var scope = query.TryGetValue("scope", out var rawScope) ? rawScope.ToString() : null;
        state.RecordScope(scope);

        var invalid = ValidateAuthorizeRequest(state, clientId, redirectUri);
        if (invalid is not null)
        {
            return invalid;
        }

        if (state.OfferAdmin)
        {
            return Results.Content(ChooserPage(clientId, redirectUri, oauthState), "text/html; charset=utf-8");
        }

        return RedirectWithCode(state, clientId, redirectUri, oauthState, state.CurrentUser);
    }

    private static async Task<IResult> HandleChoiceAsync(
        HttpContext context,
        GitHubStandInState state,
        CancellationToken cancellationToken)
    {
        if (!state.OfferAdmin || !context.Request.HasFormContentType)
        {
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        var form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        var clientId = form["client_id"].ToString();
        var redirectUri = form["redirect_uri"].ToString();
        var oauthState = form["state"].ToString();

        var invalid = ValidateAuthorizeRequest(state, clientId, redirectUri);
        if (invalid is not null)
        {
            return invalid;
        }

        var user = form["account"].ToString() switch
        {
            "member" => GitHubStandInUser.DefaultDevelopmentMember,
            "admin" => GitHubStandInUser.DefaultDevelopmentAdmin,
            _ => null,
        };
        if (user is null)
        {
            return Results.BadRequest(new { error = "invalid_account" });
        }

        return RedirectWithCode(state, clientId, redirectUri, oauthState, user);
    }

    private static IResult? ValidateAuthorizeRequest(GitHubStandInState state, string clientId, string redirectUri)
    {
        if (string.IsNullOrWhiteSpace(clientId) ||
            (!string.IsNullOrWhiteSpace(state.ExpectedClientId) &&
             !string.Equals(clientId, state.ExpectedClientId, StringComparison.Ordinal)))
        {
            return Results.BadRequest(new { error = "invalid_client" });
        }

        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var parsedRedirect) ||
            (!string.Equals(parsedRedirect.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(parsedRedirect.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            !parsedRedirect.IsLoopback)
        {
            return Results.BadRequest(new { error = "invalid_redirect_uri" });
        }

        return null;
    }

    private static string ChooserPage(string clientId, string redirectUri, string oauthState)
    {
        static string Hidden(string name, string value) =>
            $"<input type=\"hidden\" name=\"{name}\" value=\"{HtmlEncoder.Default.Encode(value)}\">";

        return $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><title>GitHub stand-in: choose an account</title></head>
            <body>
            <main>
            <h1>Sign in to the development stand-in as</h1>
            <form method="post" action="/login/oauth/authorize">
            {{Hidden("client_id", clientId)}}
            {{Hidden("redirect_uri", redirectUri)}}
            {{Hidden("state", oauthState)}}
            <button type="submit" name="account" value="member">Development member</button>
            <button type="submit" name="account" value="admin">Development admin</button>
            </form>
            </main>
            </body>
            </html>
            """;
    }

    private static IResult RedirectWithCode(
        GitHubStandInState state,
        string clientId,
        string redirectUri,
        string oauthState,
        GitHubStandInUser user)
    {
        var code = state.IssueCode(clientId, redirectUri, user);
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["code"] = code,
            ["iss"] = "https://github.com/login/oauth",
        };
        if (!string.IsNullOrEmpty(oauthState))
        {
            parameters["state"] = oauthState;
        }

        var location = QueryHelpers.AddQueryString(redirectUri, parameters);
        return Results.Redirect(location, permanent: false);
    }

    private static async Task<IResult> HandleTokenAsync(
        HttpContext context,
        GitHubStandInState state,
        CancellationToken cancellationToken)
    {
        var form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        var (clientId, clientSecret) = ReadClientCredentials(context.Request, form);
        var code = form["code"].ToString();
        var redirectUri = form["redirect_uri"].ToString();

        if (string.IsNullOrWhiteSpace(clientId) ||
            (!string.IsNullOrWhiteSpace(state.ExpectedClientId) &&
             !string.Equals(clientId, state.ExpectedClientId, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(state.ExpectedClientSecret) &&
             !string.Equals(clientSecret, state.ExpectedClientSecret, StringComparison.Ordinal)))
        {
            return Results.Json(new { error = "incorrect_client_credentials" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (string.IsNullOrWhiteSpace(code) ||
            !state.TryRedeemCode(code, clientId, redirectUri, out var user) ||
            user is null)
        {
            return Results.Json(new { error = "bad_verification_code" }, statusCode: StatusCodes.Status400BadRequest);
        }

        var accessToken = state.IssueAccessToken(user);
        return Results.Json(new
        {
            access_token = accessToken,
            token_type = "bearer",
            scope = string.Empty,
        });
    }

    private static IResult HandleUser(HttpContext context, GitHubStandInState state)
    {
        var rawAuth = context.Request.Headers.Authorization.ToString();
        if (!AuthenticationHeaderValue.TryParse(rawAuth, out var header) ||
            (!string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(header.Scheme, "token", StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(header.Parameter) ||
            !state.TryGetUser(header.Parameter, out var user) ||
            user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Json(user);
    }

    private static (string ClientId, string ClientSecret) ReadClientCredentials(HttpRequest request, IFormCollection form)
    {
        var rawAuth = request.Headers.Authorization.ToString();
        if (AuthenticationHeaderValue.TryParse(rawAuth, out var header) &&
            string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(header.Parameter))
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
            var separator = decoded.IndexOf(':', StringComparison.Ordinal);
            if (separator > 0)
            {
                return (
                    Uri.UnescapeDataString(decoded[..separator]),
                    Uri.UnescapeDataString(decoded[(separator + 1)..]));
            }
        }

        return (form["client_id"].ToString(), form["client_secret"].ToString());
    }
}
