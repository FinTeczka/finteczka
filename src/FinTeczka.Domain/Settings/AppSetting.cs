using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Settings;

/// <summary>Ustawienie aplikacji (klucz-wartość) - globalne; ustawienia użytkowników są w <see cref="UserSetting"/>.</summary>
public class AppSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public static class SettingKeys
{
    public const string QuoteRefreshMinutes = "MarketData.RefreshMinutes";
    public const string QuoteRefreshEnabled = "MarketData.Enabled";
    public const string RegistrationEnabled = "Auth.RegistrationEnabled";
    /// <summary>Konto demonstracyjne (demo / demo) włączone przez administratora - domyślnie wyłączone.</summary>
    public const string DemoEnabled = "Auth.DemoEnabled";
    /// <summary>Licznik wejść na ekran logowania i logowań na konto demo (JSON, bez IP ani danych osobowych - widoczny tylko dla administratora).</summary>
    public const string DemoUsageStats = "Auth.DemoUsageStats";
    /// <summary>Wersja zestawu danych, z którego powstało obecne konto demonstracyjne - inna niż w programie oznacza dane do założenia od nowa.</summary>
    public const string DemoDataVersion = "Auth.DemoDataVersion";
    public const string RiskFreeRate = "Performance.RiskFreeRate";
    public const string LastQuoteRefreshUtc = "MarketData.LastRefreshUtc";
    /// <summary>Stan zewnętrznych źródeł danych i dziennik awarii (JSON, <c>DataSourceHealth</c>; Opis.txt pkt 71) - dane techniczne, wspólne.</summary>
    public const string DataSourceHealth = "Market.SourceHealth";
    /// <summary>Po tylu godzinach bez udanego pobrania ze źródła administratorzy dostają powiadomienie o awarii.</summary>
    public const string DataSourceAlertHours = "Market.SourceAlertHours";
    public const string LastDailyRefreshUtc = "Maintenance.LastDailyRefreshUtc";
    /// <summary>Wydarzenia spółek ze źródła notowań: terminy wyników z prognozami i dywidendy (JSON: walor → wydarzenia; dane publiczne).</summary>
    public const string CorporateCalendar = "Market.CorporateCalendar";
    /// <summary>Składy funduszy i ETF-ów „na wskroś” (JSON: walor → <see cref="Market.FundProfile"/>) - dane publiczne, wspólne dla wszystkich.</summary>
    public const string FundProfiles = "Market.FundProfiles";
    public const string LastCpiRefreshUtc = "Inflation.LastRefreshUtc";
    /// <summary>Chwila zasiania listy domyślnej - później usunięte lub zmienione pozycje nie wracają po restarcie.</summary>
    public const string DefaultWatchlistSeededUtc = "MarketData.DefaultWatchlistSeededUtc";
    /// <summary>Chwila wpisania startowych stawek z umów o unikaniu podwójnego opodatkowania - później obowiązuje tabela administratora.</summary>
    public const string TreatyRatesSeededUtc = "Tax.TreatyRatesSeededUtc";
    /// <summary>Daty sprawdzenia ISIN i kraju emitenta walorów w rejestrze spółek (JSON: identyfikator waloru → data) - ponowna próba po 30 dniach.</summary>
    public const string IsinChecks = "Instruments.IsinChecks";
    /// <summary>Opublikowany jako CSV arkusz Google z formułami GOOGLEFINANCE - zapasowe źródło bieżących cen.</summary>
    public const string BackupQuoteSheetUrl = "MarketData.BackupSheetUrl";
    /// <summary>Własne źródła notowań administratora (JSON: lista <see cref="Market.CustomQuoteSource"/>; Opis.txt pkt 86) - adresy plików z kursami.</summary>
    public const string CustomQuoteSources = "MarketData.CustomSources";
    /// <summary>Stan pobierania własnych źródeł (JSON: źródło → <see cref="Market.CustomQuoteSourceState"/>): terminy, błędy, znaczniki zapytań warunkowych.</summary>
    public const string CustomQuoteSourcesState = "MarketData.CustomSourcesState";
    /// <summary>Liczba instrumentów wycenionych ze źródła zapasowego przy ostatnim odświeżeniu.</summary>
    public const string LastBackupQuoteCount = "MarketData.LastBackupCount";
    /// <summary>Klucz API Eulerpool (kraje i sektory funduszy, których emitent nie jest obsługiwany) - pusty = źródło wyłączone; zaszyfrowany.</summary>
    public const string EulerpoolApiKey = "MarketData.EulerpoolKey";
    /// <summary>Zapytania do Eulerpool w miesiącu kalendarzowym (UTC - wtedy odnawia się limit darmowego klucza): „rrrr-mm;liczba”.</summary>
    public const string EulerpoolUsage = "MarketData.EulerpoolUsage";
    /// <summary>Miesięczny limit zapytań do Eulerpool ustawiony przez administratora (domyślnie 1 000 dla darmowego klucza).</summary>
    public const string EulerpoolMonthlyLimit = "MarketData.EulerpoolMonthlyLimit";
    /// <summary>Klucz API Alpha Vantage (prognozy analityków do ceny docelowej) - pusty = pobieranie wyłączone.</summary>
    public const string AlphaVantageApiKey = "Valuation.AlphaVantageKey";
    /// <summary>Wykorzystanie dziennego limitu Alpha Vantage: „rrrr-mm-dd;liczba”.</summary>
    public const string AlphaVantageUsage = "Valuation.AlphaVantageUsage";
    /// <summary>Do kiedy nie pytać Alpha Vantage o średnią cenę docelową analityków (klucz jej nie dostaje - szkoda dziennego limitu).</summary>
    public const string AlphaVantageAnalystTargetSkipUntilUtc = "Valuation.AlphaVantageAnalystTargetSkipUntilUtc";

