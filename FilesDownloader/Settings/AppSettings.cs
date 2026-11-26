using System.ComponentModel.DataAnnotations;

namespace xhunter74.FilesDownloader.Settings;

public class AppSettings
{
    public const string ConfigSection = "AppSettings";

    [Required(AllowEmptyStrings = false)]
    [Range(1, 60, ErrorMessage = "SyncIntervalMinutes must be a positive integer value from 1 to 60.")]
    public int SyncIntervalMinutes { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string TargetFolder { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Container { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string AzureConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Optional blob name prefix (e.g. "db/"). When set, only blobs starting with it are synchronized,
    /// and only local files matching it are removed during mirroring.
    /// </summary>
    public string? BlobPrefix { get; set; }
}
