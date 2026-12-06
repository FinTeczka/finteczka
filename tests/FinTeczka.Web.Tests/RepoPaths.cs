namespace FinTeczka.Web.Tests;

/// <summary>Ścieżki w repozytorium dla testów czytających pliki źródłowe (noty licencyjne, mapa świata).</summary>
internal static class RepoPaths
{
    /// <summary>Katalog główny repozytorium (z FinTeczka.slnx) - szukany w górę od katalogu testów.</summary>
    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FinTeczka.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Nie znaleziono katalogu repozytorium.");
    }
}
