namespace FinTeczka.Domain.Utilities;

/// <summary>
/// Wbudowane średnie roczne ceny prądu do rachunku zwrotu z fotowoltaiki - użytkownik może je zmienić w tabeli cen.
/// TAURON Sprzedaż i TAURON Dystrybucja (bez obszaru gliwickiego - TAURON Sprzedaż GZE ma inne ceny), taryfa G12w dla gospodarstw domowych,
/// ceny z taryf zatwierdzonych przez URE (bez promocji): brutto za 1 kWh, tylko składniki zmienne - energia, składnik zmienny stawki
/// sieciowej, stawka jakościowa, opłaty OZE i kogeneracyjna (opłata mocowa gospodarstw domowych to ryczałt miesięczny), VAT 23%
/// (w 2022 r. 5% przez cały rok). Przy zmianie stawek w trakcie roku - średnia ważona dniami.
/// <list type="bullet">
/// <item>2019 - ceny energii z końca 2018 r. przedłużone ustawą;</item>
/// <item>2023 i I półrocze 2024 - mrożenie w limicie zużycia: ceny strefowe energii z taryfy na 1.01.2022 (0,5470/0,2650 netto
/// z akcyzą) i stawki dystrybucyjne z 2022 r.;</item>
/// <item>od lipca 2024 i w 2025 r. - cena maksymalna 0,500 zł/kWh netto osobno w każdej strefie (gdy taryfa wyższa), bez akcyzy -
/// akcyza 0,005 zł/kWh doliczana na fakturze;</item>
/// <item>2026 - bez mrożenia (stan na 4.11.2026; zmiany w listopadzie i grudniu nieznane).</item>
/// </list>
/// Źródła: taryfy TAURON Sprzedaż w Biuletynie URE (bip.ure.gov.pl) i wyciągi z taryf TAURON Dystrybucja dla grup G za lata 2017-2026.
/// </summary>
public static class ElectricityTariffs
{
    public const string TauronG12WName = "TAURON G12w (taryfa, bez promocji)";

    /// <summary>Szczyt: pon.-pt. 6-13 i 15-22; pozaszczyt: pon.-pt. 13-15 i 22-6 oraz całe soboty, niedziele i święta.</summary>
    public static readonly IReadOnlyDictionary<int, ElectricityPrice> TauronG12W = new Dictionary<int, ElectricityPrice>
    {
        [2017] = new(0.6846m, 0.2534m),
        [2018] = new(0.6829m, 0.2504m),
        [2019] = new(0.6852m, 0.2527m),
        [2020] = new(0.7646m, 0.2922m),
        [2021] = new(0.7729m, 0.2972m),
        [2022] = new(0.8237m, 0.3282m),
        [2023] = new(0.9701m, 0.3896m),
        [2024] = new(1.0236m, 0.5391m),
        [2025] = new(1.0710m, 0.6757m),
        [2026] = new(1.2304m, 0.6306m),
    };
}
