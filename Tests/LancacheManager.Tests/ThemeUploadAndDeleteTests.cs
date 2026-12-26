using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

/// <summary>
/// A theme named "High Contrast" must not be accepted and then removed by the next list read, and
/// deleting a TOML theme must leave a JSON theme sharing the same id untouched. An upload over the size limit
/// is answered as such.
/// </summary>
// The booted app uses the suite's shared database.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ThemeUploadAndDeleteTests : IDisposable
{
    private readonly ThemeControllerCancelTests _themes = new();

    [Fact]
    public async Task AHighContrastThemeIsNotStoredAndDeletedOnListReadAsync()
    {
        ThemeController controller = Controller();
        string filePath = Path.Combine(_themes.ThemesDirectory, "high-contrast.toml");
        string toml =
            "[meta]\nname = \"High Contrast\"\nid = \"high-contrast\"\nversion = \"1.0.0\"\n\n"
            + "[colors]\nprimaryColor = \"#ffffff\"\nbgPrimary = \"#000000\"\ntextPrimary = \"#ffffff\"\nbgSecondary = \"#111111\"\n";

        ActionResult<ThemeUploadResponse> upload = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("high-contrast.toml", toml),
            expectedVersion: null,
            createOnly: true);

        if (upload.Result is BadRequestObjectResult)
        {
            Assert.False(File.Exists(filePath), "Rejected high-contrast upload must not leave a file on disk");
            return;
        }

        Assert.IsType<OkObjectResult>(upload.Result);
        Assert.True(File.Exists(filePath), "Accepted high-contrast upload was not written to disk");

        ActionResult<List<ThemeInfo>> listed = await Controller().GetThemesAsync();
        OkObjectResult ok = Assert.IsType<OkObjectResult>(listed.Result);
        List<ThemeInfo> items = Assert.IsType<List<ThemeInfo>>(ok.Value);

        Assert.True(File.Exists(filePath), "GET /api/themes deleted high-contrast.toml after UploadThemeAsync accepted it");
        Assert.Contains(items, item => item.Id == "high-contrast" && item.Format == "toml");
        Assert.IsType<ContentResult>(await Controller().GetThemeAsync("high-contrast", CancellationToken.None));
    }

    [Fact]
    public async Task DeletingATomlThemeKeepsTheJsonThemeWithTheSameIdAsync()
    {
        string tomlPath = Path.Combine(_themes.ThemesDirectory, "ocean.toml");
        string jsonPath = Path.Combine(_themes.ThemesDirectory, "ocean.json");
        string tomlContent =
            "[meta]\nname = \"Ocean\"\nid = \"ocean\"\nversion = \"1.0.0\"\n\n"
            + "[colors]\nprimaryColor = \"#00aa88\"\nbgPrimary = \"#101018\"\ntextPrimary = \"#f0f0f0\"\nbgSecondary = \"#181824\"\n";
        string jsonContent = """{"name":"Ocean","colors":{"primaryColor":"#0088ff"}}""";

        await using TestDatabase database = await TestDatabase.CreateAsync();
        Directory.CreateDirectory(_themes.ThemesDirectory);
        await File.WriteAllTextAsync(tomlPath, tomlContent);
        await File.WriteAllTextAsync(jsonPath, jsonContent);

        ActionResult<ThemeDeleteResponse> deleted = Controller(database.Factory).DeleteTheme("ocean");
        OkObjectResult ok = Assert.IsType<OkObjectResult>(deleted.Result);
        ThemeDeleteResponse response = Assert.IsType<ThemeDeleteResponse>(ok.Value);

        Assert.False(File.Exists(tomlPath), "DELETE /api/themes/ocean did not remove ocean.toml");
        Assert.True(File.Exists(jsonPath), "DELETE /api/themes/ocean also deleted ocean.json");
        Assert.Equal(jsonContent, await File.ReadAllTextAsync(jsonPath));
        Assert.Contains("ocean.toml", response.FilesDeleted);
        Assert.DoesNotContain("ocean.json", response.FilesDeleted);
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("[]", true)]
    [InlineData("\"x\"", false)]
    [InlineData("\"x\"", true)]
    [InlineData("""{"name":5,"colors":{}}""", false)]
    [InlineData("""{"name":5,"colors":{}}""", true)]
    [InlineData("""{"name":null,"colors":{}}""", false)]
    public async Task AJsonThemeOfTheWrongShapeIsRefusedWithASentenceAsync(string text, bool createOnly)
    {
        ActionResult<ThemeUploadResponse> upload = await Controller().UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("wrong.json", text), createOnly: createOnly);

        BadRequestObjectResult refused = Assert.IsType<BadRequestObjectResult>(upload.Result);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<ErrorResponse>(refused.Value).Error), "the answer names no reason");
        Assert.Empty(Directory.GetFileSystemEntries(_themes.ThemesDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATomlThemeKeepsItsIdBesideAJsonThemeOfThatIdAsync(bool createOnly)
    {
        const string json = """{"name":"Ocean","colors":{}}""";
        const string toml = "name = \"Ocean\"\n";
        ThemeController controller = Controller();
        string jsonPath = Path.Combine(_themes.ThemesDirectory, "ocean.json");
        await File.WriteAllTextAsync(jsonPath, json);

        ActionResult<ThemeUploadResponse> upload = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("ocean.toml", toml), createOnly: createOnly);

        Assert.Equal("ocean", Assert.IsType<ThemeUploadResponse>(Assert.IsType<OkObjectResult>(upload.Result).Value).ThemeId);
        Assert.Equal(toml, await File.ReadAllTextAsync(Path.Combine(_themes.ThemesDirectory, "ocean.toml")));
        Assert.Equal(json, await File.ReadAllTextAsync(jsonPath));
    }

    [Fact]
    public async Task AnUploadIsStoredUpToOneMegabyteAndNamedWhenItIsOverTheLimitAsync()
    {
        using EndpointAuthorizationHost host = new(
            testServices: services => services.AddSingleton<IStartupFilter, OverLimitBody>());
        using HttpClient admin = await host.CreateAdminClientAsync();

        // In Development an answer carries the exception's own text in place of the key.
        host.Application.Services.GetRequiredService<IHostEnvironment>().EnvironmentName = Environments.Production;

        // The test server enforces no size limit, so the size of this request is compared with the route's own.
        string text = "name = \"Large\"\n".PadRight(1024 * 1024 - 1, '#');
        using MultipartFormDataContent large = ThemeForm("large.toml", text);
        long limit = typeof(ThemeController).GetMethod(nameof(ThemeController.UploadThemeAsync))!
            .GetCustomAttributes().OfType<IRequestSizeLimitMetadata>().Single().MaxRequestBodySize!.Value;
        Assert.True(large.Headers.ContentLength <= limit,
            $"a theme of just under 1 MB makes a request of {large.Headers.ContentLength} bytes, and the route takes {limit}");
        using HttpResponseMessage stored = await admin.PostAsync("/api/themes/upload", large);
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        Assert.Equal(text, await admin.GetStringAsync("/api/themes/large"));

        using HttpRequestMessage form = new(HttpMethod.Post, "/api/themes/upload") { Content = ThemeForm("mine.toml", "name = \"Mine\"") };
        await AssertTooLargeAsync(admin, form);
        using HttpRequestMessage json = new(HttpMethod.Put, "/api/themes/preferences/guest")
        {
            Content = JsonContent.Create(new ThemePreferenceRequest { ThemeId = "large" })
        };
        await AssertTooLargeAsync(admin, json);

        using StringContent damaged = new("no part of a form", Encoding.UTF8);
        damaged.Headers.Remove("Content-Type");
        damaged.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=part");
        using HttpResponseMessage refused = await admin.PostAsync("/api/themes/upload", damaged);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    public void Dispose() => _themes.Dispose();

    private static MultipartFormDataContent ThemeForm(string fileName, string text) =>
        new() { { new StringContent(text, Encoding.UTF8), "file", fileName } };

    private static async Task AssertTooLargeAsync(HttpClient client, HttpRequestMessage request)
    {
        request.Headers.Add(OverLimitBody.HeaderName, "1");
        using HttpResponseMessage answer = await client.SendAsync(request);
        string body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"{request.Method} {request.RequestUri} answered {(int)answer.StatusCode}: {body}");
        using JsonDocument document = JsonDocument.Parse(body);
        Assert.Equal("errors.http.tooLarge", document.RootElement.GetProperty("stageKey").GetString());
    }

    private ThemeController Controller(TestDbContextFactory? contexts = null)
    {
        ThemeController controller = _themes.Themes(contexts: contexts);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    /// <summary>Gives a marked request the body of one that is over the server's size limit: its first read is refused.</summary>
    private sealed class OverLimitBody : IStartupFilter
    {
        internal const string HeaderName = "X-Over-Limit";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate following) =>
            {
                if (context.Request.Headers.ContainsKey(HeaderName))
                {
                    context.Request.Body = new RefusedStream();
                }
                return following(context);
            });
            next(app);
        };
    }

    private sealed class RefusedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
    }
}
