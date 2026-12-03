using LancacheManager.Infrastructure.Services;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Covers concurrent session token rotation when multiple browser tabs load simultaneously
/// and both call RotateSessionTokenAsync for the same session. Every rotated token handed
/// back as a Set-Cookie must remain valid so whichever tab's cookie lands last does not sign
/// the user out.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ConcurrentSessionTokenRotationTests : IDisposable
{
    private readonly string _root;
    private readonly ApiKeyService _apiKeyService;
    private readonly StateService _stateService;

    public ConcurrentSessionTokenRotationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lcm-concurrent-rotation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);

        var pathResolver = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        var configuration = StateTestMethods.Configuration(_root, authenticationEnabled: true);
        _apiKeyService = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver);
        var encryption = new SecureStateEncryptionService(
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dp-keys"))),
            _apiKeyService,
            NullLogger<SecureStateEncryptionService>.Instance);
        _stateService = new StateService(
            NullLogger<StateService>.Instance,
            pathResolver,
            encryption,
            new SteamAuthStorageService(
                NullLogger<SteamAuthStorageService>.Instance, pathResolver, encryption));
    }

    [Fact]
    public async Task ConcurrentRotateSessionTokenAsync_EveryIssuedTokenRemainsValid()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = new SessionService(
            database.Factory,
            _apiKeyService,
            NullLogger<SessionService>.Instance,
            _stateService,
            signalR: null!,
            StateTestMethods.Configuration(_root, authenticationEnabled: true));

        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var session = created!.Value.Session;
        await SessionAuthenticationHandlerTests.MakeRenewalDueAsync(database, session.Id);

        const int concurrentTabs = 8;
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrentTabs)
            .Select(async _ =>
            {
                await startGate.Task;
                return await service.RotateSessionTokenAsync(session, new DefaultHttpContext());
            })
            .ToArray();

        startGate.SetResult();
        var issuedTokens = (await Task.WhenAll(tasks))
            .Where(token => !string.IsNullOrEmpty(token))
            .Select(token => token!)
            .ToList();

        Assert.NotEmpty(issuedTokens);

        foreach (var token in issuedTokens)
        {
            var validated = await service.ValidateSessionAsync(token);
            Assert.True(
                validated is not null,
                $"Concurrent rotation issued {issuedTokens.Count} tokens ({issuedTokens.Distinct(StringComparer.Ordinal).Count()} distinct), and an issued token was immediately invalidated by a sibling rotation.");
        }

        Assert.Single(issuedTokens);
        Assert.NotNull(await service.ValidateSessionAsync(created.Value.RawToken));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Ignore transient temp directory cleanup errors.
        }
    }
}
