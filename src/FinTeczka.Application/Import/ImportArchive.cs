using System.IO.Compression;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Import;

/// <summary>
/// Rozpakowuje archiwa ZIP przekazane do importu (np. paczka XTB z podkatalogami numerów kont i plikami XLSX w środku),
/// pomijając katalogi i pliki systemowe, z twardymi limitami liczby i rozmiaru rozpakowanych danych.
/// </summary>
public static class ImportArchive
{
    public const int MaxArchiveFiles = 200;
    public const int MaxTotalEntries = 2000;
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const long MaxTotalBytes = 100L * 1024 * 1024;

    public static bool IsZip(string fileName) =>
        Path.GetExtension(fileName).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Zwraca listę plików gotowych do parsowania: zwykłe pliki bez zmian, a z plików <c>.zip</c> wydobywa zawartość
    /// (także z podkatalogów). Gdy podano <paramref name="allowedExtensions"/>, z archiwum trafiają tylko pliki o tych rozszerzeniach.
    /// </summary>
    public static IReadOnlyList<ImportFile> Expand(IReadOnlyList<ImportFile> files, IReadOnlyCollection<string>? allowedExtensions = null)
    {
        if (!files.Any(f => IsZip(f.FileName)))
        {
            return files;
        }

        var allowed = allowedExtensions is { Count: > 0 }
            ? new HashSet<string>(allowedExtensions, StringComparer.OrdinalIgnoreCase)
            : null;
        var expanded = new List<ImportFile>();
        long totalBytes = 0;

        foreach (var file in files)
        {
            if (!IsZip(file.FileName))
            {
                totalBytes += file.Content.Length;
                if (totalBytes > MaxTotalBytes)
                {
                    throw new DomainException($"Łączny rozmiar plików przekracza limit {MaxTotalBytes / (1024 * 1024)} MB.");
                }

                expanded.Add(file);
                continue;
            }

            ExpandZip(file, allowed, expanded, ref totalBytes);
        }

        return expanded;
    }

    private static void ExpandZip(ImportFile zipFile, HashSet<string>? allowed, List<ImportFile> output, ref long totalBytes)
    {
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(new MemoryStream(zipFile.Content, writable: false), ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new DomainException($"{zipFile.FileName}: uszkodzone archiwum ZIP ({ex.Message}).", ex);
        }

        using (archive)
        {
            if (archive.Entries.Count > MaxTotalEntries)
            {
                throw new DomainException($"Archiwum {zipFile.FileName} zawiera zbyt wiele wpisów ({archive.Entries.Count}, limit {MaxTotalEntries}).");
            }

            var foundAnyFile = false;
            var addedFromZip = 0;
            foreach (var entry in archive.Entries.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
            {
                var safePath = SanitizePath(entry.FullName);
                if (safePath is null || IsSystemJunk(safePath))
                {
                    continue;
                }

                foundAnyFile = true;
                if (IsZip(safePath))
                {
                    continue; // zagnieżdżonych archiwów ZIP nie rozpakowujemy
                }

                if (allowed is not null && !allowed.Contains(Path.GetExtension(safePath)))
                {
                    continue;
                }

                if (output.Count >= MaxArchiveFiles)
                {
                    throw new DomainException($"Archiwum {zipFile.FileName} zawiera więcej niż {MaxArchiveFiles} plików - podziel je na mniejsze paczki.");
                }

                var bytes = ReadBounded(entry, zipFile.FileName, safePath, ref totalBytes);
                output.Add(new ImportFile(safePath, bytes));
                addedFromZip++;
            }

            if (addedFromZip == 0)
            {
                if (foundAnyFile && allowed is not null)
                {
                    throw new DomainException($"Archiwum {zipFile.FileName} nie zawiera plików o obsługiwanych rozszerzeniach ({string.Join(", ", allowed.Order())}).");
                }

                throw new DomainException($"Archiwum {zipFile.FileName} nie zawiera plików do importu.");
            }
        }
    }

    private static byte[] ReadBounded(ZipArchiveEntry entry, string zipName, string entryPath, ref long totalBytes)
    {
        try
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            var buffer = new byte[64 * 1024];
            long entryBytes = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryBytes += read;
                if (entryBytes > MaxFileBytes)
                {
                    throw new DomainException($"Plik {entryPath} w archiwum {zipName} przekracza limit {MaxFileBytes / (1024 * 1024)} MB po rozpakowaniu.");
                }

                totalBytes += read;
                if (totalBytes > MaxTotalBytes)
                {
                    throw new DomainException($"Rozpakowane pliki z archiwum {zipName} przekraczają łączny limit {MaxTotalBytes / (1024 * 1024)} MB.");
                }

                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new DomainException($"{zipName}: nie udało się rozpakować pliku {entryPath} (uszkodzone albo zaszyfrowane archiwum ZIP).", ex);
        }
    }

    private static string? SanitizePath(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName) || fullName.EndsWith('/') || fullName.EndsWith('\\'))
        {
            return null;
        }

        var parts = fullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p is not "." and not "..")
            .ToArray();
        return parts.Length == 0 ? null : string.Join('/', parts);
    }

    private static bool IsSystemJunk(string normalizedPath)
    {
        var segments = normalizedPath.Split('/');
        if (segments.Any(s => s.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var file = segments[^1];
        return file.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
               || file.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
               || file.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
               || file.StartsWith("._", StringComparison.Ordinal)
               || file.StartsWith("~$", StringComparison.Ordinal);
    }
}