    /// <summary>Poczta wychodząca (powiadomienia czerwonej teczki) - hasło zaszyfrowane, klucze poza bazą.</summary>
    public const string SmtpHost = "Mail.SmtpHost";
    public const string SmtpPort = "Mail.SmtpPort";
    public const string SmtpTls = "Mail.SmtpTls";
    public const string SmtpUser = "Mail.SmtpUser";
    public const string SmtpPassword = "Mail.SmtpPassword";
    public const string MailFrom = "Mail.From";
    public const string MailFromName = "Mail.FromName";
    /// <summary>Wiadomości z wersją HTML obok tekstowej ("0" - tylko tekst, gdyby HTML przestał dochodzić); bez wpisu - HTML.</summary>
    public const string MailHtml = "Mail.Html";
    /// <summary>Adres aplikacji z internetu (np. https://finteczka.example.pl) - do linków w mailach.</summary>
    public const string PublicUrl = "App.PublicUrl";
    /// <summary>
    /// Sekret serwera do kluczy użytkowników („pieprz”, docs/szyfrowanie-danych.md, punkt 5.3) - zaszyfrowany kluczami Data Protection z sejfu,
    /// więc sama baza nie wystarcza nawet do zgadywania haseł, którymi zawinięte są klucze danych.
    /// </summary>
    public const string UserKeyPepper = "Security.UserKeyPepper";
    /// <summary>
    /// Klucz serwera do danych, które serwer czyta bez właściciela (adresy e-mail, nazwy użytkowników) - zaszyfrowany kluczami Data Protection z sejfu,
    /// więc sama baza tych danych nie zdradza.
    /// </summary>
    public const string ServerDataKey = "Security.ServerDataKey";

