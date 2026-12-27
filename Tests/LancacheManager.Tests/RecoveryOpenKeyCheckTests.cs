using System.Net;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class RecoveryOpenKeyCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-recovery-open-{Guid.NewGuid():N}");
    private readonly ApiKeyService _keys;

    public RecoveryOpenKeyCheckTests()
    {
        Directory.CreateDirectory(_root);
        _keys = StateTestMethods.NewApiKeyService(StateTestMethods.Configuration(_root, authenticationEnabled: true));
    }

    [Fact]
    public void OpenMainAdminRecovery_KeyReplacedDuringOpen_LeavesNewRecoveryOpen()
    {
        string oldKey = _keys.GetApiKey();
        var logger = new CapturingLogger<AccountClaimWindow>();
        var window = new AccountClaimWindow(logger);
        var controller = new AccountSetupController(
            new ThrowingDbContextFactory(),
            _keys,
            window,
            new PasswordHasher<UserAccount>(),
            new IdentityAuditService(new ThrowingDbContextFactory(), NullLogger<IdentityAuditService>.Instance),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            NullLogger<AccountSetupController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        bool rotated = false;
        ActionResult<MessageResponse>? reopened = null;
        logger.OnLogged = _entry =>
        {
            if (rotated)
            {
                return;
            }
            rotated = true;
            (_, string newKey) = _keys.RegenerateApiKey();
            window.CloseRecovery();
            reopened = controller.OpenMainAdminRecovery(new RecoveryWindowRequest
            {
                ApiKey = newKey,
                RecoveryToken = window.RecoveryToken
            });
        };

        controller.OpenMainAdminRecovery(new RecoveryWindowRequest
        {
            ApiKey = oldKey,
            RecoveryToken = window.RecoveryToken
        });

        Assert.True(rotated);
        Assert.NotNull(reopened);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<ObjectResult>(reopened.Result).StatusCode);
        Assert.False(_keys.ValidateApiKey(oldKey));
        Assert.True(window.IsRecoveryOpen);
    }

    [Fact]
    public void OpenRecovery_WithDecliningCheck_LeavesExistingRecoveryOpen()
    {
        var window = new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance);
        Assert.True(window.OpenRecovery());
        string oldKey = _keys.GetApiKey();

        bool opened = window.OpenRecovery(() =>
        {
            _keys.RegenerateApiKey();
            return false;
        });

        Assert.False(opened);
        Assert.False(_keys.ValidateApiKey(oldKey));
        Assert.True(window.IsRecoveryOpen);
    }

    [Fact]
    public async Task OpenRecovery_HoldsWindowLockDuringCheckAsync()
    {
        var window = new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance);
        using var enteredCheck = new ManualResetEventSlim(false);
        using var releaseCheck = new ManualResetEventSlim(false);
        Task<bool> opening = Task.Run(() => window.OpenRecovery(() =>
        {
            enteredCheck.Set();
            Assert.True(releaseCheck.Wait(TimeSpan.FromSeconds(10)));
            return false;
        }));

        Assert.True(enteredCheck.Wait(TimeSpan.FromSeconds(10)));
        Task closing = Task.Run(window.CloseRecovery);
        Assert.NotSame(closing, await Task.WhenAny(closing, Task.Delay(TimeSpan.FromMilliseconds(150))));

        releaseCheck.Set();
        Assert.False(await opening);
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(window.IsRecoveryOpen);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
