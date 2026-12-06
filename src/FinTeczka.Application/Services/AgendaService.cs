using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Application.Services;

/// <summary>Rodzaj terminu w kalendarzu - do koloru, filtra i ikony.</summary>
public enum AgendaKind
{
    /// <summary>Wyniki spółki (termin z kalendarza spółki, bywa szacowany).</summary>
    Earnings,
    /// <summary>Dzień bez prawa do dywidendy.</summary>
    ExDividend,
    /// <summary>Wypłata dywidendy.</summary>
    DividendPay,
    /// <summary>Odsetki obligacji z kuponem (COI, ROR, DOR) albo nowy okres odsetkowy obligacji indeksowanej inflacją.</summary>
    BondInterest,
    /// <summary>Wykup obligacji.</summary>
    BondMaturity,
    /// <summary>Termin podatkowy (PIT-38) i ostatni dzień wpłat na IKE i IKZE w rocznym limicie.</summary>
    Tax,
    /// <summary>Nieruchomość: przegląd, koniec ubezpieczenia, wpłata ryczałtu od najmu.</summary>
    Estate,
    /// <summary>Rata kredytu.</summary>
    Loan,
    /// <summary>Koniec lokaty.</summary>
    Deposit,
    /// <summary>Termin celu finansowego.</summary>
    Goal,
    /// <summary>Termin wygaśnięcia posiadanej (kupionej albo wystawionej) opcji.</summary>
    OptionExpiry,
    /// <summary>Pojazd z Majątku: koniec ubezpieczenia, badanie techniczne.</summary>
    Vehicle,
    /// <summary>Przewidywane stałe obciążenie (subskrypcja, abonament, rachunek) z listy w Wydatkach.</summary>
    RecurringCharge,
}

/// <summary>Termin w kalendarzu.</summary>
/// <param name="Detail">Dopisek (np. „3 szt.”, „rata 12 z 360”, „termin szacowany”).</param>
/// <param name="Amount">Kwota (dywidenda brutto, rata, lokata) w walucie <paramref name="Currency"/>; null - nieznana.</param>
/// <param name="Href">Strona programu z tym terminem (adres względny, np. „instruments/{id}”).</param>
/// <param name="Watched">Walor obserwowany, a nie posiadany.</param>
public sealed record AgendaItem(DateOnly Date, AgendaKind Kind, string Title, string? Detail = null, decimal? Amount = null, string Currency = "PLN",
    string? Href = null, bool Watched = false);

