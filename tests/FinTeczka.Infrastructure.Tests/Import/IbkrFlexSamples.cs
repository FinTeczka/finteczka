namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Raport Activity Flex Query z Interactive Brokers (XML) - dane zmyślone w układzie elementów i atrybutów IBKR.</summary>
public static class IbkrFlexSamples
{
    private const string Aapl = """currency="USD" assetCategory="STK" subCategory="COMMON" symbol="AAPL" description="APPLE INC" isin="US0378331005" listingExchange="NASDAQ" """;
    private const string Msft = """currency="USD" assetCategory="STK" subCategory="COMMON" symbol="MSFT" description="MICROSOFT CORP" isin="US5949181045" listingExchange="NASDAQ" """;
    // Operacja gotówkowa ma w „description” opis operacji, nie nazwę spółki.
    private const string AaplCash = """currency="USD" assetCategory="STK" subCategory="COMMON" symbol="AAPL" isin="US0378331005" listingExchange="NASDAQ" """;
    private const string MsftCash = """currency="USD" assetCategory="STK" subCategory="COMMON" symbol="MSFT" isin="US5949181045" listingExchange="NASDAQ" """;

    /// <summary>Raport jednego konta w otoczce odpowiedzi usługi.</summary>
    public static string Report(string statements) => $"""
        <FlexQueryResponse queryName="Zmyslone" type="AF">
        <FlexStatements count="1">
        {statements}
        </FlexStatements>
        </FlexQueryResponse>
        """;

    public static string StatementOf(string sections, string account = "U1234567", string from = "20250101", string to = "20250331") => $"""
        <FlexStatement accountId="{account}" fromDate="{from}" toDate="{to}" period="Custom" whenGenerated="20250401;101500">
        <AccountInformation accountId="{account}" acctAlias="" currency="USD" name="Jan Testowy" accountType="Individual" />
        {sections}
        </FlexStatement>
        """;