    /// <summary>Ustawienia użytkownika (<see cref="UserSetting"/>): rok i średnie miesięczne wydatki do zasady 3% / 4%.</summary>
    public const string ExpensesBaseYear = "Withdrawal.BaseYear";
    public const string MonthlyExpenses = "Withdrawal.MonthlyExpenses";
    /// <summary>Ustawienie użytkownika: docelowe udziały klas aktywów w portfelu (JSON klasa → procent) - do rebalansowania (Opis.txt pkt 57).</summary>
    public const string TargetAllocation = "Portfolio.TargetAllocation";
    /// <summary>Ustawienie użytkownika: skład posiadanych funduszy i ETF-ów do rebalansowania (JSON: walor → klasa składnika → procent; Opis.txt pkt 66).</summary>
    public const string FundCompositions = "Portfolio.FundCompositions";
    /// <summary>Ustawienie użytkownika: kraje funduszy wpisane ręcznie (JSON: walor → kod kraju → ułamek) - zastępują kraje ze źródła.</summary>
    public const string FundCountries = "Portfolio.FundCountries";
    /// <summary>Ustawienie użytkownika: ręczna grupa OKI dla waloru (JSON: walor → <see cref="Tax.OkiAssetGroup"/>, np. fundusz SRI 1 albo spółka GPW z kapitałem w walucie obcej).</summary>
    public const string OkiInstrumentGroups = "Tax.OkiInstrumentGroups";
    /// <summary>Ustawienie użytkownika: identyfikatory kont bankowych prowadzonych jako OKI (JSON: lista Guid) - bez 19% Belki, w grupie oszczędnościowej OKI.</summary>
    public const string OkiBankAccounts = "Tax.OkiBankAccounts";
    /// <summary>
    /// Ustawienie użytkownika: lista instytucji (banki, domy maklerskie, giełdy kryptowalut, TFI) - JSON, B6 w Opis.txt. Kluczem portfela,
    /// bo nazwy instytucji rachunków inwestycyjnych widzi też oglądający udostępniony portfel.
    /// </summary>
    public const string Institutions = "Accounts.Institutions";
    /// <summary>Ustawienie użytkownika: własne kursy walorów (Opis.txt pkt 83) - JSON: walor → lista (dzień, zamknięcie) w jego widoku.</summary>
    public const string OwnPrices = "Portfolio.OwnPrices";
    /// <summary>Ustawienie użytkownika: stawka PIT do ulgi IKZE w stopach po podatku (<see cref="Tax.IkzeReliefBracket"/>).</summary>
    public const string IkzeReliefBracket = "Tax.IkzeReliefBracket";
    /// <summary>
    /// Ustawienia użytkownika do zwrotu z fotowoltaiki: instalacja, własne ceny prądu (JSON rok → ceny stref), założony wzrost cen, własne ceny
    /// rynkowe 1 kWh oddanej (JSON rok → zł) i magazyn energii (JSON).
    /// </summary>
    public const string PvInstallation = "Pv.Installation";
    public const string PvPrices = "Pv.Prices";
    public const string PvPriceGrowth = "Pv.PriceGrowth";
    public const string PvExportValues = "Pv.ExportValues";
    public const string PvStorage = "Pv.Storage";
    /// <summary>
    /// Instalacja PV i magazyn energii nieruchomości (JSON) - każdy dom z fotowoltaiką ma własne; ceny i wzrost cen są wspólne. Bez nieruchomości
    /// (i w starszych wersjach dla wszystkich nieruchomości) - <see cref="PvInstallation"/> i <see cref="PvStorage"/>.
    /// </summary>
    public const string PvEstatePrefix = "Pv.Estate.";

    public static string PvInstallationOf(Guid estateId) => $"{PvEstatePrefix}{estateId}.Installation";

