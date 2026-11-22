using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Core.Services;

public class OperationState
{
    public string Key { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    [JsonPropertyName("Data")]
    public JsonElement? Fields { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public string? Status { get; set; }
    public string? Message { get; set; }
}
