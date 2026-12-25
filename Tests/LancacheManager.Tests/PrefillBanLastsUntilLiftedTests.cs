using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A ban lasts until an admin lifts it: it has no end date in a request or in an answer, and the unused column stays
/// for an older release. The upgrade that lifts the bans past their end date keeps that date as their lift time, and
/// names the app as the one who lifted them.
/// The database cases run on PostgreSQL, the provider the upgrade runs on.
/// </summary>
public sealed class PrefillBanLastsUntilLiftedTests
{
    private const string MigrationBeforeTheRemoval = "20261223130000_SetPrefillSessionLastLoginAtDefault";
    private const string FirstLiftOfExpiredBans = "20261223220000_LiftExpiredPrefillBans";

    private static readonly string[] EndDateNames = ["expiresAt", "expiresAtUtc"];

    [Fact]
    public async Task Upgrade_LiftsTheBansPastTheirEndDateAndKeepsEveryOtherBanAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        DbContextOptions<AppDbContext> options = fixture.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheRemoval);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"BannedPrefillUsers\" (\"Username\", \"BannedUserId\", \"BanReason\", \"BannedAtUtc\", " +
                "\"ExpiresAtUtc\", \"IsLifted\", \"LiftedAtUtc\", \"LiftedBy\") VALUES " +
                "('past-end', NULL, 'past end', '2020-01-01T08:00:00Z', '2020-02-01T08:00:00Z', false, NULL, NULL), " +
                "(NULL, gen_random_uuid(), 'past end by user id', '2020-01-01T08:00:00Z', '2020-02-01T08:00:00Z', false, NULL, NULL), " +
                "('end-to-come', NULL, 'end to come', '2020-01-01T08:00:00Z', now() + interval '1 day', false, NULL, NULL), " +
                "('no-end', NULL, 'no end', '2020-01-01T08:00:00Z', NULL, false, NULL, NULL), " +
                "('lifted-past-end', NULL, 'lifted past end', '2020-01-01T08:00:00Z', '2020-02-01T08:00:00Z', true, '2020-01-15T08:00:00Z', 'first-admin'), " +
                "('lifted-no-end', NULL, 'lifted no end', '2020-01-01T08:00:00Z', NULL, true, '2020-01-16T08:00:00Z', 'second-admin')");

            await context.Database.MigrateAsync();

            var sessions = new PrefillSessionService(new TestDbContextFactory(options), NullLogger<PrefillSessionService>.Instance);
            List<BannedPrefillUser> bans = await sessions.GetAllBansAsync();
            Assert.Equal(6, bans.Count);
            string[] notLifted = bans.Where(ban => !ban.IsLifted).Select(ban => ban.BanReason!).Order().ToArray();
            Assert.True(notLifted.SequenceEqual(["end to come", "no end"]),
                "the bans that are not lifted after the upgrade: " + string.Join(", ", notLifted));

            Assert.Equal(["end to come", "no end"], (await sessions.GetActiveBansAsync()).Select(ban => ban.BanReason!).Order());
            Assert.False(await sessions.IsUsernameBannedAsync("past-end"));
            Assert.True(await sessions.IsUsernameBannedAsync("end-to-come"));
            Assert.True(await sessions.IsUsernameBannedAsync("no-end"));

            BannedPrefillUser pastEnd = Assert.Single(bans, ban => ban.Username == "past-end");
            Assert.Equal(new DateTime(2020, 2, 1, 8, 0, 0, DateTimeKind.Utc), pastEnd.LiftedAtUtc);
            Assert.Equal("system", pastEnd.LiftedBy);
            BannedPrefillUser liftedPastEnd = Assert.Single(bans, ban => ban.Username == "lifted-past-end");
            Assert.Equal(new DateTime(2020, 1, 15, 8, 0, 0, DateTimeKind.Utc), liftedPastEnd.LiftedAtUtc);
            Assert.Equal("first-admin", liftedPastEnd.LiftedBy);
            BannedPrefillUser liftedNoEnd = Assert.Single(bans, ban => ban.Username == "lifted-no-end");
            Assert.Equal(new DateTime(2020, 1, 16, 8, 0, 0, DateTimeKind.Utc), liftedNoEnd.LiftedAtUtc);
            Assert.Equal("second-admin", liftedNoEnd.LiftedBy);

            List<string> columns = await context.Database
                .SqlQueryRaw<string>("SELECT column_name::text AS \"Value\" FROM information_schema.columns WHERE table_name = 'BannedPrefillUsers'")
                .ToListAsync();
            Assert.Contains("BannedAtUtc", columns);
            Assert.Contains("ExpiresAtUtc", columns);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>
    /// A ban whose end date still lay ahead when the first update lifted the others can have run out since. The next
    /// start finds nothing left to change.
    /// </summary>
    [Fact]
    public async Task TheNextUpgrade_LiftsABanThatRanOutSinceTheFirstOneAndASecondStartChangesNothingAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        DbContextOptions<AppDbContext> options = fixture.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync(FirstLiftOfExpiredBans);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"BannedPrefillUsers\" (\"Username\", \"BanReason\", \"BannedAtUtc\", \"ExpiresAtUtc\", \"IsLifted\") VALUES " +
                "('past-end', 'past end', '2020-01-01T08:00:00Z', '2020-02-01T08:00:00Z', false), " +
                "('end-to-come', 'end to come', '2020-01-01T08:00:00Z', now() + interval '1 day', false), " +
                "('no-end', 'no end', '2020-01-01T08:00:00Z', NULL, false)");

            await context.Database.MigrateAsync();

            var sessions = new PrefillSessionService(new TestDbContextFactory(options), NullLogger<PrefillSessionService>.Instance);
            List<BannedPrefillUser> bans = await sessions.GetAllBansAsync();
            BannedPrefillUser lifted = Assert.Single(bans, ban => ban.IsLifted);
            Assert.Equal("past-end", lifted.Username);
            Assert.Equal(new DateTime(2020, 2, 1, 8, 0, 0, DateTimeKind.Utc), lifted.LiftedAtUtc);
            Assert.Equal("system", lifted.LiftedBy);

            await context.Database.MigrateAsync();

            Assert.Equal(
                JsonSerializer.Serialize(bans.OrderBy(ban => ban.Id)),
                JsonSerializer.Serialize((await sessions.GetAllBansAsync()).OrderBy(ban => ban.Id)));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABanSentWithAPastEndDateKeepsTheUserOutAndIsAnsweredWithoutOneAsync(bool byUsername)
    {
        const string username = "banned-player";
        const string sent = """{"username":"banned-player","reason":"sent by a script","expiresAt":"2020-01-01T12:00:00Z"}""";
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        (PrefillAdminController controller, _) = PrefillCacheChangeTests.NewController(database.Options);
        controller.HttpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        controller.HttpContext.RequestServices = new DaemonLookup();
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = "session-1",
                CreatedBySessionId = Guid.NewGuid(),
                AccountUsername = username,
                Status = PrefillSessionStatus.Active,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                LastLoginAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        ActionResult<BannedPrefillUserDto> answer = byUsername
            ? await controller.BanByUsernameAsync(JsonSerializer.Deserialize<BanByUsernameRequest>(sent, JsonSerializerOptions.Web)!)
            : await controller.BanBySessionAsync("session-1", JsonSerializer.Deserialize<BanRequest>(sent, JsonSerializerOptions.Web)!);
        ActionResult<List<BannedPrefillUserDto>> list = await controller.GetBansAsync(includeLifted: true);

        Assert.True(await sessions.IsUsernameBannedAsync(username), "the sent end date let the banned user in");
        JsonElement ban = AnsweredJson(answer.Result);
        JsonElement listed = Assert.Single(AnsweredJson(list.Result).EnumerateArray());
        Assert.All([ban, listed], answered =>
        {
            Assert.True(answered.GetProperty("isActive").GetBoolean());
            Assert.Equal("sent by a script", answered.GetProperty("banReason").GetString());
            Assert.Empty(answered.EnumerateObject().Select(property => property.Name).Intersect(EndDateNames));
        });
    }

    [Fact]
    public void NoBanRouteTakesOrAnswersAnEndDate()
    {
        List<MethodInfo> routes = typeof(PrefillAdminController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttributes<HttpMethodAttribute>()
                .Any(route => route.Template?.Split('/')[0] == "bans"))
            .ToList();
        List<Type> requests = routes.SelectMany(route => route.GetParameters())
            .Where(parameter => parameter.GetCustomAttribute<FromBodyAttribute>() is not null)
            .Select(parameter => parameter.ParameterType)
            .ToList();
        List<Type> answers = routes.SelectMany(route => route.GetCustomAttributes<ProducesResponseTypeAttribute>())
            .Select(response => response.Type.IsGenericType ? response.Type.GetGenericArguments()[0] : response.Type)
            .ToList();
        Assert.NotEmpty(requests);
        Assert.Contains(typeof(BannedPrefillUserDto), answers);

        List<string> endDates = requests.Concat(answers).Distinct()
            .SelectMany(type => JsonSerializerOptions.Web.GetTypeInfo(type).Properties
                .Where(property => EndDateNames.Contains(property.Name))
                .Select(property => $"{type.Name}.{property.Name}"))
            .ToList();

        Assert.True(endDates.Count == 0, "the ban routes still carry an end date: " + string.Join(", ", endDates));
    }

    private static JsonElement AnsweredJson(ActionResult? answer) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(answer).Value, JsonSerializerOptions.Web);
}
