namespace FinTeczka.Domain.Transactions;

/// <summary>
/// Skutek kupna albo sprzedaży opcji dla pozycji (kody O i C raportów Interactive Brokers, Ep - wygaśnięcie, Ex - wykonanie, A - przydzielenie).
/// Sprzedaż opcji ponad posiadane partie otwiera pozycję krótką (wystawienie), a kupno najpierw zamyka pozycję krótką - chyba że operacja jest
/// zamknięciem: wtedy brak otwarcia w historii to ostrzeżenie i rozliczenie niepełne zamiast nowej pozycji.
/// </summary>
public enum PositionEffect
{
    /// <summary>Nie podano (operacje innych walorów, wpis ręczny bez wyboru).</summary>
    None = 0,
    /// <summary>Otwarcie pozycji: kupno opcji albo jej wystawienie.</summary>
    Open = 1,
    /// <summary>Zamknięcie pozycji sprzedażą albo odkupem.</summary>
    Close = 2,
    /// <summary>Zamknięcie przez wygaśnięcie opcji (cena 0).</summary>
    Expiry = 3,
    /// <summary>Zamknięcie przez wykonanie kupionej opcji - akcje kupione albo sprzedane po cenie wykonania osobną operacją.</summary>
    Exercise = 4,
    /// <summary>Zamknięcie przez przydzielenie wystawionej opcji - akcje kupione albo sprzedane po cenie wykonania osobną operacją.</summary>
    Assignment = 5,
}

public static class PositionEffectExtensions
{
    public static string DisplayName(this PositionEffect effect) => effect switch
    {
        PositionEffect.Open => "otwarcie",
        PositionEffect.Close => "zamknięcie",
        PositionEffect.Expiry => "wygaśnięcie",
        PositionEffect.Exercise => "wykonanie",
        PositionEffect.Assignment => "przydzielenie",
        _ => string.Empty,
    };

    /// <summary>Zamknięcie pozycji (odkup, sprzedaż, wygaśnięcie, wykonanie, przydzielenie).</summary>
    public static bool IsClosing(this PositionEffect effect) => effect >= PositionEffect.Close;
}
