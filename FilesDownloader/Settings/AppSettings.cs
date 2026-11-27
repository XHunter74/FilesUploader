using System.ComponentModel.DataAnnotations;

namespace xhunter74.FilesDownloader.Settings;

public class AppSettings : IValidatableObject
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

    /// <summary>
    /// Protection against mass deletion: if more than this percentage of local files (within the prefix scope)
    /// would be removed in one sync, nothing is removed and an error is logged. Null disables the check.
    /// </summary>
    [Range(0, 100, ErrorMessage = "MaxDeletePercent must be a value from 0 to 100.")]
    public int? MaxDeletePercent { get; set; }

    /// <summary>
    /// Folder where files missing in the container are moved instead of being deleted.
    /// When empty, such files are deleted permanently. Must not overlap with <see cref="TargetFolder"/>.
    /// </summary>
    public string? TrashFolder { get; set; }

    /// <summary>
    /// How many days files are kept in <see cref="TrashFolder"/> before being deleted permanently.
    /// </summary>
    [Range(1, 3650, ErrorMessage = "TrashRetentionDays must be a value from 1 to 3650.")]
    public int TrashRetentionDays { get; set; } = 30;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(TrashFolder) || string.IsNullOrWhiteSpace(TargetFolder))
            yield break;

        var target = WithSeparator(Path.GetFullPath(TargetFolder));
        var trash = WithSeparator(Path.GetFullPath(TrashFolder));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (target.StartsWith(trash, comparison) || trash.StartsWith(target, comparison))
        {
            yield return new ValidationResult(
                "TrashFolder must not be the same as, inside of, or contain TargetFolder.",
                [nameof(TrashFolder), nameof(TargetFolder)]);
        }
    }

    private static string WithSeparator(string path) =>
        Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
}