/// <summary>
/// Kalendarz terminów z całego programu (strona Kalendarz): wyniki i dywidendy walorów posiadanych i obserwowanych, odsetki i wykup obligacji
/// skarbowych, PIT-38 i koniec roku dla IKE / IKZE (roczny limit wpłat), a dla własnych danych - przeglądy, ubezpieczenia i ryczałt nieruchomości, raty kredytów,
/// koniec ubezpieczenia i badanie techniczne pojazdów, końce lokat, terminy celów i przewidywane stałe obciążenia z Wydatków (wydatki, nieruchomości i majątek są prywatne - przy cudzym portfelu ich nie ma). Wyniki i dywidendy źródło
/// zna tylko naprzód, więc są od dziś; pozostałe terminy wynikają z danych i są też w przeszłości.
/// </summary>
public sealed class AgendaService(
    PortfolioService portfolio,
    CorporateCalendarService corporate,
    BondService bonds,
    EstateService estates,
    NetWorthService netWorth,
    BankService bank,
    GoalsService goals,
    RecurringChargeService recurringCharges,
    IAppClock clock)
{
    /// <summary>Najdłuższy zakres pytania o wydarzenia spółek w dniach.</summary>
    public const int MaxCompanyDays = 400;

    /// <summary>Terminy z zakresu dat (włącznie), od najwcześniejszego.</summary>
    public async Task<IReadOnlyList<AgendaItem>> GetAsync(Guid viewerId, Guid ownerId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var items = new List<AgendaItem>();
        var today = clock.Today;
        var snapshot = await portfolio.GetSnapshotAsync(viewerId, ownerId, ct);
        if (to >= today)
        {
            var days = Math.Min(MaxCompanyDays, to.DayNumber - today.DayNumber);
            items.AddRange((await corporate.GetUpcomingAsync(viewerId, snapshot, days, ownerId, ct)).Where(e => e.Date >= from && e.Date <= to).Select(Company));
        }

        items.AddRange(BondItems(await bonds.GetHoldingsAsync(viewerId, ownerId, ct), from, to));
        items.AddRange(OptionItems(snapshot.Holdings, from, to));
        var hasBankOki = viewerId == ownerId && (await bank.GetOkiAccountIdsAsync(ownerId, ct)).Count > 0;
        items.AddRange(TaxItems(snapshot.Accounts.Select(a => a.Account.Wrapper).ToHashSet(), from, to, hasBankOki));
        if (viewerId == ownerId)
        {
            bool InRange(DateOnly date) => date >= from && date <= to;
            items.AddRange((await estates.GetScheduleAsync(ownerId, ct)).Where(d => InRange(d.Date))
                .Select(d => new AgendaItem(d.Date, AgendaKind.Estate, $"{d.EstateName}: {d.What}", Href: $"estates/{d.EstateId}")));
            foreach (var loan in await netWorth.GetLoansAsync(ownerId, ct))
            {
                var schedule = LoanCalculator.Schedule(loan);
                items.AddRange(schedule.Installments.Where(i => InRange(i.Date)).Select(i => new AgendaItem(i.Date, AgendaKind.Loan, $"Rata: {loan.Name}",
                    $"rata {i.Number} z {schedule.Installments.Count}", i.Payment, Href: "net-worth")));
            }

            foreach (var vehicle in (await netWorth.GetMovablesAsync(ownerId, ct)).Where(m => m.Kind == MovableKind.Vehicle))
            {
                if (vehicle.InsuranceEnd is { } end && InRange(end))
                {
                    items.Add(new AgendaItem(end, AgendaKind.Vehicle, $"Koniec ubezpieczenia: {vehicle.Name}", vehicle.Insurer, Href: "net-worth#ruchomosci"));
                }

                if (vehicle.InspectionDue is { } due && InRange(due))
                {
                    items.Add(new AgendaItem(due, AgendaKind.Vehicle, $"Badanie techniczne: {vehicle.Name}", vehicle.Registration, Href: "net-worth#ruchomosci"));
                }
            }

            var accounts = (await bank.GetAccountsAsync(ownerId, ct)).ToDictionary(a => a.Id);
            items.AddRange((await bank.GetDepositsAsync(ownerId, ct)).Where(d => d.EndDate is { } end && InRange(end)).Select(d => new AgendaItem(
                d.EndDate!.Value, AgendaKind.Deposit, $"Koniec lokaty: {d.Name}", accounts.TryGetValue(d.BankAccountId, out var account) ? account.Name : null,
                d.Amount, accounts.TryGetValue(d.BankAccountId, out var a) ? a.Currency : "PLN", "accounts")));
            items.AddRange((await goals.GetGoalsAsync(ownerId, ct)).Where(g => g.Deadline is { } deadline && InRange(deadline))
                .Select(g => new AgendaItem(g.Deadline!.Value, AgendaKind.Goal, $"Termin celu: {g.Name}", Href: "goals")));
            // Stałe obciążenia: terminy przewidywane z rytmu (dzień ostatniego obciążenia przesunięty o kolejne odstępy), a nie z umowy.
            items.AddRange((await recurringCharges.GetDatesAsync(ownerId, from, to, ct)).Select(d => new AgendaItem(d.Date, AgendaKind.RecurringCharge, d.Name,
                $"{d.Cadence.DisplayName()}, termin przewidywany{(d.Account == "—" ? string.Empty : $" · {d.Account}")}", d.Amount, d.Currency, "expenses?tab=stale")));
        }

        return [.. items.OrderBy(i => i.Date).ThenBy(i => i.Kind).ThenBy(i => i.Title, StringComparer.Ordinal)];
    }

    /// <summary>Terminy posiadanych opcji - wszystkie konta razem, z liczbą kontraktów i stroną (kupiona albo wystawiona).</summary>
    internal static IEnumerable<AgendaItem> OptionItems(IEnumerable<HoldingView> holdings, DateOnly from, DateOnly to) => holdings
        .Where(h => h.Instrument.Option is { } o && o.Expiry >= from && o.Expiry <= to)
        .GroupBy(h => h.Instrument.Id)
        .Select(g =>
        {
            var option = g.First().Instrument.Option!;
            var shares = g.Sum(h => h.Quantity);
            var contracts = (Math.Abs(shares) / option.Multiplier).ToString("0.##", Polish);
            return new AgendaItem(option.Expiry, AgendaKind.OptionExpiry, $"Termin opcji: {g.First().Instrument.Symbol}",
                $"{contracts} kontr., {(shares < 0 ? "wystawiona" : "kupiona")}", Href: $"instruments/{g.Key}");
        });

    private static AgendaItem Company(CalendarEvent e)
    {
        var symbol = e.Instrument.Symbol;
        var href = $"instruments/{e.Instrument.Id}";
        return e.Kind switch
        {
            CalendarEventKind.Earnings => new AgendaItem(e.Date, AgendaKind.Earnings, $"Wyniki: {symbol}", e.Events.EarningsEstimated ? "termin szacowany" : null,
                Href: href, Watched: !e.Held),
            CalendarEventKind.ExDividend => new AgendaItem(e.Date, AgendaKind.ExDividend, $"Dzień bez dywidendy: {symbol}", null, e.ExpectedGrossPln,
                Href: href, Watched: !e.Held),
            _ => new AgendaItem(e.Date, AgendaKind.DividendPay, $"Wypłata dywidendy: {symbol}", null, e.ExpectedGrossPln, Href: href, Watched: !e.Held),
        };
    }

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    /// <summary>
    /// Wykup każdej serii i rocznice okresów odsetkowych: odsetki obligacji z kuponem (z kwotą, gdy kupon już wypłacono) i nowy okres
    /// obligacji indeksowanej inflacją (ze stopą nowego okresu w %, gdy jest już znana z opublikowanego CPI); partie tej samej serii z tego samego dnia razem.
    /// </summary>
    internal static IEnumerable<AgendaItem> BondItems(IEnumerable<BondHoldingView> holdings, DateOnly from, DateOnly to)
    {
        var dated = new List<(DateOnly Date, AgendaKind Kind, string Symbol, string Title, decimal Quantity, decimal? Amount)>();
        foreach (var h in holdings)
        {
            if (h.Valuation is not { } v)
            {
                continue;
            }

            var symbol = h.Instrument.Symbol;
            if (v.MaturityDate >= from && v.MaturityDate <= to)
            {
                dated.Add((v.MaturityDate, AgendaKind.BondMaturity, symbol, $"Wykup: {symbol}", h.Quantity, null));
            }

            var definition = TreasuryBondDefinition.For(v.Type);
            if (definition.Capitalized && !definition.InflationIndexed)
            {
                continue; // stała stopa i odsetki przy wykupie (TOS, OTS) - rocznica niczego nie zmienia
            }

            for (var period = 1; period < definition.PeriodCount; period++)
            {
                var date = TreasuryBondCalculator.Anniversary(v.PurchaseDate, period, definition.PeriodMonths);
                if (date > to)
                {
                    break;
                }

                if (date < from)
                {
                    continue;
                }

                // Stopa nowego okresu (nr period + 1) - z okresów już rozpoczętych albo z NextPeriodRatePercent, gdy GUS ogłosił już CPI.
                decimal? newRate = v.Periods.FirstOrDefault(p => p.Number == period + 1) is { } started
                    ? started.RatePercent
                    : v.NextPeriodStart == date ? v.NextPeriodRatePercent : null;
                var rateText = newRate is { } r ? $"{r.ToString("0.00", Polish)}%" : null;

                var coupon = v.PaidCoupons.FirstOrDefault(c => c.PeriodNumber == period);
                dated.Add(definition.Capitalized
                    ? (date, AgendaKind.BondInterest, symbol, rateText is null ? $"Nowy okres odsetkowy: {symbol}" : $"Nowy okres odsetkowy: {symbol} ({rateText})", h.Quantity, null)
                    : (date, AgendaKind.BondInterest, symbol, rateText is null ? $"Odsetki: {symbol}" : $"Odsetki: {symbol} (nowy okres {rateText})", h.Quantity, coupon is null ? null : coupon.Amount * h.Quantity));
            }
        }

        return dated.GroupBy(d => (d.Date, d.Kind, d.Title))
            .Select(g => new AgendaItem(g.Key.Date, g.Key.Kind, g.Key.Title, $"{g.Sum(d => d.Quantity):0.##} szt.",
                g.All(d => d.Amount is not null) ? MoneyMath.Round2(g.Sum(d => d.Amount!.Value)) : null, Href: "bonds"));
    }

    /// <summary>
    /// Termin PIT-38 (30 kwietnia), termin zeznania i zapłaty podatku OKI-ZR (31 maja, od rozliczenia za 2027 r., także bez sprzedaży walorów)
    /// oraz ostatni dzień roku dla wpłat na IKE i IKZE (roczne limity wpłat, RetirementAccountLimits). OKI nie ma limitu wpłat rocznych.
    /// </summary>
    internal static IEnumerable<AgendaItem> TaxItems(IReadOnlySet<AccountWrapper> wrappers, DateOnly from, DateOnly to, bool hasBankOki = false)
    {
        for (var year = from.Year - 1; year <= to.Year; year++)
        {
            var due = Domain.Calendar.HolidayCalendars.Pit38DueDate(year);
            if (due >= from && due <= to)
            {
                yield return new AgendaItem(due, AgendaKind.Tax, $"PIT-38 za {year} - termin złożenia i zapłaty", Href: "taxes");
            }

            if ((wrappers.Contains(AccountWrapper.Oki) || hasBankOki) && year >= OkiTax.FirstYear)
            {
                var okiDue = OkiTax.DueDate(year);
                if (okiDue >= from && okiDue <= to)
                {
                    yield return new AgendaItem(okiDue, AgendaKind.Tax, $"OKI-ZR za {year} - termin zeznania i zapłaty podatku OKI",
                        "e-Urząd Skarbowy (także bez sprzedaży walorów)", Href: "taxes");
                }
            }
        }

        var limited = new[] { AccountWrapper.Ike, AccountWrapper.Ikze }.Where(wrappers.Contains).Select(w => w.DisplayName()).ToList();
        if (limited.Count == 0)
        {
            yield break;
        }

        for (var year = from.Year; year <= to.Year; year++)
        {
            var last = new DateOnly(year, 12, 31);
            if (last >= from && last <= to)
            {
                yield return new AgendaItem(last, AgendaKind.Tax, $"Ostatni dzień wpłat w limicie za {year}: {string.Join(", ", limited)}", Href: "accounts");
            }
        }
    }
}
