namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Zmyślone pliki brokerów z katalogu tests/samples (kopiowane obok testów) - próbki do testów i do konta w podglądzie.</summary>
public static class SampleFiles
{
    public static string Path(params string[] parts) => System.IO.Path.Combine([AppContext.BaseDirectory, "samples", .. parts]);
}
