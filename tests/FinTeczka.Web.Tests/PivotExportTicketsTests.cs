using FinTeczka.Application.Services;
using FinTeczka.Web.Services;
using Microsoft.Extensions.Time.Testing;

namespace FinTeczka.Web.Tests;

/// <summary>Bilety eksportu tabeli przestawnej: układ z chwili kliknięcia, jedno użycie, tylko dla wystawiającego, krótki termin.</summary>
public sealed class PivotExportTicketsTests
{
    private static PivotProfile Profile() => new()
    {
        Id = "test", Name = "Wydatki wg kategorii", Dataset = PivotDataset.Expenses,
        Rows = [nameof(PivotRow.Category)], Columns = [nameof(PivotRow.Month)], Measures = [new(nameof(PivotRow.ExpensePln))],
        Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = ["Wydatek"] },
    };

    [Fact]
    public void Ticket_carries_its_own_copy_of_the_layout_from_the_moment_it_was_issued()
    {
        var tickets = new PivotExportTickets(new FakeTimeProvider());
        var (user, owner) = (Guid.NewGuid(), Guid.NewGuid());
        var profile = Profile();

        var ticket = tickets.Register(user, owner, profile);
        // Strona zmienia potem ten sam obiekt układu (dziś tworzy nowe listy, ale bilet nie może od tego zależeć).
        profile.Rows.Add(nameof(PivotRow.Account));
        profile.Columns.Clear();
        profile.Measures.Add(new(nameof(PivotRow.Count)));
        profile.Filters[nameof(PivotRow.Type)].Add("Wpływ");
        profile.Filters[nameof(PivotRow.Account)] = ["Konto"];

        var taken = tickets.Take(ticket, user)!;

        Assert.Equal(owner, taken.OwnerId);
        Assert.Equal([nameof(PivotRow.Category)], taken.Profile.Rows);
        Assert.Equal([nameof(PivotRow.Month)], taken.Profile.Columns);
        Assert.Equal([nameof(PivotRow.ExpensePln)], taken.Profile.Measures.Select(m => m.Field));
        Assert.Equal(["Wydatek"], Assert.Single(taken.Profile.Filters).Value);
    }

    [Fact]
    public void Ticket_works_once_only_for_the_user_who_issued_it_and_only_for_a_short_time()
    {
        var time = new FakeTimeProvider();
        var tickets = new PivotExportTickets(time);
        var user = Guid.NewGuid();

        var ticket = tickets.Register(user, user, Profile());
        Assert.Null(tickets.Take(ticket, Guid.NewGuid())); // cudzy bilet - nic, a właściciel dalej może go użyć
        Assert.NotNull(tickets.Take(ticket, user));
        Assert.Null(tickets.Take(ticket, user));           // drugi raz - już nie

        var late = tickets.Register(user, user, Profile());
        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(tickets.Take(late, user));             // po terminie
    }
}
