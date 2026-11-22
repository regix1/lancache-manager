using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Clearing client nicknames from the Data section deletes the nickname groups and their members,
/// and nothing else: the Stats only and Hidden rules on the same addresses live in the state file
/// and stay, both in the running service and in the file a restart reads.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetClientGroupsKeepsRulesTests
{
    private const string LivingRoom = "10.0.0.5";
    private const string LivingRoomSecond = "10.0.0.6";
    private const string Desk = "10.0.0.9";

    [Fact]
    public async Task ClearingNicknamesKeepsEveryStoredExclusionRuleAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "reset-client-groups-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await TestDatabase.CreateAsync();
            var now = DateTime.UtcNow;
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.ClientGroups.Add(new ClientGroup
                {
                    Nickname = "Living room",
                    CreatedAtUtc = now,
                    Members =
                    [
                        new ClientGroupMember { ClientIp = LivingRoom, AddedAtUtc = now },
                        new ClientGroupMember { ClientIp = LivingRoomSecond, AddedAtUtc = now }
                    ]
                });
                await seed.SaveChangesAsync();
            }

            var state = StateTestMethods.CreateStateService(root);
            state.SetExcludedClientRules(
            [
                new ClientExclusionRule { Ip = LivingRoom, Mode = ClientExclusionModes.Exclude },
                new ClientExclusionRule { Ip = LivingRoomSecond, Mode = ClientExclusionModes.Exclude },
                new ClientExclusionRule { Ip = Desk, Mode = ClientExclusionModes.Hide }
            ]);
            var storedKeys = state.GetExcludedClientRules().Select(rule => rule.RuleKey).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(3, storedKeys.Count);

            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            await using var serviceContext = new AppDbContext(database.Options);
            var service = new DatabaseService(
                serviceContext,
                notifications,
                NullLogger<DatabaseService>.Instance,
                pathResolver: null!,
                dbContextFactory: new TestDbContextFactory(database.Options),
                steamKit2Service: null!,
                xboxCatalogMappingService: null!,
                epicMappingService: null!,
                serviceProvider: new ServiceCollection().BuildServiceProvider(),
                cacheManagementService: null!,
                stateRepository: state,
                datasourceService: null!,
                operationTracker: tracker);
            var operationId = tracker.RegisterOperation(
                OperationType.DatabaseReset,
                "Database reset",
                new CancellationTokenSource());
            var reset = typeof(DatabaseService).GetMethod(
                "DoResetAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            await ((Task)reset.Invoke(
                service,
                [operationId, new List<string> { "ClientGroups" }, false, CancellationToken.None])!);

            Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
            await using (var verify = new AppDbContext(database.Options))
            {
                Assert.Empty(await verify.ClientGroups.AsNoTracking().ToListAsync());
                Assert.Empty(await verify.ClientGroupMembers.AsNoTracking().ToListAsync());
            }

            Assert.Equal(
                storedKeys,
                state.GetExcludedClientRules().Select(rule => rule.RuleKey).Order(StringComparer.Ordinal).ToList());
            Assert.Equal(
                storedKeys,
                StateTestMethods.CreateStateService(root).GetExcludedClientRules()
                    .Select(rule => rule.RuleKey).Order(StringComparer.Ordinal).ToList());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
