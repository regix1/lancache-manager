using System.Text.Json.Serialization;

namespace LancacheManager.Core.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionStartStep
{
    Preparing,
    DownloadingImage,
    StartingContainer
}

public sealed class SessionStart
{
    public required Guid UserId { get; init; }
    public SessionStartStep Step { get; set; } = SessionStartStep.Preparing;
}
