// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Models;
using LancacheManager.Hubs;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for theme management
/// Handles theme upload, deletion, retrieval, and user preferences
/// </summary>
[ApiController]
[Route("api/themes")]
public class ThemeController : ControllerBase
{
    private readonly string _themesPath;
    private readonly ILogger<ThemeController> _logger;
    private readonly IStateService _stateRepository;
    private readonly ISignalRNotificationService _notifications;
    private readonly UserPreferencesService _preferencesService;
    private readonly SessionService _sessionService;

    // System theme IDs that cannot be deleted
    private static readonly string[] _systemThemes = { AppState.DefaultThemeId, "light-default", "graphite" };

    // Custom header carrying the SHA-256 version of the theme file text (not ETag, which proxies may rewrite).
    private const string ThemeVersionHeader = "X-Theme-Version";

    // The page cuts new ids to the same length (ThemeManager.tsx).
    private const int MaxThemeIdLength = 50;

    // Held across the store and its push, so pushes leave in the order the values were stored; otherwise
    // two saves together can leave every screen on the value the server no longer holds.
    private static readonly SemaphoreSlim _defaultGuestThemeWriteLock = new(1, 1);

    // Orders uploads from check to write and serializes them against deletes and cleanup, so two
    // saves from the same copy cannot both pass and an edit cannot recreate a deleted theme.
    private static readonly SemaphoreSlim _themeFilesWriteLock = new(1, 1);

    // A deleted theme's file waits here while the choices that name it are stored. The lists read the files of
    // the themes folder alone, so nothing in this folder is a theme.
    private string DeletedThemesPath => Path.Combine(_themesPath, ".deleted");

    public ThemeController(
        IConfiguration configuration,
        ILogger<ThemeController> logger,
        IPathResolver pathResolver,
        IStateService stateRepository,
        ISignalRNotificationService notifications,
        UserPreferencesService preferencesService,
        SessionService sessionService)
    {
        _logger = logger;
        _stateRepository = stateRepository;
        _notifications = notifications;
        _preferencesService = preferencesService;
        _sessionService = sessionService;

        _themesPath = pathResolver.GetThemesDirectory();

        // Frontend theme service handles built-in themes, backend only manages custom uploaded themes.
        // The themes directory itself is created lazily, only immediately before the upload handler
        // actually writes a custom theme file (see UploadThemeAsync) - not here - so a fresh install
        // that never uploads a custom theme doesn't end up with an empty /data/themes directory.
    }