    public static string PvStorageOf(Guid estateId) => $"{PvEstatePrefix}{estateId}.Storage";
    /// <summary>
    /// Powiadomienia użytkownika (Opis.txt pkt 55): ustawienia z kanałami, alerty cenowe, plan terminów i lista już wysłanych - JSON, kluczem
    /// serwera (wysyłka w tle działa bez kluczy użytkownika).
    /// </summary>
    public const string NotifySettings = "Notify.Settings";
    public const string NotifyAlerts = "Notify.Alerts";
    public const string NotifyPlan = "Notify.Plan";
    public const string NotifySent = "Notify.Sent";
    /// <summary>
    /// Majątek netto (Opis.txt pkt 56): kredyty użytkownika (<see cref="NetWorth.Loan"/>, lista JSON) i salda kont bankowych wpisane na dzień
    /// (JSON identyfikator konta → stan) - kluczem wydatków, jak konta bankowe.
    /// </summary>
    public const string NetWorthLoans = "NetWorth.Loans";
    /// <summary>Ruchomości w majątku (<see cref="NetWorth.Movable"/>, lista JSON): kruszce, kamienie, biżuteria, pojazdy, kolekcje - kluczem wydatków, jak kredyty.</summary>
    public const string NetWorthMovables = "NetWorth.Movables";
    /// <summary>Stany kont bankowych w majątku: identyfikator konta → wpisane stany na dzień, od najstarszego (JSON).</summary>
    public const string NetWorthBankStates = "NetWorth.BankStates";
    /// <summary>Starszy zapis stanów (po jednym na konto) - czytany dla zgodności, przy pierwszym zapisie przenoszony do <see cref="NetWorthBankStates"/>.</summary>
    public const string NetWorthBankBalances = "NetWorth.BankBalances";
    /// <summary>Starszy zapis kont wpisanych ręcznie w majątku - przy otwarciu majątku przenoszone na listę kont bankowych.</summary>
    public const string NetWorthManualAccounts = "NetWorth.ManualAccounts";
    /// <summary>Lokaty pod kontami bankowymi (<see cref="Budget.BankDeposit"/>, lista JSON) - kluczem wydatków, jak konta.</summary>
    public const string BankDeposits = "Bank.Deposits";
    /// <summary>
    /// Lista stałych obciążeń użytkownika (<see cref="Budget.RecurringChargeBook"/>, JSON) - kluczem wydatków, jak operacje kont. Brak zapisu:
    /// użytkownik nie prowadzi listy i czerwona teczka pokazuje obciążenia wykryte samoczynnie.
    /// </summary>
    public const string RecurringCharges = "Budget.RecurringCharges";
    /// <summary>Ustawienie użytkownika: ryczałt od najmu (<see cref="Estates.RentalTaxSettings"/>, JSON) - tryb, limit, okresy wpłat i okresy zapłacone.</summary>
    public const string RentalTax = "Estates.RentalTax";
    /// <summary>Ustawienie użytkownika: inne stawki PIT do ulgi IKZE w wybranych latach (JSON rok → stawka).</summary>
    public const string IkzeReliefBracketsByYear = "Tax.IkzeReliefBracketsByYear";
    /// <summary>Ustawienie użytkownika: limit odliczenia podatku zapłaconego za granicą od dywidend w PIT-38 (<see cref="Tax.ForeignTaxCreditLimit"/>).</summary>
    public const string ForeignTaxCreditLimit = "Tax.ForeignCreditLimit";
    /// <summary>Ustawienie użytkownika: typ wykresu notowań waloru (świece albo linia) - dla wszystkich okresów i walorów.</summary>
    public const string PriceChartStyle = "Charts.PriceStyle";
    /// <summary>Ustawienie użytkownika: ostatnio wybrany okres na stronie Wskaźników (YTD, 1R, 3L, 5L, MAX).</summary>
    public const string PerformancePeriod = "Charts.PerformancePeriod";
    /// <summary>Ustawienie użytkownika: katalog instrumentów pokazuje też obligacje skarbowe, których nie ma w portfelu (domyślnie ukryte).</summary>
    public const string CatalogUnheldBonds = "Catalog.UnheldBonds";
    /// <summary>Ustawienie użytkownika: rodzaje instrumentów wybrane w filtrze katalogu (nazwy rodzajów po przecinku; puste - wszystkie).</summary>
    public const string CatalogTypeFilter = "Catalog.TypeFilter";
    /// <summary>Ustawienie użytkownika: katalog instrumentów zawężony wyłącznie do walorów aktualnie posiadanych w portfelu.</summary>
    public const string CatalogHeldOnly = "Catalog.HeldOnly";
    /// <summary>Ustawienie użytkownika: identyfikator ostatnio widzianego wydania z rozdziału „Co nowego” (np. „v2026-12-09”).</summary>
    public const string LastSeenRelease = "Ui.LastSeenRelease";
    /// <summary>
    /// Ustawienie użytkownika: wygląd tabel (JSON: klucz tabeli → ustawienia tabeli Radzen - sortowanie, filtry, widoczne kolumny, ich kolejność
    /// i szerokości, grupy, liczba wierszy); obszar profilu - filtry bywają nazwami kont i kwotami.
    /// </summary>
    public const string GridSettings = "Ui.Grids";
    /// <summary>
    /// Ustawienie użytkownika: własny układ Pulpitu - kafelki w wybranej kolejności i rozmiarze (JSON); obszar profilu. Bez zapisu - układ domyślny.
    /// </summary>
    public const string DashboardLayout = "Ui.Dashboard";
    /// <summary>
    /// Ustawienie użytkownika: zapisane profile tabeli przestawnej (JSON: lista profili z wybranym źródłem danych, wierszami, kolumnami,
    /// miarami i filtrami); obszar profilu - nazwy filtrów mogą dotyczyć kont i walorów.
    /// </summary>
    public const string PivotProfiles = "Ui.PivotProfiles";
    /// <summary>Ustawienie globalne: pamięć podręczna danych analitycznych spółek z Eulerpool (JSON: ISIN → dane).</summary>
    public const string EulerpoolInsights = "Market.EulerpoolInsights";
    /// <summary>Ustawienie globalne: pamięć podręczna pulsu rynku (Fear &amp; Greed, kalendarz makro) z Eulerpool (JSON).</summary>
    public const string EulerpoolMarketPulse = "Market.EulerpoolPulse";

    /// <summary>Ustawienie użytkownika: cele finansowe z założeniami projekcji (JSON, Opis.txt pkt 58).</summary>
    public const string Goals = "Goals.List";
    /// <summary>Ustawienie użytkownika: kategorie wydatków i wpływów pominięte w sumach analizy wydatków (JSON).</summary>
    public const string BankCategoryFilter = "budget-category-filter";

    /// <summary>
    /// Ustawienie użytkownika: reguły importu operacji z plików brokera (JSON), osobno dla każdego formatu - np. „Import.Rules.mbank”. Wzorce to
    /// fragmenty opisów operacji (bywają w nich nazwiska i numery rachunków).
    /// </summary>
    public const string ImportRulesPrefix = "Import.Rules.";

