namespace FinTeczka.Infrastructure.Tests.TestSupport;

/// <summary>
/// Próbki PDF do ręcznego sprawdzenia (przeglądarki PDF, porównanie wyglądu przed i po zmianie generatora - etap 7 migracji): zapisywane tylko
/// wtedy, gdy zmienna FINTECZKA_PDF_SAMPLES wskazuje katalog, np. FINTECZKA_PDF_SAMPLES=/tmp/pdf dotnet test --filter Samples.
/// </summary>
internal static class PdfSamples
{
    public static bool Requested => Environment.GetEnvironmentVariable("FINTECZKA_PDF_SAMPLES") is { Length: > 0 };

    public static void Write(string name, byte[] pdf)
    {
        if (Environment.GetEnvironmentVariable("FINTECZKA_PDF_SAMPLES") is not { Length: > 0 } directory)
        {
            return;
        }

        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, name), pdf);
    }
}
