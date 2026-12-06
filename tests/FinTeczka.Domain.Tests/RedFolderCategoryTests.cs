using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Domain.Tests;

/// <summary>Sekcje czerwonej teczki: kolejność wyświetlania, nazwy i podpowiedzi.</summary>
public class RedFolderCategoryTests
{
    [Fact]
    public void Every_section_has_its_place_name_and_hint()
    {
        Assert.Equal(Enum.GetValues<RedFolderCategory>().Order(), RedFolderCategoryExtensions.Ordered.Order());
        Assert.Equal(RedFolderCategoryExtensions.Ordered.Count, RedFolderCategoryExtensions.Ordered.Distinct().Count());
        // Nowe sekcje stoją obok pokrewnych, a nie na końcu: praca po emeryturze, kosztowności po pojazdach.
        Assert.Equal(RedFolderCategory.Pension.Order() + 1, RedFolderCategory.Work.Order());
        Assert.Equal(RedFolderCategory.Vehicle.Order() + 1, RedFolderCategory.Valuables.Order());
        Assert.Equal(RedFolderCategoryExtensions.Ordered.Count - 1, RedFolderCategory.Other.Order());
        Assert.All(Enum.GetValues<RedFolderCategory>(), c => Assert.False(string.IsNullOrWhiteSpace(c.DisplayName())));
        Assert.All(Enum.GetValues<RedFolderCategory>().Where(c => c != RedFolderCategory.Other), c => Assert.False(string.IsNullOrWhiteSpace(c.Hint())));
        Assert.DoesNotContain("PPK", RedFolderCategory.Pension.DisplayName(), StringComparison.Ordinal); // PPK i PPE są rachunkami z osobami uprawnionymi
    }
}
