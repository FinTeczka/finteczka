using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Application.Tests;

/// <summary>Nieruchomości z programu w czerwonej teczce - wpisy tworzone i odświeżane samoczynnie (zmyślone adresy i numery ksiąg).</summary>
public class RedFolderEstateTests
{
    [Fact]
    public async Task Estates_are_in_the_red_folder_on_their_own_and_follow_the_data_of_the_program()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var input = new EstateInput("Dom", EstateKind.House, "ul. Przykładowa 1, 00-001 Miasto", "KR1P/00012345/6", "123/4, obręb Przykładowo", 120m,
            PurchaseDate: new DateOnly(2015, 6, 1), PurchasePrice: 400_000m, EstimatedValue: 460_000m, PlotArea: 850m);
        var house = await host.Estates.SaveEstateAsync(jan.Id, null, input);
        await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Pod liczniki", EstateKind.Other)); // pusta - nie trafia do teczki
        await host.Estates.SaveInsuranceAsync(jan.Id, null,
            new InsuranceInput(house.Id, "Ubezpieczyciel SA", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "POL-1", "mury i ruchomości"));
        await host.Estates.SaveInsuranceAsync(jan.Id, null, new InsuranceInput(house.Id, "Dawny ubezpieczyciel", new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)));

        // Wizyta właściciela w teczce zakłada wpis nieruchomości; jej wartość wchodzi do pozostałych aktywów.
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        var entry = Assert.Single(report.Entries[RedFolderCategory.RealEstate]);
        Assert.Equal((house.Id, "Dom", 460_000m, "PLN"), (entry.EstateId, entry.Title, entry.Amount, entry.Currency));
        var facts = entry.FactList.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal(("ul. Przykładowa 1, 00-001 Miasto", "KR1P/00012345/6", "123/4, obręb Przykładowo, powierzchnia 850 m²"),
            (facts["Adres"], facts["Księga wieczysta"], facts["Działka"]));
        Assert.Equal("Ubezpieczyciel SA, polisa POL-1, mury i ruchomości, do 31.12.2025", facts["Ubezpieczenie"]); // zakończona polisa pominięta
        Assert.Equal(460_000m, report.OtherAssetsPln);

        // Właściciel dopisuje informacje dla bliskich; nazwy, wartości i szczegółów formularz teczki nie zmienia.
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry
        {
            Id = entry.Id, Category = RedFolderCategory.Other, Title = "Inna nazwa", Amount = 1m, Identifier = "x", Location = "Akt notarialny w sejfie", Notes = "Klucze u sąsiada",
        });
        var stored = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal((RedFolderCategory.RealEstate, "Dom", 460_000m, null, house.Id, "Akt notarialny w sejfie", "Klucze u sąsiada"),
            (stored.Category, stored.Title, stored.Amount, stored.Identifier, stored.EstateId, stored.Location, stored.Notes));
        Assert.Equal(entry.Facts, stored.Facts);

        // Zmiana w Nieruchomościach przechodzi do wpisu, dopisane informacje zostają; bez zmian odświeżenie niczego nie zapisuje.
        await host.Estates.SaveEstateAsync(jan.Id, house.Id, input with { Name = "Dom rodzinny", LandRegistryNumber = "KR1P/00099999/1", EstimatedValue = 500_000m });
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        stored = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal(("Dom rodzinny", 500_000m, "Akt notarialny w sejfie"), (stored.Title, stored.Amount, stored.Location));
        Assert.Contains(stored.FactList, f => f is { Label: "Księga wieczysta", Value: "KR1P/00099999/1" });
        var stamp = stored.UpdatedAtUtc;
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        Assert.Equal(stamp, Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).UpdatedAtUtc);

        // Wpisu nieruchomości nie usuwa się z teczki - znika razem z nieruchomością; wpis dodany ręcznie zostaje.
        await Assert.ThrowsAsync<DomainException>(() => host.RedFolder.DeleteAsync(jan.Id, stored.Id));
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry { Category = RedFolderCategory.RealEstate, Title = "Działka po dziadkach", Amount = 50_000m, EstateId = house.Id });
        await host.Estates.DeleteEstateAsync(jan.Id, house.Id);
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        var left = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal(("Działka po dziadkach", null), (left.Title, left.EstateId)); // wpis ręczny nie da się podpiąć pod nieruchomość
    }

    [Fact]
    public async Task Estate_entries_are_not_created_for_the_demo_account()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, "ul. Przykładowa 1", EstimatedValue: 300_000m));
        await host.Get<IUserRepository>().PatchAsync(jan.Id, u => u.IsDemo = true);

        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);

        Assert.False(report.Entries.ContainsKey(RedFolderCategory.RealEstate));
        Assert.Equal(0m, report.OtherAssetsPln);
    }
}
