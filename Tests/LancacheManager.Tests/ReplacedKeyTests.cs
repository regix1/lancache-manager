using LancacheManager.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// What an API key still allows once it was replaced, asked of the service that keeps the key and of the window
/// that password recovery was opened in with it.
/// </summary>
public sealed class ReplacedKeyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-replaced-key-{Guid.NewGuid():N}");
    private readonly ApiKeyService _keys;

    public ReplacedKeyTests()
    {
        Directory.CreateDirectory(_root);
        _keys = StateTestMethods.NewApiKeyService(StateTestMethods.Configuration(_root, authenticationEnabled: false));
    }

    [Fact]
    public async Task OfTwoKeyChangesAtOnceWithOneKeyOnlyTheFirstSucceedsAsync()
    {
        string shown = _keys.GetApiKey();
        using var together = new Barrier(2);

        (string oldKey, string newKey)?[] changes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            together.SignalAndWait();
            return _keys.RegenerateApiKey(shown);
        })));

        (string oldKey, string newKey)? change = Assert.Single(changes, change => change is not null);
        Assert.Equal(shown, change!.Value.oldKey);
        Assert.Equal(change.Value.newKey, _keys.GetApiKey());
    }

    [Fact]
    public void ASignInThatShowedTheReplacedKeyIsToldSo()
    {
        string shownHash = ApiKeyService.HashOf(_keys.GetApiKey());
        Assert.True(_keys.IsCurrentKey(shownHash));

        _keys.RegenerateApiKey();

        Assert.False(_keys.IsCurrentKey(shownHash));
        Assert.True(_keys.IsCurrentKey(null), "a sign-in that had to show no key does not depend on it");
    }

    [Fact]
    public void ClosingTheRecoveryLeavesTheHourForTheFirstAccountOpen()
    {
        var window = new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance);
        Assert.True(window.OpenRecovery());

        window.CloseRecovery();

        Assert.False(window.IsRecoveryOpen);
        Assert.True(window.IsOpen);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
