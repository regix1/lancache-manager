using LancacheManager.Core.Services.Xbox;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// Coverage for the Xbox naming fix: the fragment-shape validator must accept BOTH Xbox content-URL
/// shapes, and the consumer candidate-service filter must include the <c>xboxlive</c> tag the prefill
/// daemon's assets1.xboxlive.com traffic lands under (in addition to the legacy <c>wsus</c> tag).
///
/// These fixtures are kept BYTE-FOR-BYTE identical to the Rust mirror
/// (<c>rust-processor/src/log_processor.rs</c> <c>mod xbox_fragment_guard_tests</c>) so
/// <see cref="XboxMappingService.IsValidFragment"/> and <c>cache_utils::is_valid_xbox_fragment</c>
/// stay behaviorally in sync. The rule is: filestreamingservice marker (DO-client path) OR
/// &gt;=2 well-formed 8-4-4-4-12 GUIDs (assets1 package path).
/// </summary>
public class XboxFragmentValidationTests
{
    // The real prefill fragment the daemon emits for Black Ops 4 (assets1.xboxlive.com), carrying
    // three GUIDs. SAME string as the Rust BO4_FRAGMENT fixture.
    private const string Bo4Fragment =
        "/4/e4393384-8ff0-4d92-aac1-bad1fb53178a/cdaa6a83-240e-4888-b462-5a0d2c5aa90e/1.0.23.1.04470f65-eb47-428d-89de-d70e05f73369/bo4-ww-en-fr_1.0.23.1_x64__ht1qfjb0gaftw";

    // The Delivery-Optimization client object path (marker + one GUID). SAME GUID as the Rust fixture.
    private const string FilestreamingFragment =
        "/filestreamingservice/files/12345678-90ab-cdef-1234-567890abcdef";

    [Fact]
    public void IsValidFragment_AcceptsRealAssets1PrefillFragment()
    {
        // The naming bug: this real assets1 fragment was previously REJECTED (no filestreamingservice
        // marker), leaving XboxCdnPatterns empty. It has >=2 GUIDs, so it must now validate.
        Assert.True(XboxMappingService.IsValidFragment(Bo4Fragment));
    }

    [Fact]
    public void IsValidFragment_AcceptsFilestreamingServicePath()
    {
        // The legacy DO-client path must still validate (marker + 1 GUID).
        Assert.True(XboxMappingService.IsValidFragment(FilestreamingFragment));
        Assert.True(XboxMappingService.IsValidFragment(
            "http://assets1.xboxlive.com" + FilestreamingFragment + "?P1=1"));
        Assert.True(XboxMappingService.IsValidFragment(
            "/filestreamingservice/files/ABCDEF12-3456-7890-ABCD-EF1234567890"));
        // Uppercase MARKER (not just hex) with exactly one GUID. _filestreamingFragmentRegex is
        // RegexOptions.IgnoreCase, so this validates via the marker branch alone. SAME fixture as the
        // Rust accepts_uppercase_filestreamingservice_marker test, locking the C#<->Rust equivalence.
        Assert.True(XboxMappingService.IsValidFragment(
            "/FILESTREAMINGSERVICE/FILES/12345678-90AB-CDEF-1234-567890ABCDEF"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/4/foo/bar")]
    [InlineData("/4/foo/bar/baz")]
    [InlineData("/c/msdownload/update/abc")]
    // Exactly ONE GUID and no filestreamingservice marker is not enough to be specific.
    [InlineData("/4/e4393384-8ff0-4d92-aac1-bad1fb53178a/pkg")]
    // Marker present but no valid GUID after it.
    [InlineData("/filestreamingservice/files/not-a-guid")]
    [InlineData("/filestreamingservice/files/12345678-90ab")]
    public void IsValidFragment_RejectsNonXboxOrMalformedFragments(string? fragment)
    {
        Assert.False(XboxMappingService.IsValidFragment(fragment));
    }

    [Theory]
    [InlineData("wsus", true)]
    [InlineData("xboxlive", true)]
    // A canonical xbox row whose name was wiped is offered again.
    [InlineData("xbox", true)]
    [InlineData("steam", false)]
    [InlineData("epicgames", false)]
    public async Task CandidateServiceFilter_IncludesXboxCacheServicesOnly(string service, bool expected)
    {
        // Runs the shipped resolver on PostgreSQL, so its own candidate filter decides. The row's URL
        // matches a titled pattern, so only the service tag can keep it out: a steam row is never
        // relabeled as an Xbox game. Same lowercase fixtures as the Rust is_xbox_cache_service guard test.
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.XboxCdnPatterns.Add(new XboxCdnPattern
            {
                ProductId = "9NBLGGH537DL",
                Title = "Halo Infinite",
                UrlFragment = FilestreamingFragment,
                CdnHost = "assets.example.test",
                LastSeenAtUtc = DateTime.UtcNow
            });
            seed.Downloads.Add(new Download
            {
                Service = service,
                ClientIp = "127.0.0.1",
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
                EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
                LastUrl = "http://assets.example.test" + FilestreamingFragment,
                IsActive = false,
                CacheHitBytes = 1024
            });
            await seed.SaveChangesAsync();
        }

        Assert.Equal(expected ? 1 : 0, await ResolverUnmatchedScanTests.NewXboxService(database.Options).ResolveDownloadsAsync());

        await using var db = database.Factory.CreateDbContext();
        Assert.Equal(expected ? "Halo Infinite" : null, (await db.Downloads.SingleAsync()).GameName);
    }
}
