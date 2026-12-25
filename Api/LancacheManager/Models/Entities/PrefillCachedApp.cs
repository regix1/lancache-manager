using System.ComponentModel.DataAnnotations;

namespace LancacheManager.Models;

public class PrefillCachedApp
{
    public long Id { get; set; }
    public PrefillPlatform Platform { get; set; }
    [Required]
    public string AppId { get; set; } = string.Empty;
    [MaxLength(200)]
    public string? AppName { get; set; }
    public DateTime CachedAtUtc { get; set; }
    [MaxLength(100)]
    public string? CachedBy { get; set; }
    public long TotalBytes { get; set; }
    [MaxLength(512)]
    public string? CacheRevision { get; set; }
    // When the run that wrote this row started: a run that started earlier never replaces it. Null when the row was
    // written without a run start.
    public DateTime? RunStartedAtUtc { get; set; }
}