    /// <summary>Te same operacje co <see cref="IbkrSamples.Statement"/> (raport CSV) - opisy operacji gotówkowych jak we Flex: wielkimi literami.</summary>
    public static readonly string Statement = Report(StatementOf($"""
        <CashReport>
        <CashReportCurrency accountId="U1234567" currency="BASE_SUMMARY" levelOfDetail="BaseCurrency" startingCash="525.5" endingCash="1600.25" />
        <CashReportCurrency accountId="U1234567" currency="PLN" levelOfDetail="Currency" startingCash="100.004" endingCash="0" />
        <CashReportCurrency accountId="U1234567" currency="USD" levelOfDetail="Currency" startingCash="500.4567" endingCash="1500.1" />
        </CashReport>
        <OpenPositions>
        <OpenPosition accountId="U1234567" {Aapl} position="10" markPrice="200" costBasisMoney="1639" levelOfDetail="LOT" openDateTime="20240105;100000" side="Long" />
        <OpenPosition accountId="U1234567" {Aapl} position="2" markPrice="200" costBasisMoney="361" levelOfDetail="LOT" openDateTime="20250203;101500" side="Long" />
        <OpenPosition accountId="U1234567" {Msft} position="5" markPrice="400" costBasisMoney="1500" levelOfDetail="LOT" openDateTime="20240210;100000" side="Long" />
        </OpenPositions>
        <Trades>
        <Trade accountId="U1234567" {Aapl} tradeID="9001" dateTime="20250203;101500" tradeDate="20250203" quantity="2" tradePrice="180" proceeds="-360" taxes="0" ibCommission="-1" ibCommissionCurrency="USD" cost="361" openCloseIndicator="O" notes="" buySell="BUY" ibOrderID="501" levelOfDetail="EXECUTION" />
        <Trade accountId="U1234567" {Msft} tradeID="9002" dateTime="20250303;110000" tradeDate="20250303" quantity="-1" tradePrice="400" proceeds="400" taxes="0" ibCommission="-1.05" ibCommissionCurrency="USD" cost="-300" openCloseIndicator="C" notes="P" buySell="SELL" ibOrderID="502" levelOfDetail="EXECUTION" />
        <Trade accountId="U1234567" currency="PLN" assetCategory="CASH" symbol="USD.PLN" description="USD.PLN" tradeID="9003" dateTime="20250203;101501" tradeDate="20250203" quantity="25" tradePrice="4.0123" proceeds="-100.3075" taxes="0" ibCommission="0" ibCommissionCurrency="USD" cost="0" openCloseIndicator="" notes="AFx" buySell="BUY" ibOrderID="503" levelOfDetail="EXECUTION" />
        <Trade accountId="U1234567" currency="USD" assetCategory="OPT" symbol="AAPL 250321C00200000" description="AAPL 21MAR25 200 C" tradeID="9004" dateTime="20250204;100000" tradeDate="20250204" quantity="1" tradePrice="1.5" proceeds="-150" taxes="0" ibCommission="-0.7" ibCommissionCurrency="USD" cost="150.7" openCloseIndicator="O" notes="" buySell="BUY" ibOrderID="504" levelOfDetail="EXECUTION" />
        </Trades>
        <CashTransactions>
        <CashTransaction accountId="U1234567" {AaplCash} description="AAPL(US0378331005) CASH DIVIDEND USD 0.25 PER SHARE (Ordinary Dividend)" dateTime="20250214;202000" settleDate="20250214" amount="2.5" type="Dividends" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" {MsftCash} description="MSFT(US5949181045) CASH DIVIDEND USD 0.83 PER SHARE (Ordinary Dividend)" dateTime="20250313;202000" settleDate="20250313" amount="4.98" type="Dividends" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" {MsftCash} description="MSFT(US5949181045) CASH DIVIDEND USD 0.83 PER SHARE (Ordinary Dividend)" dateTime="20250313;202000" settleDate="20250313" amount="-4.98" type="Dividends" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" {AaplCash} description="AAPL(US0378331005) CASH DIVIDEND USD 0.25 PER SHARE - US TAX" dateTime="20250214;202000" settleDate="20250214" amount="-0.38" type="Withholding Tax" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" currency="USD" assetCategory="STK" symbol="KO" isin="US1912161007" listingExchange="NYSE" description="KO(US1912161007) CASH DIVIDEND USD 0.485 PER SHARE - US TAX" dateTime="20250120;202000" settleDate="20250120" amount="0.15" type="Withholding Tax" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" currency="USD" assetCategory="" symbol="" description="CASH RECEIPTS / ELECTRONIC FUND TRANSFERS" dateTime="20250110" settleDate="20250110" amount="1000" type="Deposits/Withdrawals" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" currency="PLN" assetCategory="" symbol="" description="DISBURSEMENT INITIATED BY JAN TESTOWY" dateTime="20250320" settleDate="20250320" amount="-50" type="Deposits/Withdrawals" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" currency="USD" assetCategory="" symbol="" description="MARKET DATA FEE FOR JAN 2025" dateTime="20250131" settleDate="20250131" amount="-1.5" type="Other Fees" levelOfDetail="DETAIL" />
        <CashTransaction accountId="U1234567" currency="USD" assetCategory="" symbol="" description="USD CREDIT INT FOR FEB-2025" dateTime="20250304" settleDate="20250304" amount="0.42" type="Broker Interest Received" levelOfDetail="DETAIL" />
        </CashTransactions>
        <CorporateActions>
        <CorporateAction accountId="U1234567" currency="USD" assetCategory="STK" symbol="NVDA" isin="US67066G1040" description="NVDA(US67066G1040) SPLIT 10 FOR 1 (NVDA, NVIDIA CORP, US67066G1040)" dateTime="20250307;202500" reportDate="20250310" quantity="90" amount="0" type="FS" levelOfDetail="DETAIL" />
        <CorporateAction accountId="U1234567" currency="USD" assetCategory="STK" symbol="ABC" isin="US0000000002" description="XYZ(US0000000001) SPINOFF  1 FOR 5 (ABC, ABC CORP, US0000000002)" dateTime="20250311;202500" reportDate="20250311" quantity="2" amount="0" type="SO" levelOfDetail="DETAIL" />
        </CorporateActions>
        <Transfers />
        <SecuritiesInfo>
        <SecurityInfo assetCategory="STK" subCategory="COMMON" symbol="AAPL" description="APPLE INC" conid="265598" isin="US0378331005" listingExchange="NASDAQ" />
        <SecurityInfo assetCategory="STK" subCategory="COMMON" symbol="MSFT" description="MICROSOFT CORP" conid="272093" isin="US5949181045" listingExchange="NASDAQ" />
        <SecurityInfo assetCategory="STK" subCategory="ETF" symbol="VUAA" description="VANGUARD S&amp;P 500 UCITS ACC" conid="511354210" isin="IE00BFMXXD54" listingExchange="LSEETF" />
        </SecuritiesInfo>
        """));

    /// <summary>Wiersz wykonania zlecenia kupna albo sprzedaży akcji AAPL.</summary>
    public static string Execution(string orderId, string dateTime, string quantity, string price, string proceeds, string commission, string notes = "",
        string level = "EXECUTION", string taxes = "0") => $"""
        <Trade accountId="U1234567" {Aapl} dateTime="{dateTime}" tradeDate="{dateTime[..8]}" quantity="{quantity}" tradePrice="{price}" proceeds="{proceeds}" taxes="{taxes}" ibCommission="{commission}" ibCommissionCurrency="USD" cost="0" openCloseIndicator="O" notes="{notes}" ibOrderID="{orderId}" levelOfDetail="{level}" />
        """;
}
