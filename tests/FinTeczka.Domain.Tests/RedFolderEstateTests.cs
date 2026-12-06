using FinTeczka.Domain.Estates;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Domain.Tests;

/// <summary>Nieruchomość z programu we wpisie czerwonej teczki - dane dla bliskich (zmyślone adresy i numery ksiąg).</summary>
public class RedFolderEstateTests
{
    [Fact]
    public void Estate_entry_carries_the_name_value_and_details_for_relatives_and_keeps_what_the_owner_added()
    {
        var estate = new Estate
        {
            Name = "Dom", Kind = EstateKind.House, Address = "ul. Przykładowa 1, 00-001 Miasto", LandRegistryNumber = "KR1P/00012345/6",
            PlotNumber = "123/4, obręb Przykładowo", Area = 120.5m, PlotArea = 850m, YearBuilt = 2005, PurchaseDate = new DateOnly(2015, 6, 1),
            PurchasePrice = 400_000m, EstimatedValue = 650_000m, IsRented = true, Notes = "notatka robocza właściciela",
        };
        var policy = new EstateInsurance
        {
            Insurer = "Ubezpieczyciel SA", PolicyNumber = " POL-1 ", Scope = "mury i ruchomości", EndDate = new DateOnly(2026, 12, 31), SumInsured = 600_000m,
        };
        var entry = new RedFolderEntry { Location = "Akt notarialny w sejfie", Notes = "Klucze u sąsiada", Beneficiaries = "Żona" };

        entry.SyncWith(estate, [policy, new EstateInsurance { Insurer = "Drugi ubezpieczyciel", EndDate = new DateOnly(2027, 3, 1) }]);

        Assert.Equal((RedFolderCategory.RealEstate, estate.Id, "Dom", 650_000m, "PLN", null, null),
            (entry.Category, entry.EstateId, entry.Title, entry.Amount, entry.Currency, entry.Identifier, entry.AmountDate));
        Assert.Equal(
        [
            ("Rodzaj", "Dom, wynajmowana"),
            ("Adres", "ul. Przykładowa 1, 00-001 Miasto"),
            ("Księga wieczysta", "KR1P/00012345/6"),
            ("Działka", "123/4, obręb Przykładowo, powierzchnia 850 m²"),
            ("Powierzchnia użytkowa", "120,5 m², rok budowy 2005"),
            ("Zakup", "01.06.2015, 400 000,00 zł"),
            ("Wartość we wpisie", "szacowana przez właściciela"),
            ("Ubezpieczenie", "Ubezpieczyciel SA, polisa POL-1, mury i ruchomości, do 31.12.2026, suma ubezpieczenia 600 000,00 zł"),
            ("Ubezpieczenie", "Drugi ubezpieczyciel, do 01.03.2027"),
        ], entry.FactList.Select(f => (f.Label, f.Value)));
        // Informacje dopisane w teczce zostają, a notatka robocza z nieruchomości do teczki nie trafia.
        Assert.Equal(("Akt notarialny w sejfie", "Klucze u sąsiada", "Żona"), (entry.Location, entry.Notes, entry.Beneficiaries));
        Assert.DoesNotContain("notatka robocza", entry.Facts, StringComparison.Ordinal);
    }

    [Fact]
    public void Estate_without_a_valuation_shows_the_purchase_price_and_an_empty_one_stays_out_of_the_folder()
    {
        var plot = new Estate { Name = "Działka", Kind = EstateKind.Plot, PlotArea = 1_250m, PurchasePrice = 90_000m };
        var entry = new RedFolderEntry().SyncWith(plot, []);

        Assert.Equal(90_000m, entry.Amount);
        Assert.Equal([("Rodzaj", "Działka"), ("Działka", "powierzchnia 1 250 m²"), ("Zakup", "90 000,00 zł"), ("Wartość we wpisie", "cena zakupu (bez wyceny)")],
            entry.FactList.Select(f => (f.Label, f.Value)));

        // Nieruchomość założona tylko pod liczniki mediów nie ma niczego dla bliskich - chyba że ma polisę.
        var shell = new Estate { Name = Estate.DefaultName, Kind = EstateKind.House, Notes = "tylko liczniki", IsRented = true };
        Assert.False(RedFolderEntry.HasEstateData(shell, insured: false));
        Assert.True(RedFolderEntry.HasEstateData(shell, insured: true));
        Assert.True(RedFolderEntry.HasEstateData(plot, insured: false));
        Assert.True(RedFolderEntry.HasEstateData(new Estate { Name = "Mieszkanie", LandRegistryNumber = "WA1M/00000001/2" }, insured: false));
        // Uszkodzony zapis szczegółów - jak brak.
        Assert.Empty(new RedFolderEntry { Facts = "[to nie jest lista" }.FactList);
    }
}
