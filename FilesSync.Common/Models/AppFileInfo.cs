namespace xhunter74.FilesSync.Common.Models;

public record AppFileInfo
{
    /// <summary>The full blob name including virtual folders (e.g. "db/backup.zip").</summary>
    public string FullName { get; init; }
    public string Name { get; init; }
    public string Folder { get; init; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset LastModified { get; init; }
    public long Size { get; init; }
}