    /// <summary>
    /// Validates and sanitizes a theme ID from a request.
    /// Returns null with the sanitized themeId if valid, or an IActionResult error if invalid.
    /// </summary>
    private (string? themeId, ActionResult? error) SanitizeThemeId(ThemePreferenceRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ThemeId))
        {
            return (null, BadRequest(ApiResponse.Error("Theme ID is required")));
        }

        string themeId = CleanThemeId(request.ThemeId);
        if (string.IsNullOrWhiteSpace(themeId))
        {
            return (null, BadRequest(ApiResponse.Error("Theme ID is required")));
        }

        if (!ThemeExists(_themesPath, themeId))
        {
            return (null, NotFound(ApiResponse.Error("Theme not found")));
        }

        return (themeId, null);
    }

    // An id holds only these characters, also the id of a file that was copied into the folder under another
    // name. An id from a request is cleaned before it is used.
    private static string CleanThemeId(string name) => Regex.Replace(name, @"[^a-zA-Z0-9-_]", "");

    private static string ThemeIdOf(string file) => CleanThemeId(Path.GetFileNameWithoutExtension(file));

    private static string ExtensionOf(string file) => Path.GetExtension(file).ToLowerInvariant();

    private static string[] ThemeFiles(string themesPath, params string[] extensions) =>
        FilePresence.IsThere(themesPath)
            ? extensions.SelectMany(type => Directory.GetFiles(themesPath, $"*{type}")).ToArray()
            : [];

    /// <summary>
    /// The one of <paramref name="themeFiles"/> that a read of an id serves, or null when none has the id. Two
    /// names can clean to one id: a TOML file goes before a JSON file, and among files of one type the exact
    /// name goes first, then the first name in ordinal order. For reads and the search for a free id; a delete
    /// and an edit name their file (<see cref="FindNamedThemeFile"/>).
    /// </summary>
    private static string? FindThemeFile(string[] themeFiles, string themeId) => themeId.Length == 0
        ? null
        : themeFiles
            .Where(file => ThemeIdOf(file) == themeId)
            .OrderBy(file => ExtensionOf(file) == ".json")
            .ThenBy(file => Path.GetFileNameWithoutExtension(file) != themeId)
            .ThenBy(file => Path.GetFileName(file), StringComparer.Ordinal)
            .FirstOrDefault();

    // The one of the files that has exactly this name and the id, or null. A name from a request is only
    // compared here and never becomes part of a path; File.Exists would also ignore case on some file systems.
    private static string? FindNamedThemeFile(string[] themeFiles, string themeId, string fileName) =>
        themeId.Length == 0
            ? null
            : themeFiles.FirstOrDefault(file => Path.GetFileName(file) == fileName && ThemeIdOf(file) == themeId);

    // A page can only apply a TOML theme. A read removes every other character from the id it is asked
    // for, so an id that holds one names no theme. A theme that cannot be checked counts as there, so a
    // refused folder never resets the people who chose it.
    internal static bool ThemeExists(string themesPath, string themeId)
    {
        if (_systemThemes.Contains(themeId)) return true;
        if (themeId != CleanThemeId(themeId)) return false;
        try
        {
            return FindThemeFile(ThemeFiles(themesPath, ".toml"), themeId) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Returns an error result when a theme ID belongs to a system theme, or null when it is free.
    /// System themes are supplied by the frontend and resolved before it asks the server, so a
    /// custom file claiming one of their IDs would be stored but never applied.
    /// </summary>
    private BadRequestObjectResult? RejectSystemThemeId(string themeId)
    {
        if (!_systemThemes.Contains(themeId))
        {
            return null;
        }

        _logger.LogWarning($"Rejected theme upload claiming system theme ID: {themeId}");

        return BadRequest(ApiResponse.Error(
            "Cannot use a system theme ID",
            $"'{themeId}' is a built-in theme. Rename the theme so it produces a different ID."));
    }

    private ConflictObjectResult NameTaken() => Conflict(new ErrorResponse
    {
        Error = "A theme with this name exists already",
        StageKey = "errors.themes.nameTaken"
    });

    private ObjectResult ThemeReadDenied(UnauthorizedAccessException ex)
    {
        _logger.LogError(ex, "Permission denied when reading the theme files");
        return StatusCode(500, new ErrorResponse
        {
            Error = "Permission denied - cannot read the theme files",
            StageKey = "errors.themes.readPermission"
        });
    }

    // The name as it is written in the file, or null when it cannot be read. The page parses TOML;
    // here only the name line is needed.
    private static string? ReadThemeName(string extension, string content)
    {
        if (extension == ".toml")
        {
            Match line = Regex.Match(
                content,
                @"^[ \t]*name[ \t]*=[ \t]*(?:""(?<basic>(?:[^""\\\r\n]|\\.)*)""|'(?<literal>[^'\r\n]*)')[ \t]*(?:#[^\r\n]*)?\r?$",
                RegexOptions.Multiline);
            if (!line.Success) return null;
            if (line.Groups["literal"].Success) return line.Groups["literal"].Value;
            try
            {
                return JsonSerializer.Deserialize<string>($"\"{line.Groups["basic"].Value}\"");
            }
            catch (JsonException)
            {
                return null;
            }
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("name", out JsonElement name)
                && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Picks the id a new theme is stored under, or null when a stored theme has its name. Different
    /// names can turn into one id, so a taken id gets a number unless <paramref name="keepId"/> is set.
    /// The same text stored before under an id as its file name is a repeat after a lost answer and keeps its
    /// file; a file with any other name was copied into the folder and is another theme. A TOML theme is
    /// compared with TOML themes only, because the page lists no JSON theme; a JSON theme also with
    /// TOML ones, because a read serves the TOML file first. Call it under the theme files lock.
    /// </summary>
    private async Task<string?> PickNewThemeIdAsync(string themeId, string extension, string content, bool keepId)
    {
        string[] storedFiles = extension == ".json"
            ? ThemeFiles(_themesPath, ".toml", ".json")
            : ThemeFiles(_themesPath, extension);
        string? name = ReadThemeName(extension, content);
        bool nameTaken = false;

        foreach (string file in storedFiles)
        {
            string storedId = ThemeIdOf(file);
            string? storedName = null;
            try
            {
                string stored = await System.IO.File.ReadAllTextAsync(file);
                if (Path.GetFileName(file) == storedId + extension && stored == content) return storedId;
                storedName = ReadThemeName(ExtensionOf(file), stored);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to read theme file {File}", file);
            }

            // A file whose name cannot be read may be one edited by hand, so its id stays taken;
            // the same holds when the uploaded file's own name cannot be read.
            bool taken = storedName is null || name is null || keepId ? storedId == themeId : storedName == name;
            if (taken) nameTaken = true;
        }

        if (nameTaken) return null;

        string freeId = themeId;
        for (int counter = 1; IdIsTaken(storedFiles, freeId, extension); counter++)
        {
            string suffix = $"-{counter}";
            freeId = string.Concat(themeId.AsSpan(0, Math.Min(themeId.Length, MaxThemeIdLength - suffix.Length)), suffix);
        }

        return freeId;
    }

    // Also asks for the file itself: on a file system that ignores case, a name that differs only in case is
    // the same file, and a new theme never replaces one.
    private bool IdIsTaken(string[] storedFiles, string themeId, string extension) =>
        FindThemeFile(storedFiles, themeId) is not null
        || System.IO.File.Exists(Path.Combine(_themesPath, themeId + extension));

    private NotFoundObjectResult ThemeNotFound(string id)
    {
        // Neither file existed - this is an error. The themes directory may not
        // exist at all if no custom theme has ever been uploaded.
        string?[] availableFiles = FilePresence.IsThere(_themesPath)
            ? Directory.GetFiles(_themesPath).Select(Path.GetFileName).ToArray()
            : Array.Empty<string?>();

        _logger.LogWarning($"Theme not found: {id}. Available files: {string.Join(", ", availableFiles)}");

        return NotFound(new ThemeNotFoundResponse
        {
            Error = $"Theme '{id}' not found on server",
            Details = $"No files matching '{id}.toml' or '{id}.json' were found",
            StageKey = "errors.themes.notFound",
            Context = new Dictionary<string, object?> { ["id"] = id },
            AvailableThemes = availableFiles.Select(f => Path.GetFileNameWithoutExtension(f) ?? "").Where(s => !string.IsNullOrEmpty(s)).Distinct().ToArray()
        });
    }

    /// <summary>
    /// Moves everyone whose theme is gone to the built-in default: the stored choices and the default of
    /// guests. When the choices cannot be stored, the guests' default is stored again as it was and nothing is
    /// announced. A page can only apply a TOML theme, so an id counts as gone once no TOML file has it. The ids
    /// in <paramref name="goneThemeIds"/> are gone although another file has them now: the file people chose was
    /// deleted. A built-in theme is never gone, whichever file had its id. Call it under the theme files lock,
    /// so no new theme takes one of the ids meanwhile.
    /// </summary>
    private void ResetDeletedThemeChoices(IEnumerable<string> themeIds, IEnumerable<string> goneThemeIds)
    {
        List<string> gone = themeIds
            .Where(id => !ThemeExists(_themesPath, id))
            .Concat(goneThemeIds.Except(_systemThemes))
            .Distinct()
            .ToList();
        if (gone.Count == 0)
        {
            return;
        }

        // Held until both stores are done, so the old default never goes back over a newer one
        _defaultGuestThemeWriteLock.Wait();
        try
        {
            string? guestThemeId = _stateRepository.GetDefaultGuestTheme();
            bool guestsMove = guestThemeId is not null && gone.Contains(guestThemeId);
            if (guestsMove)
            {
                StoreDefaultGuestTheme(AppState.DefaultThemeId);
            }

            UserPreferencesController.PreferencesWriteLock.Wait();
            try
            {
                Dictionary<Guid, UserPreferencesService.UserPreferencesDto> moved;
                try
                {
                    moved = _preferencesService.ReplaceSelectedThemes(gone, AppState.DefaultThemeId);
                }
                catch (Exception) when (guestsMove)
                {
                    StoreDefaultGuestTheme(guestThemeId!);
                    throw;
                }

                foreach (SessionAudience audience in _sessionService.GetAudiences(moved.Keys))
                {
                    Guid sessionId = audience.SessionId;
                    UserPreferencesService.UserPreferencesDto preferences = moved[sessionId];
                    UserPreferencesController.RedactForBroadcast(preferences);
                    PushOrder.Send(() => _notifications.NotifySessionAsync(
                        SignalREvents.UserPreferencesUpdated, new { sessionId, preferences }, audience));
                }
            }
            finally
            {
                UserPreferencesController.PreferencesWriteLock.Release();
            }

            if (guestsMove)
            {
                SendDefaultGuestTheme(AppState.DefaultThemeId);
            }
        }
        finally
        {
            _defaultGuestThemeWriteLock.Release();
        }
    }

    // Takes a theme file out of the folder until FinishDelete deletes it or brings it back. Call it under the
    // theme files lock.
    private void MoveAside(string fileName)
    {
        Directory.CreateDirectory(DeletedThemesPath);
        // Overwrites a file of this name that a stop left there
        System.IO.File.Move(Path.Combine(_themesPath, fileName), Path.Combine(DeletedThemesPath, fileName), overwrite: true);
    }

    /// <summary>
    /// Moves everyone off the deleted themes and then deletes the files that <see cref="MoveAside"/> took out of
    /// the folder. When the choices cannot be stored, every file is moved back, so a delete happens whole or not
    /// at all. Call it under the theme files lock, also with no file: an earlier delete may have ended before the
    /// choices were stored. <paramref name="goneThemeIds"/> are the ids whose served file was moved.
    /// </summary>
    /// <returns>The answer when the choices could not be stored, or null when the delete is done.</returns>
    private ObjectResult? FinishDelete(
        List<string> movedFiles, IEnumerable<string> themeIds, IEnumerable<string> goneThemeIds)
    {
        try
        {
            ResetDeletedThemeChoices(themeIds, goneThemeIds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The choices of the deleted themes could not be stored, so the files are moved back");
            bool moveBackFailed = false;
            foreach (string fileName in movedFiles)
            {
                try
                {
                    System.IO.File.Move(Path.Combine(DeletedThemesPath, fileName), Path.Combine(_themesPath, fileName));
                }
                catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
                {
                    // The other files still go back
                    moveBackFailed = true;
                    _logger.LogError(moveEx, "Failed to move the theme file {File} back", fileName);
                }
            }

            if (moveBackFailed)
            {
                PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ThemesChanged));
            }

            return StatusCode(500, new ErrorResponse
            {
                Error = "Failed to delete theme",
                StageKey = "errors.themes.deleteFailed"
            });
        }

        if (movedFiles.Count > 0)
        {
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ThemesChanged));
        }

        try
        {
            if (FilePresence.IsThere(DeletedThemesPath))
            {
                Directory.Delete(DeletedThemesPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The themes are gone from every list, and the next delete empties the folder again
            _logger.LogWarning(ex, "Failed to delete the folder of the deleted themes: {Folder}", DeletedThemesPath);
        }

        return null;
    }

    // Call it under the default guest theme lock.
    private void StoreDefaultGuestTheme(string themeId)
    {
        _stateRepository.SetDefaultGuestTheme(themeId);
        _logger.LogInformation($"Updated default guest theme to: {themeId}");
    }

    // Broadcast theme change to all connected clients
    // Only guest users with selectedTheme=null will apply this change
    // Call it under the default guest theme lock.
    private void SendDefaultGuestTheme(string themeId) =>
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.DefaultGuestThemeChanged, new
        {
            newThemeId = themeId
        }));

    /// <summary>
    /// Lists custom uploaded themes.
    /// </summary>
    /// <remarks>
    /// Built-in themes are handled entirely by the frontend. Returns an empty list without creating
    /// the themes directory when none has ever been uploaded, since this fires on nearly every page load.
    /// An ID is the file name without the characters an ID cannot hold. When several files of one format have
    /// the same ID, only the one a read serves is listed; the log names the others.
    /// </remarks>
    [HttpGet]
    [AllowAnonymous]
    [ProducesResponseType(typeof(List<ThemeInfo>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<ThemeInfo>>> GetThemesAsync(CancellationToken cancellationToken = default)
    {
        var themes = new List<ThemeInfo>();

        string[] jsonFiles;
        string[] tomlFiles;
        try
        {
            // Both are empty when no custom theme has ever been uploaded. The directory is not created
            // just because the frontend asked for it (this endpoint fires on nearly every page load).
            jsonFiles = ThemeFiles(_themesPath, ".json");
            tomlFiles = ThemeFiles(_themesPath, ".toml");
        }
        catch (UnauthorizedAccessException ex)
        {
            return ThemeReadDenied(ex);
        }

        foreach (string file in jsonFiles.Concat(tomlFiles))
        {
            try
            {
                string themeId = ThemeIdOf(file);
                string? served = FindThemeFile(ExtensionOf(file) == ".toml" ? tomlFiles : jsonFiles, themeId);
                if (served != file)
                {
                    if (served is null)
                    {
                        _logger.LogWarning("The theme file {File} is not listed: its name holds no character an ID can have", file);
                    }
                    else
                    {
                        _logger.LogWarning("The theme file {File} is not listed: {ServedFile} has the same ID", file, served);
                    }

                    continue;
                }

                // A file claiming a system theme ID can never be applied, because the frontend
                // resolves system themes before it asks the server for one. Listing it would
                // replace the working built-in with an entry that does nothing. Uploads are
                // rejected now; this covers files written before that check existed. The file is
                // left on disk - deleting it is the operator's call, via delete or cleanup.
                if (_systemThemes.Contains(themeId))
                {
                    _logger.LogDebug($"Skipping theme file that claims a system theme ID: {file}");
                    continue;
                }

                string name, description, author, version;

                if (ExtensionOf(file) == ".toml")
                {
                    // For TOML files, we'll let the frontend parse them
                    // Just get basic metadata
                    name = themeId;
                    description = "TOML Theme";
                    author = "Custom";
                    version = "1.0.0";
                }
                else
                {
                    // Parse JSON file
                    string content = await System.IO.File.ReadAllTextAsync(file, cancellationToken);
                    using var doc = JsonDocument.Parse(content);
                    var root = doc.RootElement;

                    name = root.TryGetProperty("name", out var n) ? n.GetString() ?? themeId : themeId;
                    description = root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                    author = root.TryGetProperty("author", out var a) ? a.GetString() ?? "Unknown" : "Unknown";
                    version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "1.0.0" : "1.0.0";
                }

                themes.Add(new ThemeInfo
                {
                    Id = themeId,
                    Name = name,
                    Description = description,
                    Author = author,
                    Version = version,
                    Format = ExtensionOf(file) == ".toml" ? "toml" : "json",
                    FileName = Path.GetFileName(file)
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, $"Failed to parse theme file: {file}");
            }
        }

        return Ok(themes);
    }

    /// <summary>
    /// Gets one theme's raw file contents.
    /// </summary>
    /// <remarks>
    /// Returns TOML as <c>application/toml</c> text, or JSON as-is. No ProducesResponseType is
    /// declared here because the body shape is the arbitrary theme file itself, not a fixed schema.
    /// </remarks>
    [HttpGet("{id}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetThemeAsync(string id, CancellationToken cancellationToken = default)
    {
        // Sanitize ID to prevent path traversal
        id = CleanThemeId(id);

        try
        {
            string? file = FindThemeFile(ThemeFiles(_themesPath, ".toml", ".json"), id);
            if (file is null)
            {
                _logger.LogWarning($"Theme not found: {id}");
                return NotFound(ApiResponse.Error("Theme not found"));
            }

            string content = await System.IO.File.ReadAllTextAsync(file, cancellationToken);
            Response.Headers[ThemeVersionHeader] = StoredVersion.Of(content);
            if (ExtensionOf(file) == ".toml")
            {
                // Return TOML content directly with proper content type
                return Content(content, "application/toml");
            }

            var jsonTheme = JsonSerializer.Deserialize<JsonElement>(content);

            return Ok(jsonTheme);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ThemeReadDenied(ex);
        }
    }

    /// <summary>
    /// Uploads a custom TOML or JSON theme (max 1MB).
    /// </summary>
    /// <remarks>
    /// Rejects filenames claiming a system theme ID, since the frontend resolves system themes
    /// before asking the server and a same-ID file would be stored but never applied.
    /// With <c>expectedVersion</c> (the <c>X-Theme-Version</c> of a read) the upload edits a stored TOML theme;
    /// <c>fileName</c>, as listed, then names its file. Without <c>expectedVersion</c> the <c>fileName</c> field
    /// is ignored.
    /// </remarks>
    [HttpPost("upload")]
    [Authorize(Policy = "AccountHolder")]
    // The 1 MB a theme file may have, and 64 KB for the form around it
    [RequestSizeLimit(1_114_112)]
    [ReadFormFirst]
    [ProducesResponseType(typeof(ThemeUploadResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ThemeUploadResponse>> UploadThemeAsync(
        IFormFile file,
        [FromForm] string? expectedVersion = null,
        [FromForm] bool createOnly = false,
        [FromForm] bool keepId = false,
        [FromForm] string? fileName = null)
    {
        if (file == null || file.Length == 0)
        {
            return BadRequest(ApiResponse.Error("No file provided"));
        }

        var isToml = file.FileName.EndsWith(".toml", StringComparison.OrdinalIgnoreCase);
        var isJson = file.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

        if (!isToml && !isJson)
        {
            return BadRequest(ApiResponse.Error("Only TOML and JSON theme files are allowed"));
        }

        if (file.Length > 1024 * 1024) // 1MB max
        {
            return BadRequest(ApiResponse.Error("Theme file too large (max 1MB)"));
        }

        try
        {
            string themeId;
            string filePath;

            using var stream = file.OpenReadStream();
            using var reader = new StreamReader(stream);
            var content = await reader.ReadToEndAsync();

            await _themeFilesWriteLock.WaitAsync();
            try
            {
                if (isToml)
                {
                    // Generate safe filename from the original filename
                    var baseName = Path.GetFileNameWithoutExtension(file.FileName);
                    themeId = Regex.Replace(baseName, @"[^a-zA-Z0-9-_]", "-");

                    string[] tomlFiles = ThemeFiles(_themesPath, ".toml");
                    // An edit can name its file, whose name can differ from the id
                    string? editedName = expectedVersion is not null && !createOnly ? fileName : null;

                    // A file copied into the folder can have capital letters or a longer name and is listed
                    // under it, so an upload of that name replaces that file, and an edit keeps the id.
                    if (editedName is null && FindNamedThemeFile(tomlFiles, themeId, $"{themeId}.toml") is null)
                    {
                        themeId = themeId.ToLower();
                        themeId = themeId.Substring(0, Math.Min(themeId.Length, MaxThemeIdLength));
                    }

                    var systemIdError = RejectSystemThemeId(themeId);
                    if (systemIdError != null) return systemIdError;

                    if (createOnly)
                    {
                        string? newId = await PickNewThemeIdAsync(themeId, ".toml", content, keepId);
                        if (newId is null) return NameTaken();
                        themeId = newId;
                    }

                    filePath = Path.Combine(_themesPath, $"{themeId}.toml");

                    if (editedName is not null)
                    {
                        string? edited = FindNamedThemeFile(tomlFiles, themeId, editedName);
                        if (edited is null) return ThemeNotFound(themeId);
                        filePath = edited;
                    }
                    else if (expectedVersion is null && !createOnly
                        && (FindThemeFile(tomlFiles, themeId) is string stands
                            ? stands != filePath
                            : System.IO.File.Exists(filePath)))
                    {
                        // Another file has this id, or on a case-insensitive file system differs only in case
                        return NameTaken();
                    }

                    if (expectedVersion is not null)
                    {
                        if (!FilePresence.IsThere(filePath))
                        {
                            return ThemeNotFound(themeId);
                        }

                        string stored = await System.IO.File.ReadAllTextAsync(filePath);
                        string storedVersion = StoredVersion.Of(stored);
                        if (storedVersion != expectedVersion)
                        {
                            return Conflict(new ChangedElsewhereResponse<ThemeFile>
                            {
                                Current = new ThemeFile
                                {
                                    Version = storedVersion,
                                    Content = stored
                                }
                            });
                        }
                    }

                    // Ensure the themes directory exists immediately before writing (idempotent).
                    if (!FilePresence.IsThere(_themesPath))
                    {
                        Directory.CreateDirectory(_themesPath);
                        _logger.LogInformation($"Created themes directory: {_themesPath}");
                    }

                    _logger.LogInformation($"Saving theme to: {filePath} (will overwrite if exists)");
                    await AtomicFile.ReplaceFileAsync(filePath, content);
                }
                else
                {
                    // Parse JSON and validate
                    using var doc = JsonDocument.Parse(content);
                    var root = doc.RootElement;

                    // Validate required fields
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        return BadRequest(ApiResponse.Error("Theme must be a JSON object"));
                    }

                    if (!root.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String)
                    {
                        return BadRequest(ApiResponse.Error("Theme must have a 'name' property"));
                    }

                    if (!root.TryGetProperty("colors", out var colors) || colors.ValueKind != JsonValueKind.Object)
                    {
                        return BadRequest(ApiResponse.Error("Theme must have a 'colors' object"));
                    }

                    // Generate safe filename
                    themeId = Regex.Replace(name.GetString()!, @"[^a-zA-Z0-9-_]", "-").ToLower();
                    themeId = themeId.Substring(0, Math.Min(themeId.Length, MaxThemeIdLength));

                    var systemIdError = RejectSystemThemeId(themeId);
                    if (systemIdError != null) return systemIdError;

                    if (createOnly)
                    {
                        string? newId = await PickNewThemeIdAsync(themeId, ".json", content, keepId);
                        if (newId is null) return NameTaken();
                        themeId = newId;
                    }
                    else
                    {
                        // Ensure unique ID, also beside the TOML themes: a read serves those first
                        string[] storedFiles = ThemeFiles(_themesPath, ".toml", ".json");
                        var counter = 0;
                        var baseId = themeId;
                        while (IdIsTaken(storedFiles, themeId, ".json"))
                        {
                            counter++;
                            themeId = $"{baseId}-{counter}";
                        }
                    }

                    filePath = Path.Combine(_themesPath, $"{themeId}.json");

                    // Ensure the themes directory exists immediately before writing (idempotent).
                    if (!FilePresence.IsThere(_themesPath))
                    {
                        Directory.CreateDirectory(_themesPath);
                        _logger.LogInformation($"Created themes directory: {_themesPath}");
                    }

                    await AtomicFile.ReplaceFileAsync(filePath, content);
                }

                PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ThemesChanged));
            }
            finally
            {
                _themeFilesWriteLock.Release();
            }

            _logger.LogInformation($"Theme uploaded: {themeId} by {HttpContext.Connection.RemoteIpAddress}");

            return Ok(new ThemeUploadResponse
            {
                Success = true,
                ThemeId = themeId,
                Message = "Theme uploaded successfully",
                Version = StoredVersion.Of(content)
            });
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in theme upload");
            return BadRequest(ApiResponse.Error("Invalid JSON format"));
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, "Permission denied when saving a theme file");
            return StatusCode(500, new ErrorResponse
            {
                Error = "Permission denied - cannot save the theme file",
                StageKey = "errors.themes.savePermission"
            });
        }
    }

    /// <summary>
    /// Deletes one custom theme's file.
    /// </summary>
    /// <remarks>
    /// A TOML and a JSON theme can have the same ID. The optional <c>format</c> (<c>toml</c> or
    /// <c>json</c>) names the one to delete; without it the TOML theme goes first, the one a read serves.
    /// Several files can also have the same ID, so <c>fileName</c>, as listed, names the file; without it only
    /// the file whose own name is the ID is deleted. With <c>expectedVersion</c> (the <c>X-Theme-Version</c> of a
    /// read) a theme that was changed since is not deleted and the answer is 409.
    /// Whoever used a deleted theme gets the built-in default. System theme IDs are rejected unless a
    /// custom file happens to claim one, in which case that file is removed like any other.
    /// </remarks>
    [HttpDelete("{id}")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(ThemeDeleteResponse), StatusCodes.Status200OK)]
    public ActionResult<ThemeDeleteResponse> DeleteTheme(
        string id,
        [FromQuery] string? format = null,
        [FromQuery] string? fileName = null,
        [FromQuery] string? expectedVersion = null)
    {
        // Log the incoming request
        _logger.LogInformation($"Delete theme request received for ID: '{id}' from {HttpContext.Connection.RemoteIpAddress}");

        // Sanitize ID
        var originalId = id;
        id = CleanThemeId(id);

        if (originalId != id)
        {
            _logger.LogWarning($"Theme ID was sanitized from '{originalId}' to '{id}'");
        }

        _themeFilesWriteLock.Wait();
        try
        {
            // One request deletes one file, so a repeat after a lost answer cannot reach another theme of
            // the ID: a request names its file, and one that does not means the exact name alone
            string[] themeFiles = ThemeFiles(_themesPath, ".toml", ".json");
            string[] names = fileName is null ? [$"{id}.toml", $"{id}.json"] : [fileName];
            string? file = names
                .Where(name => format is null || ExtensionOf(name) == $".{format}")
                .Select(name => FindNamedThemeFile(themeFiles, id, name))
                .FirstOrDefault(found => found is not null);

            // Prevent deletion of system themes. They are supplied by the frontend and have no file
            // here, so there is nothing to remove. A file carrying a system theme ID is a custom file
            // and removing it cannot take the built-in with it, so that case falls through to the
            // delete below - it is how an operator clears a file left by an older upload.
            if (_systemThemes.Contains(id) && file is null)
            {
                _logger.LogWarning($"Attempted to delete system theme: {id}");
                return BadRequest(ApiResponse.Error(
                    "Cannot delete system theme",
                    $"'{id}' is a protected system theme and cannot be deleted"));
            }

            var filesDeleted = new List<string>();
            var errors = new List<string>();
            string[] goneThemeIds = [];

            if (file is not null)
            {
                string deletedFile = Path.GetFileName(file);
                try
                {
                    if (expectedVersion is not null
                        && StoredVersion.Of(System.IO.File.ReadAllText(file)) != expectedVersion)
                    {
                        return Conflict(new ErrorResponse
                        {
                            Error = "This theme was changed in the meantime, so it was not deleted",
                            StageKey = "errors.themes.changedMeanwhile"
                        });
                    }

                    MoveAside(deletedFile);
                    filesDeleted.Add(deletedFile);
                    if (file == FindThemeFile(themeFiles, id)) goneThemeIds = [id];
                }
                catch (Exception ex) when (ex is not UnauthorizedAccessException)
                {
                    errors.Add($"Failed to delete {deletedFile}: {ex.Message}");
                    _logger.LogError(ex, $"Failed to delete theme file: {file}");
                }
            }

            // Also for a theme that is gone already: an earlier delete may have ended before this step
            ObjectResult? notStored = FinishDelete(filesDeleted, [id], goneThemeIds);
            if (notStored is not null) return notStored;

            // Check results
            if (filesDeleted.Count == 0 && errors.Count == 0)
            {
                return ThemeNotFound(id);
            }

            if (errors.Count > 0 && filesDeleted.Count == 0)
            {
                // Files existed but couldn't be deleted
                return StatusCode(500, new ErrorResponse
                {
                    Error = "Failed to delete theme",
                    Details = string.Join("; ", errors),
                    StageKey = "errors.themes.deleteFailed"
                });
            }

            // At least one file was deleted successfully
            _logger.LogInformation($"Theme deletion completed for '{id}'. Deleted: {string.Join(", ", filesDeleted)}. Errors: {string.Join(", ", errors)}");

            return Ok(new ThemeDeleteResponse
            {
                Success = true,
                Message = $"Theme '{id}' deleted successfully",
                FilesDeleted = filesDeleted,
                Errors = errors
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, $"Permission denied when deleting theme {id}");
            return StatusCode(500, new ErrorResponse
            {
                Error = "Permission denied - cannot delete theme file",
                StageKey = "errors.themes.deletePermission"
            });
        }
        finally
        {
            _themeFilesWriteLock.Release();
        }
    }

    /// <summary>
    /// Deletes every custom theme file.
    /// </summary>
    /// <remarks>
    /// Includes one whose name happens to match a system theme ID (system themes have no file of
    /// their own; a custom file claiming that name is treated like any other custom file). This is
    /// a manual admin operation with no UI button.
    /// </remarks>
    [HttpPost("cleanup")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(ThemeCleanupResponse), StatusCodes.Status200OK)]
    public ActionResult<ThemeCleanupResponse> CleanupThemes()
    {
        var deletedThemes = new List<string>();
        var errors = new List<string>();

        _logger.LogInformation("Starting theme cleanup operation");

        _themeFilesWriteLock.Wait();
        try
        {
            // Get all theme files. The themes directory may not exist at all if no custom
            // theme has ever been uploaded - treat that as zero files to clean up.
            string[] themeFiles = ThemeFiles(_themesPath, ".toml", ".json");

            _logger.LogInformation($"Found {themeFiles.Length} theme files to process");

            foreach (var file in themeFiles)
            {
                // Every file here is a custom theme, including one whose name matches a system theme
                // ID - system themes come from the frontend and never have a file - so cleanup removes
                // it like any other. That is the operator's route to clearing a stale file, since it
                // no longer appears in the theme list.
                string fileName = Path.GetFileName(file);

                try
                {
                    MoveAside(fileName);
                    deletedThemes.Add(fileName);
                }
                catch (Exception ex)
                {
                    errors.Add($"Failed to delete {fileName}: {ex.Message}");
                    _logger.LogError(ex, $"Failed to delete theme file: {file}");
                }
            }

            ObjectResult? notStored = FinishDelete(
                deletedThemes,
                themeFiles.Select(ThemeIdOf),
                themeFiles
                    .Where(file => deletedThemes.Contains(Path.GetFileName(file)) && FindThemeFile(themeFiles, ThemeIdOf(file)) == file)
                    .Select(ThemeIdOf));
            if (notStored is not null) return notStored;

            _logger.LogInformation($"Cleanup complete. Deleted {deletedThemes.Count} themes ({string.Join(", ", deletedThemes)}), {errors.Count} errors");

            return Ok(new ThemeCleanupResponse
            {
                Success = true,
                Message = $"Cleanup complete. Deleted {deletedThemes.Count} theme(s)",
                Errors = errors
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            return ThemeReadDenied(ex);
        }
        finally
        {
            _themeFilesWriteLock.Release();
        }
    }

    // Default Guest Theme Endpoints

    /// <summary>
    /// Gets the theme new guest sessions start with by default.
    /// </summary>
    [HttpGet("preferences/guest")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ThemePreferenceResponse), StatusCodes.Status200OK)]
    public ActionResult<ThemePreferenceResponse> GetDefaultGuestTheme()
    {
        string themeId = _stateRepository.GetDefaultGuestTheme() ?? AppState.DefaultThemeId;
        _logger.LogInformation($"Retrieved default guest theme: {themeId}");

        return Ok(new ThemePreferenceResponse
        {
            ThemeId = themeId
        });
    }

    /// <summary>
    /// Sets the theme new guest sessions start with by default.
    /// </summary>
    /// <remarks>
    /// Broadcasts the change so guests with no explicit theme selection of their own pick it up live.
    /// </remarks>
    [HttpPut("preferences/guest")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(ThemePreferenceResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ThemePreferenceResponse>> SetDefaultGuestThemeAsync([FromBody] ThemePreferenceRequest request)
    {
        string? themeId;
        await _defaultGuestThemeWriteLock.WaitAsync();
        try
        {
            // Checked under the lock: a delete that lands after the check resets the default stored here
            (themeId, ActionResult? error) = SanitizeThemeId(request);
            if (error != null) return error;

            StoreDefaultGuestTheme(themeId!);
            SendDefaultGuestTheme(themeId!);
        }
        finally
        {
            _defaultGuestThemeWriteLock.Release();
        }

        return Ok(new ThemePreferenceResponse
        {
            Success = true,
            ThemeId = themeId!,
            Message = "Default guest theme saved successfully"
        });
    }
}
