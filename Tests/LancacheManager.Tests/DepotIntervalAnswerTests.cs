using System.Globalization;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The depot scan interval takes parts of an hour, and 0 means the schedule is disabled. The answer to a save has to
/// name the interval that was stored, so a caller who set half an hour is not told that the schedule is off.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class DepotIntervalAnswerTests
{
    [Fact]
    public async Task ASavedIntervalIsAnsweredAsItWasStoredAsync()
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        DepotsController controller = new(
            fixture.Service,
            fixture.Pics,
            fixture.State,
            NullLogger<DepotsController>.Instance,
            conflictChecker: null!,
            fixture.Queue);

        var wrong = new List<string>();
        foreach (double hours in new[] { 0.5, 0.25, 1.5, 6, 0 })
        {
            ActionResult<CrawlIntervalResponse> reply = await controller.SetCrawlIntervalAsync(hours, fixture._schedules);

            Assert.Equal(TimeSpan.FromHours(hours), fixture.Service.ConfiguredInterval);
            JsonElement answer = JsonSerializer.SerializeToElement(
                Assert.IsType<OkObjectResult>(reply.Result).Value, JsonSerializerOptions.Web);
            double answered = answer.GetProperty("intervalHours").GetDouble();
            if (answered != hours)
            {
                wrong.Add(string.Create(CultureInfo.InvariantCulture, $"{hours} hours were stored and the answer says {answered}"));
            }
        }

        Assert.True(wrong.Count == 0,
            "the answer names another interval than the stored one, and 0 means disabled:\n" + string.Join("\n", wrong));
    }
}
