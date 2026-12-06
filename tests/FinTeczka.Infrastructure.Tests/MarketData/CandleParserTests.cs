using System.Text;
using FinTeczka.Infrastructure.MarketData.Custom;

namespace FinTeczka.Infrastructure.Tests.MarketData;

/// <summary>Świece z ciągu dnia z adresu wykresu (Opis.txt pkt 86) - próbki zmyślone w układzie spotykanych formatów.</summary>
public class CandleParserTests
{
    /// <summary>Czas polski jak w październiku (CEST, UTC+2).</summary>
    private static IReadOnlyList<FinTeczka.Application.Abstractions.CustomCandle> Parse(string json) =>
        CandleParser.Parse(Encoding.UTF8.GetBytes(json), local => DateTime.SpecifyKind(local.AddHours(-2), DateTimeKind.Utc));

    [Fact]
    public void TradingView_arrays_with_seconds_and_no_data_as_an_empty_chart()
    {
        var candles = Parse("""{"s":"ok","t":[1760518800,1760518500],"o":[10.1,10],"h":[10.3,10.2],"l":[10,9.9],"c":[10.2,10.1],"v":[1500,900]}""");

        Assert.Equal([(new DateTime(2025, 10, 15, 8, 55, 0), 10.1m, 900m), (new DateTime(2025, 10, 15, 9, 0, 0), 10.2m, 1500m)],
            candles.Select(c => (c.TimeUtc, c.Close, c.Volume!.Value))); // od najstarszej
        Assert.Equal((10m, 10.2m, 9.9m), (candles[0].Open!.Value, candles[0].High!.Value, candles[0].Low!.Value));
        Assert.Empty(Parse("""{"s":"no_data","nextTime":1760000000}"""));
        Assert.Contains("brak symbolu", Assert.Throws<FormatException>(() => Parse("""{"s":"error","errmsg":"brak symbolu"}""")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Arrays_of_candles_under_a_field_with_milliseconds_and_objects_with_named_fields()
    {
        var arrays = Parse("""{"count":2,"ticker":"ALF","reference_price":20.5,"period":"15T","r":[[1760518800000,20.6,20.8,20.4,20.7,120],[1760519700000,20.7,20.9,20.6,20.8,80]]}""");
        Assert.Equal([20.7m, 20.8m], arrays.Select(c => c.Close));
        Assert.Equal(new DateTime(2025, 10, 15, 9, 0, 0), arrays[0].TimeUtc);

        var objects = Parse("""{"bars":[{"time":"2025-10-15T09:00:00Z","open":5,"high":5.2,"low":4.9,"close":5.1},{"time":"2025-10-15T09:05:00Z","close":5.2}]}""");
        Assert.Equal([(5.1m, (decimal?)5m), (5.2m, null)], objects.Select(c => (c.Close, c.Open)));
        // Data tekstem bez strefy - czas polski, jak w plikach kursów: 11:00 w październiku to 9:00 UTC.
        var local = Parse("""[{"date":"2025-10-15 11:00:00","close":5.3}]""");
        Assert.Equal((new DateTime(2025, 10, 15, 9, 0, 0), DateTimeKind.Utc), (local.Single().TimeUtc, local.Single().TimeUtc.Kind));

        Assert.Throws<FormatException>(() => Parse("""{"komunikat":"nic tu nie ma"}"""));
        Assert.Throws<FormatException>(() => Parse("<html>błąd</html>"));
    }
}
