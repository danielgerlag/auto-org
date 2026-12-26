using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace AutoOrg.Server;

/// <summary>Why a token isn't accepted. <see cref="Unavailable"/> when that couldn't be found out.</summary>
internal sealed class TokenRefusedException(string message, bool unavailable = false) : Exception(message)
{
    public bool Unavailable => unavailable;
}

internal sealed record TokenIdentity(string Issuer, string Subject, string Client);

/// <summary>Checks what the operator's OpenID provider signed: access tokens from AI apps, and id tokens from its sign-in page.</summary>
internal sealed class HostedTokens
{
    /// <summary>Public-key algorithms only. With a shared-secret one, the provider's published key could be used to sign.</summary>
    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512
    ];
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30), RecheckAfter = TimeSpan.FromSeconds(30);
    private const int MaxTokenLength = 16 * 1024, MaxRemembered = 10_000;

    private readonly HostedOptions _options;
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _provider;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = MaxTokenLength };
    private readonly ConcurrentDictionary<string, DateTimeOffset> _active = new(StringComparer.Ordinal);

    public HostedTokens(HostedOptions options)
    {
        _options = options;
        Http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
        _provider = new($"{options.Issuer.TrimEnd('/')}/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(Http) { RequireHttps = options.Issuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase) })
        {
            RefreshInterval = RecheckAfter
        };
    }

    /// <summary>To the provider only, which the operator chose.</summary>
    public HttpClient Http { get; }

    public async Task<OpenIdConnectConfiguration> ProviderAsync(CancellationToken ct)
    {
        OpenIdConnectConfiguration found;
        try { found = await _provider.GetConfigurationAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or IOException or HttpRequestException)
        {
            throw new TokenRefusedException($"The sign-in service at {_options.Issuer} can't be reached.", unavailable: true);
        }
        return found.Issuer == _options.Issuer ? found
            : throw new TokenRefusedException($"The sign-in service calls itself {found.Issuer}, not {_options.Issuer}. {HostedOptions.IssuerVariable} must match exactly.", unavailable: true);
    }

    private async Task<JsonWebToken> ValidateAsync(string token, string audience, CancellationToken ct)
    {
        for (var retried = false; ; retried = true)
        {
            var provider = await ProviderAsync(ct).ConfigureAwait(false);
            var result = await _handler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidIssuer = _options.Issuer, ValidAudience = audience, IssuerSigningKeys = provider.SigningKeys, ValidAlgorithms = Algorithms,
                RequireSignedTokens = true, RequireExpirationTime = true, RequireAudience = true, ValidateIssuerSigningKey = true, TryAllIssuerSigningKeys = false, ClockSkew = ClockSkew
            }).ConfigureAwait(false);
            if (result.IsValid) return (JsonWebToken)result.SecurityToken;
            // The provider may have started to sign with a new key. The library limits how often this asks.
            if (!retried && result.Exception is SecurityTokenSignatureKeyNotFoundException)
            {
                _provider.RequestRefresh();
                continue;
            }
            throw new TokenRefusedException(result.Exception switch
            {
                SecurityTokenExpiredException => "The token has expired.",
                SecurityTokenInvalidAudienceException => "The token is for a different service.",
                SecurityTokenInvalidIssuerException => "The token is from a different sign-in service.",
                _ => "The token isn't valid."
            });
        }
    }

    private static string? Text(JsonWebToken token, string claim) => token.TryGetPayloadValue<string>(claim, out var value) && value.Length > 0 ? value : null;

    /// <summary>An AI app's token. It says who the user is and nothing more: what an agent may do is decided here.</summary>
    public async Task<TokenIdentity> CheckAccessTokenAsync(string token, CancellationToken ct)
    {
        if (token.Length > MaxTokenLength) throw new TokenRefusedException("The token is too long.");
        var valid = await ValidateAsync(token, _options.Audience, ct).ConfigureAwait(false);
        // An id token tells an app who signed in. It isn't meant to be sent anywhere.
        if (valid.Typ is { Length: > 0 } type && !type.Equals("at+jwt", StringComparison.OrdinalIgnoreCase) && !type.Equals("application/at+jwt", StringComparison.OrdinalIgnoreCase)
            && !type.Equals("JWT", StringComparison.OrdinalIgnoreCase) || valid.TryGetPayloadValue<string>("nonce", out _))
            throw new TokenRefusedException("That isn't an access token.");
        if (Text(valid, "sub") is not { } subject) throw new TokenRefusedException("The token doesn't say who it is for.");
        if (_options.Scope is { } scope && !(Text(valid, "scope") ?? Text(valid, "scp") ?? "").Split(' ').Contains(scope))
            throw new TokenRefusedException($"The token doesn't have the scope {scope}.");

        if (_options.IntrospectionUrl is { } introspection) await RequireActiveAsync(introspection, token, valid.ValidTo, ct).ConfigureAwait(false);
        else if (valid.ValidTo - (valid.IssuedAt > DateTime.MinValue ? valid.IssuedAt : DateTime.UtcNow) > _options.MaxTokenLifetime + ClockSkew)
            throw new TokenRefusedException($"The token is valid for more than {_options.MaxTokenLifetime.TotalMinutes:0} minutes, and this server can't find out if it is withdrawn. Shorten it at the sign-in service.");
        return new(valid.Issuer, subject, Text(valid, "azp") ?? Text(valid, "client_id") ?? "unknown");
    }

    /// <summary>Asks the provider whether a token was withdrawn (RFC 7662), at most every 30 seconds for each.</summary>
    private async Task RequireActiveAsync(string introspection, string token, DateTime expires, CancellationToken ct)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var now = DateTimeOffset.UtcNow;
        if (_active.TryGetValue(id, out var until) && now < until) return;
        bool active;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, introspection)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = "access_token" })
            };
            request.Headers.Authorization = ClientCredentials();
            using var reply = await Http.SendAsync(request, ct).ConfigureAwait(false);
            reply.EnsureSuccessStatusCode();
            active = (await reply.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false))?["active"] is JsonValue value && value.TryGetValue<bool>(out var yes) && yes;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new TokenRefusedException("The sign-in service couldn't say whether the token is still valid.", unavailable: true);
        }
        if (!active)
        {
            _active.TryRemove(id, out _);
            // Providers give the same answer when this server isn't allowed to ask about the token.
            throw new TokenRefusedException("The sign-in service says the token was withdrawn, or doesn't let this server ask about it.");
        }
        if (_active.Count >= MaxRemembered) foreach (var (key, end) in _active) if (end < now) _active.TryRemove(key, out _);
        if (_active.Count < MaxRemembered) _active[id] = new DateTimeOffset(expires, TimeSpan.Zero) is var end2 && end2 < now + RecheckAfter ? end2 : now + RecheckAfter;
    }

    public AuthenticationHeaderValue ClientCredentials() => new("Basic",
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(_options.ClientId)}:{Uri.EscapeDataString(_options.ClientSecret)}")));

    /// <summary>What the provider said about the person who just signed in on its page.</summary>
    public async Task<JsonWebToken> CheckIdTokenAsync(string token, string nonce, CancellationToken ct)
    {
        var valid = await ValidateAsync(token, _options.ClientId, ct).ConfigureAwait(false);
        if (Text(valid, "nonce") is not { } given || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(nonce)))
            throw new TokenRefusedException("The answer belongs to a different sign-in.");
        if (valid.Audiences.Count() > 1 && Text(valid, "azp") != _options.ClientId || Text(valid, "azp") is { } party && party != _options.ClientId)
            throw new TokenRefusedException("The answer is for a different client.");
        return Text(valid, "sub") is null ? throw new TokenRefusedException("The answer doesn't say who signed in.") : valid;
    }
}
