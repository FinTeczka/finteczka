namespace FinTeczka.Domain.Market;

/// <summary>
/// Cel inflacyjny NBP: 2,5% z pasmem odchyleń ±1 punkt procentowy - ciągły cel strategii bezpośredniego celu inflacyjnego od 2004 r.
/// („Założenia polityki pieniężnej” Rady Polityki Pieniężnej, uchwalane co roku). Stała w kodzie, bez pobierania: NBP nie udostępnia celu
/// w API (api.nbp.pl podaje kursy walut i ceny złota), a przez ponad 20 lat się nie zmienił - zmiana celu przez RPP to poprawka tej stałej.
/// Służy jako długoterminowe założenie inflacji w miesiącach bez odczytu GUS (wykup i nowa seria obligacji).
/// </summary>
public static class NbpInflationTarget
{
    /// <summary>Cel inflacyjny NBP w procentach (inflacja r/r).</summary>
    public const decimal Percent = 2.5m;

    /// <summary>Dopuszczalne odchylenie od celu w punktach procentowych (w obie strony).</summary>
    public const decimal TolerancePoints = 1m;
}
