using FinTeczka.Application.Abstractions;

namespace FinTeczka.Infrastructure.Backup;

/// <summary>Kopie zabezpieczające (przed przywróceniem) w katalogu na serwerze - pliki zaszyfrowane jak każda kopia.</summary>
public sealed class BackupArchive(string directory) : IBackupArchive
{
    public Stream Create(string fileName, out string savedAs)
    {
        Directory.CreateDirectory(directory);
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var attempt = 1; ; attempt++)
        {
            savedAs = attempt == 1 ? name + extension : $"{name}-{attempt}{extension}";
            try
            {
                return new FileStream(Path.Combine(directory, savedAs), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (attempt < 100 && File.Exists(Path.Combine(directory, savedAs)))
            {
            }
        }
    }

    public IReadOnlyList<BackupArchiveFile> List() =>
        Directory.Exists(directory)
            ? new DirectoryInfo(directory).GetFiles("*" + Application.Services.BackupService.FileExtension)
                .OrderByDescending(f => f.CreationTimeUtc)
                .Select(f => new BackupArchiveFile(f.Name, f.Length, f.CreationTimeUtc))
                .ToList()
            : [];

    /// <summary>Tylko pliki z listy - nazwa z zewnątrz nie może wskazać pliku poza katalogiem kopii.</summary>
    public string? GetPath(string fileName) =>
        List().FirstOrDefault(f => f.FileName == fileName) is { } file ? Path.Combine(directory, file.FileName) : null;

    public void Prune(int keep)
    {
        foreach (var file in List().Skip(keep))
        {
            try
            {
                File.Delete(Path.Combine(directory, file.FileName));
            }
            catch (IOException)
            {
            }
        }
    }
}
