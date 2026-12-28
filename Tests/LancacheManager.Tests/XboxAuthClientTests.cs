using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Build-verifiable coverage for the manager-side, daemon-free Xbox MSA login port. The live token dance
/// + fragment mint CANNOT be exercised here (no real Microsoft account), so these tests lock the PURE /
/// parsable pieces: the byte-sensitive ECDSA request signer (golden layout, mirrored from the daemon's
/// <c>XblRequestSignerTests</c>), MSA token-response parsing, the <c>XBL3.0</c> header build, and the
/// per-file CDN-fragment extraction the manager feeds into <c>MergeDaemonCatalogAsync</c>.
/// </summary>
public sealed class XboxAuthClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant", true)]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_grant", true)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_token", true)]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_token", true)]
    [InlineData(HttpStatusCode.BadRequest, "interaction_required", true)]
    [InlineData(HttpStatusCode.Unauthorized, "interaction_required", true)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_scope", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "invalid_grant", false)]
    public async Task RefreshRejectionRequiresDefiniteTokenEvidence(HttpStatusCode status, string error, bool invalid)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { error }), Encoding.UTF8, "application/json")
            })));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);
        var exception = await Record.ExceptionAsync(() => client.RefreshAccessTokenAsync("saved"));
        Assert.NotNull(exception);
        Assert.Equal(invalid, exception is ValidationException);
    }

    // The key ends the refresh as failed. A ValidationException would end the saved login.
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task ALibraryAnswerWithoutTheListOfGamesFailsTheReadAsync(string titles)
    {
        ServiceUnavailableException failure = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => HarvestAsync(titles, "{}", _ => "{}"));

        Assert.Equal("signalr.xboxMapping.failed", failure.StageKey);
    }

    [Fact]
    public async Task ALibraryAnswerWithAnEmptyListIsNoGameAsync()
    {
        (List<CdnInfo> titles, int failed) = await HarvestAsync("""{"titles":[]}""", "{}", _ => "{}");

        Assert.Empty(titles);
        Assert.Equal(0, failed);
    }

    // The game's only package, or the catalog's answer about the game, says as little as given.
    [Theory]
    [InlineData("null", "{}", 1)]
    [InlineData("{}", "{}", 1)]
    [InlineData("""{"Products":[]}""", "{}", 0)]
    [InlineData("""{"Products":[{"ProductId":"G1","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[]}}}]}]}""", "{}", 0)]
    [InlineData(OnePackage, """{"PackageFound":false}""", 0)]
    [InlineData(OnePackage, """{"PackageFound":true,"PackageFiles":[{"FileName":"a.phf"},{"FileName":"a.xsp"}]}""", 0)]
    [InlineData(OnePackage, """{"PackageFound":true,"PackageFiles":[]}""", 1)]
    [InlineData(OnePackage, """{"PackageFound":true}""", 1)]
    public async Task AGameWithoutAPathCountsOnlyWhenXboxLeftSomethingOutAsync(string catalog, string package, int expectedFailed)
    {
        (List<CdnInfo> titles, int failed) = await HarvestAsync(OneTitle, catalog, _ => package);

        Assert.Empty(titles);
        Assert.Equal(expectedFailed, failed);
    }

    // The first package of the game is whole; the second one answers as given.
    [Theory]
    [InlineData("""{"PackageFound":true}""", 1)]
    [InlineData("""{"PackageFound":true,"PackageFiles":[{"RelativeUrl":"/files/2","CdnRootPaths":["https://assets1.xboxlive.com"]}]}""", 1)]
    [InlineData("""{"PackageFound":true,"PackageFiles":[{"FileName":"b.bin","CdnRootPaths":["https://assets1.xboxlive.com"]}]}""", 1)]
    [InlineData("""{"PackageFound":true,"PackageFiles":[{"FileName":"b.bin","RelativeUrl":"/files/2","CdnRootPaths":[]}]}""", 1)]
    [InlineData("""{"PackageFound":true,"PackageFiles":[{"FileName":"b.bin","RelativeUrl":"/files/2","CdnRootPaths":["no address"]}]}""", 1)]
    [InlineData("""{"PackageFound":true,"PackageFiles":[]}""", 0)]
    [InlineData("""{"PackageFound":true,"PackageFiles":[{"FileName":"b.phf"}]}""", 0)]
    [InlineData("""{"PackageFound":false}""", 0)]
    public async Task AGameWithOneIncompletePackageCountsAndKeepsThePathsThatCameAsync(string secondPackage, int expectedFailed)
    {
        (List<CdnInfo> titles, int failed) = await HarvestAsync(
            OneTitle,
            """{"Products":[{"ProductId":"G1","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[{"ContentId":"content-1"},{"ContentId":"content-2"}]}}}]}]}""",
            url => url.EndsWith("/content-2", StringComparison.Ordinal)
                ? secondPackage
                : """{"PackageFound":true,"PackageFiles":[{"FileName":"a.bin","RelativeUrl":"/files/1","CdnRootPaths":["https://assets1.xboxlive.com"]}]}""");

        Assert.Equal(["/files/1"], Assert.Single(titles).FilePathFragments);
        Assert.Equal(expectedFailed, failed);
    }

    private const string OneTitle = """{"titles":[{"titleId":"1","pfn":"G1.Pfn","name":"Game G1","productId":"G1"}]}""";

    private const string OnePackage =
        """{"Products":[{"ProductId":"G1","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[{"ContentId":"content-1"}]}}}]}]}""";

    // Reads the library with canned answers: the titles, the catalog's products and, by its address, each package.
    private static async Task<(List<CdnInfo> Titles, int Failed)> HarvestAsync(string titles, string catalog, Func<string, string> package)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            string url = request.RequestUri!.ToString();
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(
                url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal) ? titles
                : url.StartsWith(XboxAuthConstants.DisplayCatalogBaseUrl, StringComparison.Ordinal) ? catalog
                : package(url)));
        }));
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        return await new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance).HarvestTitlesAsync(
            new XboxAccountTokens("xuid", null, "title-header", "update-header"), signer, static (_, _) => Task.CompletedTask);
    }

    [Fact]
    public async Task ExpiredDeviceReceiptDoesNotIssueATokenRequest()
    {
        var calls = 0;
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(StubHttpMessageHandler.JsonResponse("{}"));
        }));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);
        await Assert.ThrowsAsync<TimeoutException>(() => client.PollForTokenAsync(
            new XboxDeviceCodeResponse { DeviceCode = "expired", ExpiresIn = 900 },
            DateTime.UtcNow.AddSeconds(-1)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PollForTokenAsync_ACancelAtTheDeadlineLeavesTheCallAsACancel()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse("""{ "error": "authorization_pending" }"""))));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Whether the cancel was the person's or the code running out is the service's call, not the client's.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PollForTokenAsync(
            new XboxDeviceCodeResponse { DeviceCode = "DEV", Interval = 1 },
            DateTime.UtcNow.AddSeconds(0.5),
            canceled.Token));
    }

    [Fact]
    public async Task TryGetGamertagAsync_ARequestThatTimesOutIsNotACancel()
    {
        // What HttpClient throws when its own timeout elapses: a canceled task with an inner TimeoutException.
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw StubHttpMessageHandler.UnreachableException(timeout: true, "xboxlive.com")));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);
        var method = typeof(XboxAuthClient).GetMethod(
            "TryGetGamertagAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        var gamertag = await (Task<string?>)method.Invoke(client, ["xuid", "header", CancellationToken.None])!;

        Assert.Null(gamertag);
    }

    [Fact]
    public async Task RequestDeviceCodeAsync_ADnsFailureThrowsHostUnreachable()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            // .NET updates RequestUri to the redirect target before a send fails.
            request.RequestUri = new Uri("https://redirected.example/oauth20_connect.srf");
            throw StubHttpMessageHandler.UnreachableException(timeout: false, "redirected.example");
        }));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);

        ServiceUnavailableException ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => client.RequestDeviceCodeAsync());

        Assert.Equal("errors.http.hostUnreachable", ex.StageKey);
        KeyValuePair<string, object?> entry = Assert.Single(ex.Context!);
        Assert.Equal("host", entry.Key);
        Assert.Equal("redirected.example", entry.Value);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task RequestDeviceCodeAsync_AnOwnTimeoutThrowsHostUnreachable()
    {
        string? requestHost = null;
        using var http = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            requestHost = request.RequestUri!.Host;
            throw StubHttpMessageHandler.UnreachableException(timeout: true, requestHost);
        }));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);

        ServiceUnavailableException ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => client.RequestDeviceCodeAsync());

        Assert.Equal("errors.http.hostUnreachable", ex.StageKey);
        Assert.NotNull(requestHost);
        KeyValuePair<string, object?> entry = Assert.Single(ex.Context!);
        Assert.Equal("host", entry.Key);
        Assert.Equal(requestHost, entry.Value);
        Assert.IsType<TaskCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task RequestDeviceCodeAsync_ACallersCancelPassesThroughAsACancel()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, cancellationToken) =>
            Task.FromCanceled<HttpResponseMessage>(cancellationToken)));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.RequestDeviceCodeAsync(canceled.Token));
    }

    [Fact]
    public async Task RequestDeviceCodeAsync_AnHttpErrorStatusKeepsItsMessage()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        var client = new XboxAuthClient(http, NullLogger<XboxAuthClient>.Instance);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.RequestDeviceCodeAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal("Response status code does not indicate success: 503 (Service Unavailable).", ex.Message);
    }

    // A fixed Windows-filetime timestamp (Int64). 0x01d51856b75ee000.
    private const long FixedFiletime = 132038524800000000L;

    // The exact buffer that must be hashed+signed for: ts=FixedFiletime, GET /device/authenticate, empty
    // auth, empty body. Layout: [00 00 00 01] [00] int64BE(ts) [00] "GET\0" "/device/authenticate\0" "\0" body "\0".
    private const string ExpectedBufferHex =
        "000000010001d51856b75ee00000474554002f6465766963652f61757468656e746963617465000000";

    private static byte[] HexToBytes(string hex)
    {
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }
        return bytes;
    }

    [Fact]
    public async Task RequestDeviceCodeAsync_RequestsLegacyMbiSslScopeOnly()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return StubHttpMessageHandler.JsonResponse("""
                { "user_code": "ABCD-EFGH", "device_code": "DEV", "verification_uri": "https://microsoft.com/link", "interval": 5, "expires_in": 900 }
                """);
        }));
        var client = new XboxAuthClient(httpClient, NullLogger<XboxAuthClient>.Instance);

        await client.RequestDeviceCodeAsync();

        Assert.NotNull(requestBody);
        var decodedBody = Uri.UnescapeDataString(requestBody!.Replace('+', ' '));
        // The legacy login.live.com flow returns a refresh token with the MBI_SSL scope alone; appending
        // the modern offline_access scope makes the device-code poll fail with invalid_grant.
        Assert.Contains("scope=service::user.auth.xboxlive.com::MBI_SSL", decodedBody);
        Assert.DoesNotContain("offline_access", decodedBody);
    }

    [Fact]
    public async Task PollForTokenAsync_RejectsEphemeralAccessTokenWithoutRefreshToken()
    {
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse("""
                { "token_type": "bearer", "expires_in": 3600, "access_token": "ACCESS" }
                """))));
        var client = new XboxAuthClient(httpClient, NullLogger<XboxAuthClient>.Instance);
        var deviceCode = new XboxDeviceCodeResponse
        {
            DeviceCode = "DEV",
            Interval = 0,
            ExpiresIn = 5
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.PollForTokenAsync(deviceCode, DateTime.UtcNow.AddSeconds(5)));

        Assert.Contains("refresh token", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_SendsScopeSoLegacyEndpointDoesNotRejectWithInvalidScope()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return StubHttpMessageHandler.JsonResponse("""
                { "token_type": "bearer", "expires_in": 3600, "access_token": "ACCESS", "refresh_token": "ROTATED" }
                """);
        }));
        var client = new XboxAuthClient(httpClient, NullLogger<XboxAuthClient>.Instance);

        await client.RefreshAccessTokenAsync("SAVED-REFRESH-TOKEN");

        Assert.NotNull(requestBody);
        var decodedBody = Uri.UnescapeDataString(requestBody!.Replace('+', ' '));
        // The legacy login.live.com refresh grant requires the scope; without it the endpoint returns
        // invalid_scope and the saved Xbox login is wiped on every restart.
        Assert.Contains("grant_type=refresh_token", decodedBody);
        Assert.Contains("scope=service::user.auth.xboxlive.com::MBI_SSL", decodedBody);
    }

    [Theory]
    [InlineData(2148916227, "signalr.xbox.mapping.errors.accountBanned")]
    [InlineData(2148916233, "signalr.xbox.mapping.errors.noXboxProfile")]
    [InlineData(2148916234, "signalr.xbox.mapping.errors.termsNotAccepted")]
    [InlineData(2148916235, "signalr.xbox.mapping.errors.regionUnavailable")]
    [InlineData(2148916236, "signalr.xbox.mapping.errors.ageVerificationRequired")]
    [InlineData(2148916237, "signalr.xbox.mapping.errors.ageVerificationRequired")]
    [InlineData(2148916238, "signalr.xbox.mapping.errors.childAccount")]
    public async Task EnsureXblAuthSuccessAsync_MapsKnownXErrCodesToStageKeys(long xErr, string expectedStageKey)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                $$"""{ "Identity": "0", "XErr": {{xErr}}, "Message": "", "Redirect": "" }""",
                Encoding.UTF8,
                "application/json")
        };

        var ex = await Assert.ThrowsAsync<XboxLogonException>(
            () => XboxAuthClient.EnsureXblAuthSuccessAsync(response));

        Assert.Equal(expectedStageKey, ex.StageKey);
        Assert.Null(ex.Context);
    }

    [Fact]
    public async Task EnsureXblAuthSuccessAsync_SurfacesUnknownXErrAndPlainHttpFailures()
    {
        using var unknownXErr = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{ "XErr": 2148916299 }""", Encoding.UTF8, "application/json")
        };
        var ex = await Assert.ThrowsAsync<XboxLogonException>(
            () => XboxAuthClient.EnsureXblAuthSuccessAsync(unknownXErr));
        Assert.Equal("signalr.xbox.mapping.errors.refused", ex.StageKey);
        Assert.Equal(2148916299L,ex.Context?["code"]);

        using var nonJson = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("<html>upstream error</html>", Encoding.UTF8, "text/html")
        };
        ex = await Assert.ThrowsAsync<XboxLogonException>(
            () => XboxAuthClient.EnsureXblAuthSuccessAsync(nonJson));
        Assert.Equal("signalr.xbox.mapping.errors.httpFailure", ex.StageKey);
        Assert.Equal(503, ex.Context?["status"]);

        using var success = new HttpResponseMessage(HttpStatusCode.OK);
        await XboxAuthClient.EnsureXblAuthSuccessAsync(success);
    }

    [Fact]
    public void SignatureBuffer_HasExactGoldenLayout()
    {
        byte[] buffer = XblRequestSigner.BuildSignatureBuffer(
            FixedFiletime, "GET", "/device/authenticate", string.Empty, Array.Empty<byte>());

        string actualHex = Convert.ToHexString(buffer).ToLowerInvariant();

        Assert.Equal(ExpectedBufferHex, actualHex);

        // Structural invariants in case the golden hex is ever regenerated.
        Assert.Equal(41, buffer.Length);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, buffer[0..4]); // policy version
        Assert.Equal(0x00, buffer[4]);                                      // separator
        Assert.Equal(HexToBytes("01d51856b75ee000"), buffer[5..13]);        // int64 BE timestamp
        Assert.Equal(0x00, buffer[13]);                                     // separator
        Assert.Equal(0x00, buffer[^1]);                                     // trailing null after body
    }

    [Fact]
    public void SignatureBuffer_BodyAndAuthArePlacedAndNullTerminated()
    {
        byte[] body = System.Text.Encoding.ASCII.GetBytes("{\"a\":1}");
        byte[] buffer = XblRequestSigner.BuildSignatureBuffer(
            FixedFiletime, "POST", "/device/authenticate", "XBL3.0 x=uhs;tok", body);

        using var ms = new System.IO.MemoryStream();
        ms.Write(new byte[] { 0x00, 0x00, 0x00, 0x01 });
        ms.WriteByte(0x00);
        ms.Write(HexToBytes("01d51856b75ee000"));
        ms.WriteByte(0x00);
        void Z(string s) { var b = System.Text.Encoding.ASCII.GetBytes(s); ms.Write(b); ms.WriteByte(0x00); }
        Z("POST");
        Z("/device/authenticate");
        Z("XBL3.0 x=uhs;tok");
        ms.Write(body);
        ms.WriteByte(0x00);

        Assert.Equal(ms.ToArray(), buffer);
    }

    [Fact]
    public void SignatureHeader_Is76BytesAndVerifies()
    {
        using var signer = XblRequestSigner.CreateNew();

        string headerBase64 = signer.SignAt(FixedFiletime, "GET", "/device/authenticate", string.Empty, Array.Empty<byte>());
        byte[] header = Convert.FromBase64String(headerBase64);

        // Decoded header layout: [4 policy] + [8 int64BE ts] + [64 r||s IEEE-P1363] = 76 bytes.
        Assert.Equal(76, header.Length);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, header[0..4]);
        Assert.Equal(HexToBytes("01d51856b75ee000"), header[4..12]);

        byte[] signature = header[12..76];
        Assert.Equal(64, signature.Length); // 32-byte r || 32-byte s, NOT DER

        byte[] signedBuffer = HexToBytes(ExpectedBufferHex);
        bool verified = signer.PublicKey.VerifyData(
            signedBuffer, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(verified, "Signature did not verify over the golden buffer with SHA256/IEEE-P1363.");
    }

    [Fact]
    public void ProofKey_CoordinatesAre32BytesBase64Url()
    {
        using var signer = XblRequestSigner.CreateNew();
        var jwk = signer.GetProofKey();

        Assert.Equal("P-256", jwk.Crv);
        Assert.Equal("EC", jwk.Kty);

        Assert.DoesNotContain('+', jwk.X!);
        Assert.DoesNotContain('/', jwk.X!);
        Assert.DoesNotContain('=', jwk.X!);

        Assert.Equal(32, Base64UrlDecode(jwk.X!).Length);
        Assert.Equal(32, Base64UrlDecode(jwk.Y!).Length);
    }

    [Fact]
    public void Signer_KeyRoundTrips_ThroughPkcs8()
    {
        using var original = XblRequestSigner.CreateNew();
        string pkcs8 = original.ExportPkcs8Base64();

        using var restored = XblRequestSigner.FromPkcs8Base64(pkcs8);

        // Same device identity: identical public proof-key coordinates.
        var jwkOriginal = original.GetProofKey();
        var jwkRestored = restored.GetProofKey();
        Assert.Equal(jwkOriginal.X, jwkRestored.X);
        Assert.Equal(jwkOriginal.Y, jwkRestored.Y);

        // A signature minted by the restored signer verifies with the original's public key.
        string headerBase64 = restored.SignAt(FixedFiletime, "GET", "/device/authenticate", string.Empty, Array.Empty<byte>());
        byte[] signature = Convert.FromBase64String(headerBase64)[12..76];
        byte[] signedBuffer = HexToBytes(ExpectedBufferHex);

        Assert.True(original.PublicKey.VerifyData(
            signedBuffer, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void MsaTokenResponse_ParsesSnakeCaseSuccessPayload()
    {
        const string json = """
        { "token_type": "bearer", "expires_in": 3600, "access_token": "ACCESS", "refresh_token": "REFRESH" }
        """;

        var token = JsonSerializer.Deserialize<XboxMsaTokenResponse>(json);

        Assert.NotNull(token);
        Assert.Equal("ACCESS", token!.AccessToken);
        Assert.Equal("REFRESH", token.RefreshToken);
        Assert.Equal(3600, token.ExpiresIn);
        Assert.Null(token.Error);
    }

    [Fact]
    public void MsaTokenResponse_ParsesPendingErrorPayload()
    {
        const string json = """{ "error": "authorization_pending" }""";

        var token = JsonSerializer.Deserialize<XboxMsaTokenResponse>(json);

        Assert.NotNull(token);
        Assert.Null(token!.AccessToken);
        Assert.Equal("authorization_pending", token.Error);
    }

    [Fact]
    public void DeviceCodeResponse_ParsesChallengePayload()
    {
        const string json = """
        { "user_code": "ABCD-EFGH", "device_code": "DEV", "verification_uri": "https://microsoft.com/link", "interval": 5, "expires_in": 900 }
        """;

        var code = JsonSerializer.Deserialize<XboxDeviceCodeResponse>(json);

        Assert.NotNull(code);
        Assert.Equal("ABCD-EFGH", code!.UserCode);
        Assert.Equal("DEV", code.DeviceCode);
        Assert.Equal("https://microsoft.com/link", code.VerificationUri);
        Assert.Equal(5, code.Interval);
        Assert.Equal(900, code.ExpiresIn);
    }

    [Fact]
    public void BuildXblAuthorizationHeader_HasExactFormat()
    {
        Assert.Equal("XBL3.0 x=theUhs;theToken", XboxAuthClient.BuildXblAuthorizationHeader("theUhs", "theToken"));
    }

    [Fact]
    public void CollectFilePathFragments_StripsQueryDeduplicatesAndSkipsExcludedFiles()
    {
        const string guidA = "11111111-2222-3333-4444-555555555555";
        const string guidB = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        var files = new List<XboxPackageFile>
        {
            // A normal file (no query).
            new() { FileName = "a.bin", FileSize = 10, RelativeUrl = $"/filestreamingservice/files/{guidA}", CdnRootPaths = new[] { "https://assets1.xboxlive.com" } },
            // Same GUID with a signing query string - the query must be stripped, then de-duped against the first.
            new() { FileName = "a.bin", FileSize = 10, RelativeUrl = $"/filestreamingservice/files/{guidA}?P1=1&P2=2", CdnRootPaths = new[] { "https://assets1.xboxlive.com" } },
            // A distinct second file.
            new() { FileName = "b.bin", FileSize = 10, RelativeUrl = $"/filestreamingservice/files/{guidB}", CdnRootPaths = new[] { "https://assets1.xboxlive.com" } },
            // Excluded extensions are skipped.
            new() { FileName = "skip.phf", FileSize = 10, RelativeUrl = "/filestreamingservice/files/cccccccc-1111-2222-3333-444444444444", CdnRootPaths = new[] { "https://assets1.xboxlive.com" } },
            new() { FileName = "skip.xsp", FileSize = 10, RelativeUrl = "/filestreamingservice/files/dddddddd-1111-2222-3333-444444444444", CdnRootPaths = new[] { "https://assets1.xboxlive.com" } },
            // Files missing required fields are skipped (no CdnRootPaths).
            new() { FileName = "bad.bin", FileSize = 10, RelativeUrl = "/filestreamingservice/files/eeeeeeee-1111-2222-3333-444444444444", CdnRootPaths = null },
        };

        List<string> fragments = XboxAuthClient.CollectFilePathFragments(files, out string? cdnHost, out bool fileIncomplete);

        Assert.True(fileIncomplete);
        Assert.Equal("assets1.xboxlive.com", cdnHost);
        Assert.Equal(2, fragments.Count);
        Assert.Contains($"/filestreamingservice/files/{guidA}", fragments);
        Assert.Contains($"/filestreamingservice/files/{guidB}", fragments);
        Assert.DoesNotContain(fragments, f => f.Contains('?'));
    }

    [Fact]
    public void CollectFilePathFragments_EmptyInput_YieldsNoFragmentsAndNullHost()
    {
        List<string> fragments = XboxAuthClient.CollectFilePathFragments(new List<XboxPackageFile>(), out string? cdnHost, out bool fileIncomplete);

        Assert.False(fileIncomplete);
        Assert.Empty(fragments);
        Assert.Null(cdnHost);
    }

    [Fact]
    public async Task PollForTokenAsync_ContinuesAfterHtml503ResponseAsync()
    {
        int calls = 0;
        using HttpClient http = new(new StubHttpMessageHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("<html><body>Service Unavailable</body></html>", Encoding.UTF8, "text/html")
                });
            }

            return Task.FromResult(StubHttpMessageHandler.JsonResponse("""
                { "token_type": "bearer", "expires_in": 3600, "access_token": "ACCESS", "refresh_token": "REFRESH" }
                """));
        }));
        XboxAuthClient client = new(http, NullLogger<XboxAuthClient>.Instance);
        XboxMsaTokenResponse token = await client.PollForTokenAsync(
            new XboxDeviceCodeResponse { DeviceCode = "DEV", Interval = 1, ExpiresIn = 25 },
            DateTime.UtcNow.AddSeconds(25));

        Assert.Equal(2, calls);
        Assert.Equal("ACCESS", token.AccessToken);
    }

    [Fact]
    public async Task PollForTokenAsync_ThrowsWhenNoFurtherPollFitsBeforeExpiryAsync()
    {
        int calls = 0;
        using HttpClient http = new(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw StubHttpMessageHandler.UnreachableException(timeout: false, "login.live.com");
        }));
        XboxAuthClient client = new(http, NullLogger<XboxAuthClient>.Instance);
        ServiceUnavailableException error = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            client.PollForTokenAsync(
                new XboxDeviceCodeResponse { DeviceCode = "DEV", Interval = 1, ExpiresIn = 5 },
                DateTime.UtcNow.AddSeconds(5)));

        Assert.Equal(1, calls);
        Assert.NotNull(error.Context);
        Assert.Contains("login.live.com", JsonSerializer.Serialize(error.Context));
    }

    [Theory]
    [InlineData("html-200")]
    [InlineData("empty-body")]
    [InlineData("null-body")]
    public async Task PollForTokenAsync_ThrowsTimeoutWhenLastAnswerBeforeExpiryIsBadPageAsync(string answerKind)
    {
        int calls = 0;
        using HttpClient http = new(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(BadTokenAnswer(answerKind));
        }));
        XboxAuthClient client = new(http, NullLogger<XboxAuthClient>.Instance);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            client.PollForTokenAsync(
                new XboxDeviceCodeResponse { DeviceCode = "DEV", Interval = 1, ExpiresIn = 5 },
                DateTime.UtcNow.AddSeconds(5)));

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("html-200")]
    [InlineData("empty-body")]
    [InlineData("null-body")]
    public async Task RefreshAccessTokenAsync_ThrowsNonValidationErrorOnBadPageAsync(string answerKind)
    {
        using HttpClient http = new(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(BadTokenAnswer(answerKind))));
        XboxAuthClient client = new(http, NullLogger<XboxAuthClient>.Instance);

        Exception error = await Record.ExceptionAsync(() => client.RefreshAccessTokenAsync("saved-refresh"));

        Assert.NotNull(error);
        Assert.IsNotType<ValidationException>(error);
    }

    internal static HttpResponseMessage BadTokenAnswer(string answerKind) => answerKind switch
    {
        "html-200" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>Sign in portal</body></html>", Encoding.UTF8, "text/html")
        },
        "empty-body" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Empty, Encoding.UTF8, "application/json")
        },
        "null-body" => StubHttpMessageHandler.JsonResponse("null"),
        _ => throw new ArgumentOutOfRangeException(nameof(answerKind), answerKind, null)
    };

    private static byte[] Base64UrlDecode(string value)
    {
        string s = value.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
