namespace FinTeczka.Web.Services;

/// <summary>Stan jednego okna podpowiedzi instrukcji (<c>ManualHelpHost</c>) w układzie głównym - kliknięcie „?” na dowolnej karcie otwiera to okno.</summary>
public sealed class ManualHelpState
{
    public event Action<string, string?>? Requested;

    public void Open(string href, string? fallbackText = null) => Requested?.Invoke(href, fallbackText);
}
