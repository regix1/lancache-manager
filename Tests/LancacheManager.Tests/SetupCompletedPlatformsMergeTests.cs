using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Models.ApiRequests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

public sealed class SetupCompletedPlatformsMergeTests : IDisposable
{
    private readonly string _root;

    public SetupCompletedPlatformsMergeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-setup-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void TwoSavesFromOneOldCopyKeepBothFinishedPlatforms()
    {
        StateService stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
            state.CompletedPlatforms = """{"steam":null,"epic":false,"xbox":false}""");
        SystemController controller = CreateController(stateService);

        PatchPlatforms(controller, """{"steam":"github","epic":false,"xbox":false}""");
        PatchPlatforms(controller, """{"steam":null,"epic":true,"xbox":false}""");
        PatchPlatforms(controller, """{"steam":null,"epic":false,"xbox":true}""");

        using JsonDocument stored = JsonDocument.Parse(stateService.GetState().CompletedPlatforms!);
        Assert.Equal("github", stored.RootElement.GetProperty("steam").GetString());
        Assert.True(stored.RootElement.GetProperty("epic").GetBoolean());
        Assert.True(stored.RootElement.GetProperty("xbox").GetBoolean());
    }

    [Fact]
    public void UpdatedSteamChoiceReplacesPreviousChoiceWhileKeepingOtherFinishedPlatforms()
    {
        StateService stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
            state.CompletedPlatforms = """{"steam":"github","epic":true,"xbox":false}""");
        SystemController controller = CreateController(stateService);

        PatchPlatforms(controller, """{"steam":"steam","epic":false,"xbox":false}""");

        using JsonDocument stored = JsonDocument.Parse(stateService.GetState().CompletedPlatforms!);
        Assert.Equal("steam", stored.RootElement.GetProperty("steam").GetString());
        Assert.True(stored.RootElement.GetProperty("epic").GetBoolean());
        Assert.False(stored.RootElement.GetProperty("xbox").GetBoolean());
    }

    [Fact]
    public void ExplicitNullClearsStoredCompletedPlatforms()
    {
        StateService stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
            state.CompletedPlatforms = """{"steam":"github","epic":true,"xbox":true}""");
        SystemController controller = CreateController(stateService);

        PatchPlatforms(controller, null);

        Assert.Null(stateService.GetState().CompletedPlatforms);
    }

    [Fact]
    public void NonObjectValuePreservesStoredCompletedPlatforms()
    {
        StateService stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
            state.CompletedPlatforms = """{"steam":"github","epic":true,"xbox":false}""");
        SystemController controller = CreateController(stateService);

        PatchPlatforms(controller, "not-json");

        using JsonDocument stored = JsonDocument.Parse(stateService.GetState().CompletedPlatforms!);
        Assert.Equal("github", stored.RootElement.GetProperty("steam").GetString());
        Assert.True(stored.RootElement.GetProperty("epic").GetBoolean());
        Assert.False(stored.RootElement.GetProperty("xbox").GetBoolean());
    }

    private static void PatchPlatforms(SystemController controller, string? platforms)
    {
        var request = new UpdateSetupStatusRequest { CompletedPlatforms = platforms };
        ActionResult<SetupUpdateResponse> result = controller.UpdateSetupStatus(request);
        Assert.IsType<OkObjectResult>(result.Result);
    }

    private SystemController CreateController(StateService stateService)
    {
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;

        return new SystemController(
            stateService,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            pathResolver,
            cacheClearingService: null!,
            steamKit2Service: null!,
            datasourceService: null!,
            notifications: null!,
            userPreferencesService: null!,
            capabilityService: null!,
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }
}
