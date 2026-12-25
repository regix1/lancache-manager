using System.Net.Sockets;
using System.Reflection;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The prefill game picker reads each app's cache status from the daemon. While the daemon is stopped, every
/// cache-status read must name the reason "disconnected", not "status unavailable", so the picker shows that the
/// prefill service disconnected.
/// </summary>
public sealed class CacheStatusDisconnectedDaemonTests
{
    // One read per overload, keyed by the type of its first parameter.
    private static readonly Dictionary<Type, Func<DaemonClientBase, DateTimeOffset, Task<CacheStatusResult>>> Reads = new()
    {
        [typeof(IReadOnlyList<uint>)] = (client, expiresAtUtc) => client.CheckCacheStatusAsync(
            [10],
            [new CachedDepotInput { AppId = 10, DepotId = 11, ManifestId = 12 }],
            [new CacheAppScope { AppId = 10, Authority = CacheAuthority.Snapshot }],
            expiresAtUtc,
            operatingSystems: null),
        [typeof(IReadOnlyList<CachedAppInput>)] = (client, expiresAtUtc) => client.CheckCacheStatusAsync(
            [new CachedAppInput { AppId = "10" }],
            expiresAtUtc,
            languages: null)
    };

    [Fact]
    public async Task EveryCacheStatusReadOfAStoppedDaemonNamesItDisconnectedAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var overloads = typeof(DaemonClientBase)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => method.Name == nameof(DaemonClientBase.CheckCacheStatusAsync))
            .ToList();
        Assert.NotEmpty(overloads);
        var wrong = new List<string>();
        foreach (var overload in overloads)
        {
            if (!Reads.TryGetValue(overload.GetParameters()[0].ParameterType, out var read))
            {
                wrong.Add($"{overload}: no read is written for this overload");
                continue;
            }

            // The daemon's container stopped: its socket file is still there and nothing listens on it, so every
            // connect is refused at once. A socket bound to the path that never listens holds the file the same way.
            var socketPath = Path.Combine(Path.GetTempPath(), $"lcm_{Guid.NewGuid():N}.sock");
            using var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            stale.Bind(new UnixDomainSocketEndPoint(socketPath));
            try
            {
                using var client = new SocketDaemonClient(
                    socketPath,
                    sharedSecret: null,
                    logger: NullLogger<SocketDaemonClient>.Instance)
                { SignInLostStageKey = "errors.steam.signInLost" };

                var result = await read(client, DateTimeOffset.UtcNow.AddMinutes(2)).WaitAsync(TimeSpan.FromSeconds(20));

                var reasons = result.Apps.Select(app => app.Reason).Distinct().ToList();
                if (reasons is not [CacheReason.Disconnected])
                {
                    wrong.Add($"{overload}: the picker was told {string.Join(", ", reasons)} instead of {CacheReason.Disconnected}");
                }
            }
            finally
            {
                File.Delete(socketPath);
            }
        }

        Assert.True(wrong.Count == 0,
            "while the prefill daemon was stopped, a cache-status read named the wrong reason: " + string.Join("; ", wrong));
    }
}
