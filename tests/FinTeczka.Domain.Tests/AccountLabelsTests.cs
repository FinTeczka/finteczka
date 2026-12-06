using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

/// <summary>Etykiety kont w filtrze transakcji - konta o tej samej nazwie nie mogą zlać się w jedną pozycję.</summary>
public class AccountLabelsTests
{
    [Fact]
    public void Labels_add_the_wrapper_and_tell_apart_accounts_with_the_same_name()
    {
        var mbank = new BrokerAccount { Name = "mBank eMakler", SortOrder = 0 };
        var mbankIke = new BrokerAccount { Name = "mBank eMakler", Wrapper = AccountWrapper.Ike, SortOrder = 1 };
        var ibFirst = new BrokerAccount { Name = "Interactive Brokers", AccountNumber = "U1234567", SortOrder = 2 };
        var ibSecond = new BrokerAccount { Name = "Interactive Brokers", AccountNumber = "U7654321", SortOrder = 3 };
        var xtb = new BrokerAccount { Name = "XTB", SortOrder = 4 };
        var xtbAgain = new BrokerAccount { Name = "XTB", SortOrder = 5 };
        // Ten sam krótki numer, już zawarty w nazwie - końcówka nic by nie wyjaśniła, zostaje kolejny numer
        var u15 = new BrokerAccount { Name = "IB U15", AccountNumber = "U15", SortOrder = 6 };
        var u15Again = new BrokerAccount { Name = "IB U15", AccountNumber = "U15", SortOrder = 7 };

        var labels = AccountLabels.For([mbank, mbankIke, ibFirst, ibSecond, xtb, xtbAgain, u15, u15Again]);

        Assert.Equal("mBank eMakler", labels[mbank.Id]);
        Assert.Equal("mBank eMakler · IKE", labels[mbankIke.Id]);
        Assert.Equal("Interactive Brokers · …4567", labels[ibFirst.Id]);
        Assert.Equal("Interactive Brokers · …4321", labels[ibSecond.Id]);
        Assert.Equal("XTB", labels[xtb.Id]);
        Assert.Equal("XTB (2)", labels[xtbAgain.Id]);
        Assert.Equal("IB U15", labels[u15.Id]);
        Assert.Equal("IB U15 (2)", labels[u15Again.Id]);
    }

    [Fact]
    public void Labels_can_always_include_the_wrapper_including_standard_accounts()
    {
        var xtbStd = new BrokerAccount { Name = "XTB", Wrapper = AccountWrapper.Standard, AccountNumber = "51234567", SortOrder = 0 };
        var xtbStd2 = new BrokerAccount { Name = "XTB", Wrapper = AccountWrapper.Standard, AccountNumber = "59876543", SortOrder = 1 };
        var xtbIke = new BrokerAccount { Name = "XTB", Wrapper = AccountWrapper.Ike, SortOrder = 2 };
        var xtbOki = new BrokerAccount { Name = "XTB", Wrapper = AccountWrapper.Oki, SortOrder = 3 };

        var labels = AccountLabels.For([xtbStd, xtbStd2, xtbIke, xtbOki], includeStandardWrapper: true);

        Assert.Equal("XTB · Zwykły · …4567", labels[xtbStd.Id]);
        Assert.Equal("XTB · Zwykły · …6543", labels[xtbStd2.Id]);
        Assert.Equal("XTB · IKE", labels[xtbIke.Id]);
        Assert.Equal("XTB · OKI", labels[xtbOki.Id]);
    }

    [Fact]
    public void Bank_accounts_with_the_same_name_get_the_number_tail_or_a_sequence_number()
    {
        var personal = new BankAccount { Name = "mBank", AccountNumber = "PL61 1090 1014 0000 0712 1981 2874", CreatedAtUtc = new DateTime(2026, 1, 1) };
        var joint = new BankAccount { Name = "mBank", AccountNumber = "61109010140000071219815555", CreatedAtUtc = new DateTime(2026, 1, 2) };
        var cash = new BankAccount { Name = "Gotówka", CreatedAtUtc = new DateTime(2026, 1, 3) };
        var cashAgain = new BankAccount { Name = "Gotówka", CreatedAtUtc = new DateTime(2026, 1, 4) };
        var savings = new BankAccount { Name = "Konto oszczędnościowe", CreatedAtUtc = new DateTime(2026, 1, 5) };

        var labels = AccountLabels.For([joint, personal, cash, cashAgain, savings]);

        Assert.Equal("mBank · …2874", labels[personal.Id]);
        Assert.Equal("mBank · …5555", labels[joint.Id]);
        Assert.Equal("Gotówka", labels[cash.Id]);
        Assert.Equal("Gotówka (2)", labels[cashAgain.Id]);
        Assert.Equal("Konto oszczędnościowe", labels[savings.Id]);
    }
}