    /// <summary>Schematy importu użytkownika (Opis.txt pkt 49) - lista JSON; kluczem portfela jak reguły importu.</summary>
    public const string ImportSchemas = "Import.Schemas";

    public static string ImportRules(string importerKey) => ImportRulesPrefix + importerKey.ToLowerInvariant();

    /// <summary>
    /// Ustawienie użytkownika: pobieranie raportów Interactive Brokers tokenem Flex Web Service (Opis.txt pkt 63) - token, numer zapytania,
    /// przełącznik pobierania samoczynnego i wynik ostatniego pobrania (JSON); kluczem profilu - token jest tylko dla właściciela (klucz portfela
    /// ma też osoba, której udostępniono portfel).
    /// </summary>
    public const string IbkrFlex = "Import.IbkrFlex.Profile";

    /// <summary>To samo zapisane przez starsze wersje kluczem portfela - przenoszone do <see cref="IbkrFlex"/> przy pierwszym odczycie właściciela.</summary>
    public const string IbkrFlexLegacy = "Import.IbkrFlex";

    /// <summary>Licencja FinTeczka Plus użytkownika - kluczem serwera (zadania w tle sprawdzają uprawnienia także przy zamkniętych kluczach użytkownika).</summary>
    public const string ProLicense = "License.Pro";

    /// <summary>Ustawienia użytkownika szyfrowane kluczem serwera (<see cref="AreaOf"/>) - czyta je zadanie w tle bez kluczy użytkownika.</summary>
    public static readonly IReadOnlyList<string> ServerAreaKeys = [NotifySettings, NotifyAlerts, NotifyPlan, NotifySent, ProLicense];

    /// <summary>
    /// Ustawienia użytkownika do analizy walorów przez AI: wybrany dostawca, a dla każdego dostawcy osobno klucz API i model (zmiana dostawcy
    /// nie kasuje klucza innego) oraz adres serwera zgodnego z OpenAI. Kluczem profilu - każdy użytkownik ma własny klucz API.
    /// </summary>
    public const string AiActiveProvider = "Ai.Provider";
    public const string AiBaseUrl = "Ai.OpenAiCompatible.BaseUrl";
    /// <summary>Dokładność analizy (<see cref="Ai.AiEffort"/>) - wysiłek modelu Claude.</summary>
    public const string AiEffort = "Ai.Effort";

    public static string AiApiKey(Ai.AiProvider provider) => $"Ai.{provider}.ApiKey";

    public static string AiModel(Ai.AiProvider provider) => $"Ai.{provider}.Model";

    /// <summary>
    /// Obszar kluczy, którym szyfrowane jest ustawienie użytkownika. Wydatki do zasady 3% / 4%, stawki PIT do ulgi IKZE i limit odliczenia podatku zagranicznego dotyczą portfela - widzi
    /// je też osoba, której właściciel udostępnił portfel (ma jego klucz portfela); do portfela należą też reguły importu z plików brokerów (jak
    /// operacje i paczki importu, które powstają według nich); fotowoltaika i ryczałt od najmu należą do mediów (z nieruchomościami), filtr kategorii, kredyty, ruchomości i salda kont bankowych do wydatków, powiadomienia są szyfrowane kluczem serwera (wysyła je zadanie w tle), pozostałe ustawienia
    /// do profilu.
    /// </summary>
    public static KeyArea AreaOf(string key) => key switch
    {
        ExpensesBaseYear or MonthlyExpenses or IkzeReliefBracket or IkzeReliefBracketsByYear or ForeignTaxCreditLimit or ImportSchemas or IbkrFlexLegacy
            or TargetAllocation or FundCompositions or FundCountries or OkiInstrumentGroups or OwnPrices or Institutions => KeyArea.Portfolio,
        PvInstallation or PvPrices or PvPriceGrowth or PvExportValues or PvStorage or RentalTax => KeyArea.Media,
        BankCategoryFilter or NetWorthLoans or NetWorthMovables or NetWorthBankStates or NetWorthBankBalances or NetWorthManualAccounts or BankDeposits or OkiBankAccounts or Goals
            or RecurringCharges => KeyArea.Expenses,
        _ when ServerAreaKeys.Contains(key) => KeyArea.Server,
        _ when key.StartsWith(ImportRulesPrefix, StringComparison.Ordinal) => KeyArea.Portfolio,
        _ when key.StartsWith(PvEstatePrefix, StringComparison.Ordinal) => KeyArea.Media,
        _ => KeyArea.Profile,
    };
}
