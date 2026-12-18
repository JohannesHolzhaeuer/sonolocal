using System.Globalization;
using System.Text.Json;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class HuggingFaceAccountTests
{
    private const string Token = """{"access_token":"hf_at","refresh_token":"hf_rt","expires_in":3600}""";

    private sealed class Server
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        public List<Uri> Posts { get; } = [];
        public List<IReadOnlyDictionary<string, string>> Forms { get; } = [];
        public List<Uri> Gets { get; } = [];
        public List<string?> Authorizations { get; } = [];
        public List<TimeSpan> Waits { get; } = [];
        public Queue<string> TokenAnswers { get; } = new();
        public string UserInfo { get; set; } = """{"preferred_username":"jane","name":"Jane Doe"}""";

        /// <summary>The Hub's device answer: the short link to its device page, no complete URI, no interval.</summary>
        public string DeviceAnswer { get; set; } =
            """{"device_code":"dc","user_code":"HUGC-H8SM","verification_uri":"https://hf.co/oauth/device","expires_in":300}""";

        public HuggingFaceAccount Build() => new(
            (url, fields, _) =>
            {
                Posts.Add(url);
                Forms.Add(fields);
                if (url.AbsolutePath == "/oauth/device")
                {
                    return Task.FromResult(DeviceAnswer);
                }

                if (url.AbsolutePath == "/oauth/token")
                {
                    // like the Hub: a token request of the public app that does not name it is
                    // refused before the grant is even looked at
                    if (fields.GetValueOrDefault("client_id") != HuggingFaceAccount.ClientId)
                    {
                        throw new HubException("""{"error":"invalid_request"}""", "invalid_request");
                    }

                    var answer = TokenAnswers.Count > 0 ? TokenAnswers.Dequeue() : Token;
                    // like the Hub: an error answer comes as a failed request carrying the Hub's code
                    if (HuggingFaceHub.ErrorCodeOf(answer) is { } code)
                    {
                        throw new HubException(answer, code);
                    }

                    return Task.FromResult(answer);
                }

                throw new InvalidOperationException("unexpected " + url);
            },
            (url, authorization, _) =>
            {
                Gets.Add(url);
                Authorizations.Add(authorization);
                return Task.FromResult(UserInfo);
            },
            () => Now,
            (delay, _) =>
            {
                Waits.Add(delay);
                Now = Now.Add(delay); // the clock moves on with every poll
                return Task.CompletedTask;
            });
    }

    private static string Answer(string error) => $$"""{"error": "{{error}}"}""";

    [Fact]
    public async Task StartSignInAsync_AsksWithTheAppsClientIdAndScopes()
    {
        var server = new Server();
        var account = server.Build();

        var authorization = await account.StartSignInAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("https://huggingface.co/oauth/device"), server.Posts[0]);
        Assert.Equal(HuggingFaceAccount.ClientId, server.Forms[0]["client_id"]);
        Assert.Equal("openid profile read-repos", server.Forms[0]["scope"]);
        Assert.Equal(
            new DeviceAuthorization("dc", "HUGC-H8SM", "https://hf.co/oauth/device", null, 300, 5),
            authorization);
    }

    [Theory]
    [InlineData("""{"device_code":"dc","user_code":"X","verification_uri":"u"}""", null, 900, 5)] // nothing optional
    [InlineData("""{"device_code":"dc","user_code":"X","verification_uri":"u","verification_uri_complete":"u?c=X","expires_in":600,"interval":2}""", "u?c=X", 600, 2)]
    [InlineData("""{"device_code":"dc","user_code":"X","verification_uri":"u","verification_uri_complete":7,"expires_in":"soon","interval":"x"}""", null, 900, 5)] // not the right types
    [InlineData("""{"device_code":"dc","user_code":"X","verification_uri":"u","expires_in":1.5,"interval":0}""", null, 900, 1)] // not whole numbers, a zero interval
    public async Task StartSignInAsync_FillsInTheOptionalValues(string answer, string? complete, int expiresIn, int interval)
    {
        var server = new Server { DeviceAnswer = answer };
        var account = server.Build();

        var authorization = await account.StartSignInAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new DeviceAuthorization("dc", "X", "u", complete, expiresIn, interval), authorization);
    }

    [Fact]
    public async Task WaitForSignInAsync_ReturnsTheCredentialOnceTheUserSignedIn()
    {
        var server = new Server();
        var account = server.Build();
        var authorization = new DeviceAuthorization("dc", "X", "u", null, 900, 5);

        var credential = await account.WaitForSignInAsync(authorization, TestContext.Current.CancellationToken);

        Assert.Equal([TimeSpan.FromSeconds(5)], server.Waits);
        Assert.Equal(new Uri("https://huggingface.co/oauth/token"), server.Posts[0]);
        Assert.Equal(HuggingFaceAccount.DeviceCodeGrant, server.Forms[0]["grant_type"]);
        Assert.Equal("dc", server.Forms[0]["device_code"]);
        Assert.Equal(HuggingFaceAccount.ClientId, server.Forms[0]["client_id"]);
        Assert.Equal(
            new HuggingFaceCredential("hf_at", "hf_rt", server.Now.AddHours(1), "jane"),
            credential);
        Assert.Equal(new Uri("https://huggingface.co/oauth/userinfo"), server.Gets[0]);
        Assert.Equal("Bearer hf_at", server.Authorizations[0]);
    }

    [Fact]
    public async Task WaitForSignInAsync_KeepsPollingWhileTheUserHasNotSignedInYet()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue(Answer("authorization_pending"));
        server.TokenAnswers.Enqueue(Answer("slow_down"));
        server.TokenAnswers.Enqueue(Token);
        var account = server.Build();

        var credential = await account.WaitForSignInAsync(
            new DeviceAuthorization("dc", "X", "u", null, 900, 3), TestContext.Current.CancellationToken);

        Assert.Equal(3, server.Posts.Count);
        // the poll interval, 3 seconds until slow_down, 5 seconds more after it
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8)], server.Waits);
    }

    [Fact]
    public async Task WaitForSignInAsync_StopsPollingAtTheDeadline()
    {
        var server = new Server();
        for (var poll = 0; poll < 20; poll++)
        {
            server.TokenAnswers.Enqueue(Answer("authorization_pending"));
        }

        var account = server.Build();

        var exc = await Assert.ThrowsAsync<HubException>(() => account.WaitForSignInAsync(
            new DeviceAuthorization("dc", "X", "u", null, 10, 3), TestContext.Current.CancellationToken));

        Assert.Equal("expired_token", exc.Error);
        Assert.Contains("expired", exc.Message);
        // polled at 3, 6 and 9 seconds (still pending) and once more at 12 seconds, past the deadline
        Assert.Equal(4, server.Posts.Count);
    }

    [Theory]
    [InlineData("expired_token", "expired")]
    [InlineData("access_denied", "denied")]
    public async Task WaitForSignInAsync_ReportsTheHubsAnswer(string error, string expected)
    {
        var server = new Server();
        server.TokenAnswers.Enqueue(Answer(error));
        var account = server.Build();

        var exc = await Assert.ThrowsAsync<HubException>(() => account.WaitForSignInAsync(
            new DeviceAuthorization("dc", "X", "u", null, 900, 1), TestContext.Current.CancellationToken));

        Assert.Equal(error, exc.Error);
        Assert.Contains(expected, exc.Message);
    }

    [Fact]
    public async Task WaitForSignInAsync_LetsOtherErrorsThrough()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue(Answer("invalid_client"));
        var account = server.Build();

        var exc = await Assert.ThrowsAsync<HubException>(() => account.WaitForSignInAsync(
            new DeviceAuthorization("dc", "X", "u", null, 900, 1), TestContext.Current.CancellationToken));

        Assert.Equal("invalid_client", exc.Error);
    }

    [Fact]
    public async Task WaitForSignInAsync_RequiresAnAccessToken()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue("""{"access_token": ""}""");
        var account = server.Build();

        var exc = await Assert.ThrowsAsync<HubException>(() => account.WaitForSignInAsync(
            new DeviceAuthorization("dc", "X", "u", null, 900, 1), TestContext.Current.CancellationToken));

        Assert.Contains("no access token", exc.Message);
        Assert.Null(exc.Error);
    }

    [Fact]
    public async Task RefreshAsync_RenewsTheToken()
    {
        var server = new Server();
        var account = server.Build();

        var credential = await account.RefreshAsync("hf_rt", TestContext.Current.CancellationToken);

        Assert.Equal(HuggingFaceAccount.RefreshTokenGrant, server.Forms[0]["grant_type"]);
        Assert.Equal("hf_rt", server.Forms[0]["refresh_token"]);
        Assert.Equal(HuggingFaceAccount.ClientId, server.Forms[0]["client_id"]);
        Assert.Equal("hf_rt", credential.RefreshToken);
    }

    [Fact]
    public async Task RefreshAsync_KeepsTheRefreshTokenTheHubDoesNotReplace()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue("""{"access_token":"new","expires_in":10}""");
        var account = server.Build();

        var credential = await account.RefreshAsync("old", TestContext.Current.CancellationToken);

        Assert.Equal("new", credential.AccessToken);
        Assert.Equal("old", credential.RefreshToken);
        Assert.Equal(server.Now.AddSeconds(10), credential.ExpiresAt);
    }

    [Fact]
    public async Task CredentialFrom_ToleratesAMissingProfile()
    {
        var server = new Server { UserInfo = """{"name":"Jane Doe"}""" };
        server.TokenAnswers.Enqueue("""{"access_token":"new"}""");
        var account = server.Build();

        var credential = await account.RefreshAsync("old", TestContext.Current.CancellationToken);

        Assert.Equal("Jane Doe", credential.Username);
        Assert.Equal("old", credential.RefreshToken); // kept when the Hub sends none
    }

    [Theory]
    [InlineData("""{"preferred_username":"  "}""", null)]
    [InlineData("""{"preferred_username":"jane"}""", "jane")]
    public async Task CredentialFrom_UsesTheNameThatIsSet(string userInfo, string? expected)
    {
        var server = new Server { UserInfo = userInfo };
        var account = server.Build();

        var credential = await account.RefreshAsync("old", TestContext.Current.CancellationToken);

        Assert.Equal(expected, credential.Username);
    }

    [Fact]
    public async Task CredentialFrom_WorksWithoutAProfile()
    {
        var broken = new HuggingFaceAccount(
            postForm: (_, _, _) => Task.FromResult("""{"access_token":"new","refresh_token":" "}"""),
            fetch: (_, _, _) => throw new HubException("down"));

        var credential = await broken.RefreshAsync("old", TestContext.Current.CancellationToken);

        Assert.Null(credential.Username);
        Assert.Equal("old", credential.RefreshToken); // a blank refresh token is none: the old one stays
    }

    [Fact]
    public async Task EnsureFreshAsync_RenewsATokenThatIsAboutToExpire()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue("""{"access_token":"new","refresh_token":"rt2","expires_in":3600}""");
        var account = server.Build();
        var settings = new AppSettings("r", "ble", null, null, null)
        {
            HfToken = "old",
            HfRefreshToken = "rt",
            HfExpiresAt = server.Now.AddSeconds(30),
            HfUser = "jane",
        };

        var fresh = await account.EnsureFreshAsync(settings, TestContext.Current.CancellationToken);

        Assert.Equal("new", fresh.HfToken);
        Assert.Equal("rt", fresh.HfRefreshToken);
        Assert.Equal(server.Now.AddHours(1), fresh.HfExpiresAt);
        Assert.Equal("jane", fresh.HfUser);
    }

    [Fact]
    public async Task EnsureFreshAsync_LeavesAValidTokenAlone()
    {
        var server = new Server();
        var account = server.Build();
        var settings = new AppSettings("r", "ble", null, null, null)
        {
            HfToken = "ok",
            HfRefreshToken = "rt",
            HfExpiresAt = server.Now.AddHours(1),
        };

        Assert.Same(settings, await account.EnsureFreshAsync(settings, TestContext.Current.CancellationToken));
        Assert.Empty(server.Posts);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("rt", null, false)]
    [InlineData(null, "2026-12-16T12:00:30Z", false)]
    [InlineData("rt", "2026-12-16T12:00:30Z", true)]
    [InlineData("rt", "2026-12-16T12:00:00Z", true)]
    [InlineData("rt", "2026-12-16T12:30:00Z", false)]
    public void NeedsRefresh_NeedsARefreshTokenAndAnExpiryNearby(string? refresh, string? expiry, bool expected)
    {
        var settings = new AppSettings("r", "ble", null, null, null)
        {
            HfRefreshToken = refresh,
            HfExpiresAt = expiry is null ? null : DateTimeOffset.Parse(expiry, CultureInfo.InvariantCulture),
        };

        Assert.Equal(expected, HuggingFaceAccount.NeedsRefresh(settings, new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void EnsureFreshAsync_KeepsTheSavedUserWhenTheProfileIsUnknown()
    {
        var settings = new AppSettings("r", "ble", null, null, null) { HfToken = "t", HfUser = "jane" };

        var signedOut = HuggingFaceAccount.SignOut(settings);

        Assert.Null(signedOut.HfToken);
        Assert.Null(signedOut.HfUser);
        Assert.Null(signedOut.HfRefreshToken);
        Assert.Null(signedOut.HfExpiresAt);
    }

    [Fact]
    public void Constructor_DefaultsToTheHttpSeams() =>
        Assert.NotNull(new HuggingFaceAccount());

    [Fact]
    public async Task EnsureFreshAsync_KeepsTheSavedUserWhenTheProfileCannotBeRead()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue("""{"access_token":"new","expires_in":3600}""");
        var account = new HuggingFaceAccount(
            postForm: (_, _, _) => Task.FromResult("""{"access_token":"new","expires_in":3600}"""),
            fetch: (_, _, _) => throw new HubException("down"),
            now: () => server.Now);
        var settings = new AppSettings("r", "ble", null, null, null)
        {
            HfToken = "old",
            HfRefreshToken = "rt",
            HfExpiresAt = server.Now.AddSeconds(30),
            HfUser = "jane",
        };

        var fresh = await account.EnsureFreshAsync(settings, TestContext.Current.CancellationToken);

        Assert.Equal("new", fresh.HfToken);
        Assert.Equal("jane", fresh.HfUser);
        Assert.Equal(server.Now.AddHours(1), fresh.HfExpiresAt);
    }

    [Fact]
    public async Task WaitForSignInAsync_RequiresAStringAccessToken()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue("""{"access_token": 5}""");
        var account = server.Build();

        var exc = await Assert.ThrowsAsync<HubException>(() => account.WaitForSignInAsync(
            new DeviceAuthorization("dc", "X", "u", null, 900, 1), TestContext.Current.CancellationToken));

        Assert.Contains("no access token", exc.Message);
    }

    [Fact]
    public async Task RefreshAsync_ReportsATokenAnswerWithoutAccessToken()
    {
        var server = new Server();
        server.TokenAnswers.Enqueue("""{"error": "invalid_grant"}""");
        var account = server.Build();

        var exc = await Assert.ThrowsAsync<HubException>(() => account.RefreshAsync("old", TestContext.Current.CancellationToken));

        Assert.Equal("invalid_grant", exc.Error);
    }
}
