using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// The device-code sign-in Hugging Face started: the user enters <see
/// cref="UserCode"/> at <see cref="VerificationUri"/> (<see
/// cref="VerificationUriComplete"/> carries the code already), within <see
/// cref="ExpiresIn"/> seconds; the client polls every <see cref="Interval"/>
/// seconds.
/// </summary>
public sealed record DeviceAuthorization(
    string DeviceCode, string UserCode, string VerificationUri, string? VerificationUriComplete, int ExpiresIn, int Interval);

/// <summary>
/// A Hugging Face sign-in: the access token (sent to the Hub as the Bearer of
/// the <c>Authorization</c> header), the refresh token renews it (<see
/// langword="null"/> = none was issued), when it expires (<see langword="null"/>
/// = it does not) and the name of the user it belongs to (<see langword="null"/>
/// = unknown).
/// </summary>
public sealed record HuggingFaceCredential(
    string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, string? Username);

/// <summary>
/// Posts a form to a Hugging Face URL and returns the body: the URL, the form
/// fields and the token. Throws a <see cref="HubException"/> carrying the
/// Hub's error code for a status other than success.
/// </summary>
public delegate Task<string> HubPostForm(
    Uri url, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken);

/// <summary>
/// The Hugging Face sign-in of the app: the OAuth 2.0 device-code flow (RFC
/// 8628) of the app's own public OAuth app (its client id, no secret - like
/// Magnitude's <c>magnitude hf login</c>). The user gets a code to enter at
/// huggingface.co/devices in any browser while the app polls for the token;
/// the token then downloads gated models the user has accepted the terms of
/// and raises the Hub's rate limit. A token's refresh token renews it before
/// it expires (<see cref="EnsureFreshAsync"/>). The token endpoint and the
/// fetch are injectable, so no test reaches Hugging Face.
/// </summary>
public sealed class HuggingFaceAccount(
    HubPostForm? postForm = null,
    HubFetch? fetch = null,
    Func<DateTimeOffset>? now = null,
    Func<TimeSpan, CancellationToken, Task>? wait = null)
{
    /// <summary>
    /// The client id of the app's Hugging Face OAuth app (a public app without
    /// a secret, registered at huggingface.co/settings/applications).
    /// </summary>
    public const string ClientId = "82cbe7c3-da6d-44a7-85b5-91102611b08d";

    /// <summary>
    /// What the sign-in asks for: the user's profile (the name to show) and
    /// read access to the repositories of the user, gated ones included.
    /// </summary>
    public const string Scopes = "openid profile read-repos";

    /// <summary>The device-code grant of RFC 8628.</summary>
    public const string DeviceCodeGrant = "urn:ietf:params:oauth:grant-type:device_code";

    /// <summary>The refresh-token grant of RFC 6749.</summary>
    public const string RefreshTokenGrant = "refresh_token";

    /// <summary>A token this close to its expiry is renewed before it is used.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(1);

    private static readonly Uri DeviceUrl = new($"{HuggingFaceHub.Endpoint}/oauth/device");
    private static readonly Uri TokenUrl = new($"{HuggingFaceHub.Endpoint}/oauth/token");
    private static readonly Uri UserInfoUrl = new($"{HuggingFaceHub.Endpoint}/oauth/userinfo");

    private readonly HubPostForm _postForm = postForm ?? DefaultPostForm;
    private readonly HubFetch _fetch = fetch ?? HuggingFaceHub.DefaultFetch;
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;

    /// <summary>
    /// Starts a sign-in: Hugging Face answers with the code the user enters at
    /// its device page.
    /// </summary>
    public async Task<DeviceAuthorization> StartSignInAsync(CancellationToken cancellationToken = default)
    {
        var fields = new Dictionary<string, string> { ["client_id"] = ClientId, ["scope"] = Scopes };
        var body = await _postForm(DeviceUrl, fields, cancellationToken).ConfigureAwait(false);
        var root = JsonElement.Parse(body);
        return new DeviceAuthorization(
            root.GetProperty("device_code").GetString()!,
            root.GetProperty("user_code").GetString()!,
            root.GetProperty("verification_uri").GetString()!,
            HuggingFaceHub.Text(root, "verification_uri_complete"),
            WholeNumber(root, "expires_in") ?? DefaultExpiresIn,
            Math.Max(1, WholeNumber(root, "interval") ?? DefaultInterval));
    }

    /// <summary>A whole-number property, or <see langword="null"/> when it is missing or not a whole number.</summary>
    private static int? WholeNumber(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    /// <summary>
    /// Waits for the user to enter the code: polls the token endpoint every
    /// <see cref="DeviceAuthorization.Interval"/> seconds (5 seconds more each
    /// time Hugging Face asks to slow down) until it issues the token, the
    /// code expires or the user denies the sign-in. The poll names the app
    /// (<see cref="ClientId"/>): the Hub rejects a token request of this
    /// public app without it (<c>invalid_request</c>), before the user even
    /// gets to enter the code.
    /// </summary>
    public async Task<HuggingFaceCredential> WaitForSignInAsync(
        DeviceAuthorization authorization, CancellationToken cancellationToken = default)
    {
        var interval = Math.Max(1, authorization.Interval);
        var deadline = _now().AddSeconds(Math.Max(1, authorization.ExpiresIn));
        while (true)
        {
            await _wait(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
            string body;
            try
            {
                body = await _postForm(TokenUrl,
                    new Dictionary<string, string>
                    {
                        ["grant_type"] = DeviceCodeGrant,
                        ["device_code"] = authorization.DeviceCode,
                        ["client_id"] = ClientId,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (HubException exc) when (exc.Error is "authorization_pending" or "slow_down")
            {
                if (_now() >= deadline)
                {
                    throw Expired();
                }

                if (exc.Error == "slow_down")
                {
                    interval += 5; // RFC 8628: back off by five seconds
                }

                continue;
            }
            catch (HubException exc) when (exc.Error is "expired_token" or "access_denied")
            {
                throw new HubException(
                    exc.Error == "expired_token"
                        ? "the sign-in code expired: start the sign-in again"
                        : "the sign-in was denied on Hugging Face",
                    exc.Error);
            }

            return await CredentialFrom(body, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Renews a sign-in with its refresh token (the token is kept when
    /// Hugging Face issues none); like the sign-in's poll, the request names
    /// the app (<see cref="ClientId"/>). <see cref="HubException"/> when
    /// Hugging Face rejects the refresh: the user has to sign in again.
    /// </summary>
    public async Task<HuggingFaceCredential> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var body = await _postForm(TokenUrl,
            new Dictionary<string, string>
            {
                ["grant_type"] = RefreshTokenGrant,
                ["refresh_token"] = refreshToken,
                ["client_id"] = ClientId,
            },
            cancellationToken).ConfigureAwait(false);
        var credential = await CredentialFrom(body, cancellationToken).ConfigureAwait(false);
        return credential with { RefreshToken = credential.RefreshToken ?? refreshToken };
    }

    /// <summary>
    /// The settings with a usable sign-in token: a token that is about to
    /// expire is renewed first (and its new expiry saved); a token without a
    /// refresh token, one that is still valid, or no token at all comes back
    /// as it is.
    /// </summary>
    public async Task<AppSettings> EnsureFreshAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        if (!NeedsRefresh(settings, _now()))
        {
            return settings;
        }

        var credential = await RefreshAsync(settings.HfRefreshToken!, cancellationToken).ConfigureAwait(false);
        return settings with
        {
            HfToken = credential.AccessToken,
            HfExpiresAt = credential.ExpiresAt,
            HfUser = credential.Username ?? settings.HfUser,
        };
    }

    /// <summary>
    /// Whether a saved sign-in should be renewed before its token is used: it
    /// has a refresh token and the token is within <see cref="RefreshMargin"/>
    /// of its expiry (a token without an expiry does not expire).
    /// </summary>
    public static bool NeedsRefresh(AppSettings settings, DateTimeOffset now) =>
        settings.HfRefreshToken is { Length: > 0 }
        && settings.HfExpiresAt is { } expiry
        && expiry - RefreshMargin <= now;

    /// <summary>
    /// The settings without the sign-in: the token, its refresh token, its
    /// expiry and the user's name are forgotten (the token itself is revoked
    /// in the Hugging Face account settings, if wanted).
    /// </summary>
    public static AppSettings SignOut(AppSettings settings) => settings with
    {
        HfToken = null,
        HfRefreshToken = null,
        HfExpiresAt = null,
        HfUser = null,
    };

    /// <summary>
    /// Parses a token response into the credential: the access token, the
    /// refresh token, its expiry and the user it belongs to (unknown when the
    /// profile cannot be read - the token works all the same).
    /// </summary>
    private async Task<HuggingFaceCredential> CredentialFrom(string body, CancellationToken cancellationToken)
    {
        var root = JsonElement.Parse(body);
        if (HuggingFaceHub.Text(root, "access_token") is { Length: > 0 } accessToken)
        {
            var refresh = HuggingFaceHub.Text(root, "refresh_token");
            var expiresAt = WholeNumber(root, "expires_in") is { } seconds
                ? (DateTimeOffset?)_now().AddSeconds(seconds)
                : null;
            return new HuggingFaceCredential(
                accessToken, string.IsNullOrWhiteSpace(refresh) ? null : refresh, expiresAt,
                await UserNameOf(accessToken, cancellationToken).ConfigureAwait(false));
        }

        throw new HubException("Hugging Face sent no access token", HuggingFaceHub.ErrorCodeOf(body));
    }

    private async Task<string?> UserNameOf(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            var root = JsonElement.Parse(await _fetch(
                UserInfoUrl, HuggingFaceHub.Authorization(accessToken), cancellationToken).ConfigureAwait(false));
            var name = root.TryGetProperty("preferred_username", out var preferred) && preferred.ValueKind == JsonValueKind.String
                ? preferred.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }

            var display = root.TryGetProperty("name", out var shown) && shown.ValueKind == JsonValueKind.String
                ? shown.GetString()
                : null;
            return string.IsNullOrWhiteSpace(display) ? null : display;
        }
        catch (HubException)
        {
            return null; // the profile is a nicety: the token works without it
        }
    }

    private static HubException Expired() => new("the sign-in code expired: start the sign-in again", "expired_token");

    private const int DefaultExpiresIn = 900;
    private const int DefaultInterval = 5;

    private static readonly HttpClient Client = CreateClient();

    [ExcludeFromCodeCoverage]
    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = HuggingFaceHub.Timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("transcribe");
        return client;
    }

    [ExcludeFromCodeCoverage] // network seam
    private static async Task<string> DefaultPostForm(
        Uri url, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var response = await Client.PostAsync(url, new FormUrlEncodedContent(fields), cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HubException(
                $"Hugging Face answered {(int)response.StatusCode} for {url}: {HuggingFaceHub.MessageOf(body)}",
                HuggingFaceHub.ErrorCodeOf(body));
        }

        return body;
    }
}
