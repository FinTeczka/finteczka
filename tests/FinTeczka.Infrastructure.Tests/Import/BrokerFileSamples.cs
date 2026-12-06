using FinTeczka.Application.Import;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Activity Statement CSV z Interactive Brokers - dane syntetyczne w układzie sekcji IBKR.</summary>
public static class IbkrSamples
{
    public const string Statement = """
        Statement,Header,Field Name,Field Value
        Statement,Data,BrokerName,Interactive Brokers Ireland Limited
        Statement,Data,Title,Activity Statement
        Statement,Data,Period,"January 1, 2025 - March 31, 2025"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Name,Jan Testowy
        Account Information,Data,Account,U1234567
        Account Information,Data,Base Currency,USD
        Cash Report,Header,Currency Summary,Currency,Total,Securities,Futures,Month to Date,Year to Date,
        Cash Report,Data,Starting Cash,Base Currency Summary,525.5,525.5,0,,,
        Cash Report,Data,Starting Cash,PLN,100.004,100.004,0,,,
        Cash Report,Data,Starting Cash,USD,500.4567,500.4567,0,,,
        Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
        Open Positions,Data,Summary,Stocks,USD,AAPL,12,1,166.58,2000,200,2400,400,
        Open Positions,Data,Summary,Stocks,USD,MSFT,5,1,300,1500,400,2000,500,
        Open Positions,Total,,Stocks,USD,,,,,3500,,4400,900,
        Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
        Trades,Data,Order,Stocks,USD,AAPL,"2025-02-03, 10:15:00",2,180,181,-360,-1,361,0,2,O
        Trades,SubTotal,,Stocks,USD,AAPL,,2,,,-360,-1,361,0,2,
        Trades,Data,Order,Stocks,USD,MSFT,"2025-03-03, 11:00:00",-1,400,400,400,-1.05,-300,98.95,0,C;P
        Trades,Total,,Stocks,USD,,,,,,40,-2.05,61,98.95,2,
        Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,,Proceeds,Comm in USD,,,MTM in USD,Code
        Trades,Data,Order,Forex,PLN,USD.PLN,"2025-02-03, 10:15:01",25,4.0123,,-100.3075,0,,,0,AFx
        Trades,Data,Order,Options,USD,AAPL 250321C00200000,"2025-02-04, 10:00:00",1,1.5,,-150,-0.7,,,0,O
        Dividends,Header,Currency,Date,Description,Amount
        Dividends,Data,USD,2025-02-14,AAPL(US0378331005) Cash Dividend USD 0.25 per Share (Ordinary Dividend),2.5
        Dividends,Data,USD,2025-03-13,MSFT(US5949181045) Cash Dividend USD 0.83 per Share (Ordinary Dividend),4.98
        Dividends,Data,USD,2025-03-13,MSFT(US5949181045) Cash Dividend USD 0.83 per Share (Ordinary Dividend),-4.98
        Dividends,Data,Total,,,2.5
        Withholding Tax,Header,Currency,Date,Description,Amount,Code
        Withholding Tax,Data,USD,2025-02-14,AAPL(US0378331005) Cash Dividend USD 0.25 per Share - US Tax,-0.38,
        Withholding Tax,Data,USD,2025-01-20,KO(US1912161007) Cash Dividend USD 0.485 per Share - US Tax,0.15,
        Withholding Tax,Data,Total,,,-0.23,
        Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
        Deposits & Withdrawals,Data,USD,2025-01-10,Electronic Fund Transfer,1000
        Deposits & Withdrawals,Data,PLN,2025-03-20,Disbursement Initiated by Jan Testowy,-50
        Deposits & Withdrawals,Data,Total,,,950
        Fees,Header,Subtitle,Currency,Date,Description,Amount
        Fees,Data,Other Fees,USD,2025-01-31,Market data fee,-1.5
        Interest,Header,Currency,Date,Description,Amount
        Interest,Data,USD,2025-03-04,USD Credit Interest for Feb-2025,0.42
        Corporate Actions,Header,Asset Category,Currency,Report Date,Date/Time,Description,Quantity,Proceeds,Value,Realized P/L,Code
        Corporate Actions,Data,Stocks,USD,2025-03-10,"2025-03-07, 20:25:00","NVDA(US67066G1040) Split 10 for 1 (NVDA, NVIDIA CORP, US67066G1040)",90,0,0,0,
        Corporate Actions,Data,Stocks,USD,2025-03-11,"2025-03-11, 20:25:00","XYZ(US0000000001) Spinoff 1 for 5 (ABC, ABC CORP, US0000000002)",2,0,0,0,
        Financial Instrument Information,Header,Asset Category,Symbol,Description,Conid,Security ID,Underlying,Listing Exch,Multiplier,Type,Code
        Financial Instrument Information,Data,Stocks,AAPL,APPLE INC,265598,US0378331005,AAPL,NASDAQ,1,COMMON,
        Financial Instrument Information,Data,Stocks,MSFT,MICROSOFT CORP,272093,US5949181045,MSFT,NASDAQ,1,COMMON,
        Financial Instrument Information,Data,Stocks,VUAA,VANGUARD S&P 500 UCITS ACC,511354210,IE00BFMXXD54,VUAA,LSEETF,1,ETF,
        """;

    /// <summary>Split 10:1 w okresie raportu: Open Positions po splicie, Mark-to-Market z ilością sprzed splitu (opcjonalnie).</summary>
    public static string SplitDuringPeriod(bool withMarkToMarket) => $"""
        Statement,Header,Field Name,Field Value
        Statement,Data,Title,Activity Statement
        Statement,Data,Period,"January 1, 2024 - December 31, 2024"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Account,U1112223
        Account Information,Data,Base Currency,USD
        Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
        Open Positions,Data,Summary,Stocks,USD,NVDA,1000,1,5,5000,134,134000,129000,
        {(withMarkToMarket ? """
        Mark-to-Market Performance Summary,Header,Asset Category,Symbol,Prior Quantity,Current Quantity,Prior Price,Current Price,Mark-to-Market P/L Position,Mark-to-Market P/L Transaction,Mark-to-Market P/L Commissions,Mark-to-Market P/L Other,Mark-to-Market P/L Total,Code
        Mark-to-Market Performance Summary,Data,Stocks,NVDA,100,1000,495.0000,134.0000,84500,0,0,0,84500,
        """ : string.Empty)}
        Corporate Actions,Header,Asset Category,Currency,Report Date,Date/Time,Description,Quantity,Proceeds,Value,Realized P/L,Code
        Corporate Actions,Data,Stocks,USD,2024-06-10,"2024-06-07, 20:25:00","NVDA(US67066G1040) Split 10 for 1 (NVDA, NVIDIA CORP, US67066G1040)",900,0,0,0,
        """;

    /// <summary>Spin-off z kosztem nowych akcji w Open Positions: koszt spółki macierzystej podany już po przeniesieniu części na nowe akcje.</summary>
    public const string SpinoffWithKnownChildCost = """
        Statement,Header,Field Name,Field Value
        Statement,Data,Title,Activity Statement
        Statement,Data,Period,"January 1, 2024 - December 31, 2024"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Account,U1112224
        Account Information,Data,Base Currency,USD
        Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
        Open Positions,Data,Summary,Stocks,USD,PRNT,20,1,80,1600,110,2200,600,
        Open Positions,Data,Summary,Stocks,USD,CHLD,5,1,80,400,90,450,50,
        Mark-to-Market Performance Summary,Header,Asset Category,Symbol,Prior Quantity,Current Quantity,Prior Price,Current Price,Mark-to-Market P/L Position,Mark-to-Market P/L Transaction,Mark-to-Market P/L Commissions,Mark-to-Market P/L Other,Mark-to-Market P/L Total,Code
        Mark-to-Market Performance Summary,Data,Stocks,PRNT,20,20,100.0000,110.0000,200,0,0,0,200,
        Corporate Actions,Header,Asset Category,Currency,Report Date,Date/Time,Description,Quantity,Proceeds,Value,Realized P/L,Code
        Corporate Actions,Data,Stocks,USD,2024-04-02,"2024-04-01, 20:25:00","PRNT(US0000000003) Spinoff 1 for 4 (CHLD, CHILD CORP, US0000000004)",5,0,0,0,
        """;

    /// <summary>
    /// Rok, w którym całe konto przeniesiono na inne (Inter-Company): bez Open Positions na koniec, stany początkowe tylko
    /// w Mark-to-Market Performance Summary, spin-off z ułamkiem sprzedanym przez IB i parą transakcji anulowanych.
    /// </summary>
    public const string TransferredAccount = """
        Statement,Header,Field Name,Field Value
        Statement,Data,Period,"January 1, 2024 - December 31, 2024"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Account,U7654321
        Account Information,Data,Base Currency,USD
        Net Asset Value,Header,Asset Class,Prior Total,Current Long,Current Short,Current Total,Change
        Net Asset Value,Data,Stock,2700,0,0,0,-2700
        Cash Report,Header,Currency Summary,Currency,Total,
        Cash Report,Data,Starting Cash,Base Currency Summary,10,
        Cash Report,Data,Starting Cash,USD,10,
        Mark-to-Market Performance Summary,Header,Asset Category,Symbol,Prior Quantity,Current Quantity,Prior Price,Current Price,Mark-to-Market P/L Position,Mark-to-Market P/L Transaction,Mark-to-Market P/L Commissions,Mark-to-Market P/L Other,Mark-to-Market P/L Total,Code
        Mark-to-Market Performance Summary,Data,Stocks,AAA,10,0,50.0000,--,100,0,0,0,100,
        Mark-to-Market Performance Summary,Data,Stocks,CHLD,0,0,--,--,0,0,0,0,0,
        Mark-to-Market Performance Summary,Data,Stocks,PRNT,22,0,100.0000,--,440,0,0,0,440,
        Mark-to-Market Performance Summary,Data,Total,,,,,,540,0,0,0,540,
        Mark-to-Market Performance Summary,Data,Forex,USD,10,0,1.0000,1.0000,0,0,0,0,0,
        Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
        Trades,Data,Order,Stocks,USD,AAA,"2024-03-01, 15:00:00",2,55,55,-110,-0.35,110.35,0,0,O
        Trades,Data,Order,Stocks,USD,CHLD,"2024-04-01, 20:25:00",-0.5,30,29,15,0,-15,0,0.5,LF;O
        Trades,Data,Order,Stocks,USD,CHLD,"2024-04-01, 20:25:00",0.5,30,28,-15,0,15,0,-1,Ca
        Trades,Data,Order,Stocks,USD,CHLD,"2024-04-01, 20:25:00",-0.5,28,28,14,0,-16,-2,0,C;LF
        Trades,Total,,Stocks,USD,,,,,,-96,-0.35,94.35,-2,0,
        Corporate Actions,Header,Asset Category,Currency,Report Date,Date/Time,Description,Quantity,Proceeds,Value,Realized P/L,Code
        Corporate Actions,Data,Stocks,USD,2024-04-02,"2024-04-01, 20:25:00","PRNT(US0000000003) Spinoff  1 for 4 (CHLD, CHILD CORP-W/I, US0000000004)",5.5,0,0,0,
        Corporate Actions,Data,Total,,,,,,0,0,0,
        Transfers,Header,Asset Category,Currency,Symbol,Date,Type,Direction,Xfer Company,Xfer Account,Qty,Xfer Price,Market Value,Realized P/L,Cash Amount,Code
        Transfers,Data,Stocks,USD,AAA,2024-10-17,Inter-Company,Out,--,U9999999,-12,--,-720.00,0.00,0.00,
        Transfers,Data,Stocks,USD,CHLD,2024-10-17,Inter-Company,Out,--,U9999999,-5,--,-150.00,0.00,0.00,
        Transfers,Data,Stocks,USD,PRNT,2024-10-17,Inter-Company,Out,--,U9999999,-22,--,"-2,640.00",0.00,0.00,
        Transfers,Data,Total,,,,,,,,,,-3510,0,0,
        Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
        Deposits & Withdrawals,Data,USD,2024-02-15,Electronic Fund Transfer,100
        Deposits & Withdrawals,Data,USD,2024-10-18,Internal (Transfer to U9999999),-13.65
        Deposits & Withdrawals,Data,Total,,,86.35
        Financial Instrument Information,Header,Asset Category,Symbol,Description,Conid,Security ID,Underlying,Listing Exch,Multiplier,Type,Code
        Financial Instrument Information,Data,Stocks,AAA,AAA CORP,1001,US0000000001,AAA,NYSE,1,COMMON,
        Financial Instrument Information,Data,Stocks,CHLD,CHILD CORP,1002,US0000000004,CHLD,NYSE,1,COMMON,
        Financial Instrument Information,Data,Stocks,PRNT,PARENT CO,1003,US0000000003,PRNT,NYSE,1,COMMON,
        """;

    /// <summary>
    /// Pierwszy rok konta: liczby z przecinkiem tysięcy („1,026”), wymiana z prowizją w USD i akcje przyznane przez IB
    /// (wiersz „Vesting” dotyczy akcji przyznanych rok wcześniej i nie zmienia ich liczby).
    /// </summary>
    public const string FirstYear = """
        Statement,Header,Field Name,Field Value
        Statement,Data,Period,"January 1, 2023 - December 31, 2023"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Account,U5550001
        Account Information,Data,Base Currency,USD
        Cash Report,Header,Currency Summary,Currency,Total,
        Cash Report,Data,Starting Cash,USD,0,
        Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Open,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
        Open Positions,Data,Summary,Stocks,USD,AAA,-,5,1,100,500,110,550,50,
        Open Positions,Data,Summary,Stocks,USD,IBKR,-,0.25,1,80,20,90,22.5,2.5,
        Open Positions,Data,Lot,Stocks,USD,IBKR,2023-05-02 (Vesting: 2024-05-02),0.25,,80,20,90,22.5,2.5,Un;ST
        Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
        Trades,Data,Order,Stocks,USD,AAA,"2023-03-01, 15:00:00",5,100,100,-500,0,500,0,0,O
        Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,,Proceeds,Comm in USD,,,MTM in USD,Code
        Trades,Data,Order,Forex,PLN,USD.PLN,"2023-02-16, 10:00:00","1,026",4.1,,"-4,206.6",-0.02,,,0,L
        Grant Activity,Header,Symbol,Report Date,Description,Award Date,Vesting Date,Quantity,Price,Value
        Grant Activity,Data,IBKR,2023-05-02,Stock Award Grant for Cash Deposit,2023-05-02,2024-05-02,0.25,80,20
        Grant Activity,Data,IBKR,2023-06-01,Stock Award Vesting,2022-06-01,2023-06-01,0.1,85,8.5
        Grant Activity,Data,Total,,,,,0.35,,28.5
        Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
        Deposits & Withdrawals,Data,USD,2023-02-15,Electronic Fund Transfer,"1,000"
        Deposits & Withdrawals,Data,PLN,2023-02-15,Electronic Fund Transfer,"4,206.6"
        Financial Instrument Information,Header,Asset Category,Symbol,Description,Conid,Security ID,Underlying,Listing Exch,Multiplier,Type,Code
        Financial Instrument Information,Data,Stocks,AAA,AAA CORP,1001,US0000000001,AAA,NYSE,1,COMMON,
        Financial Instrument Information,Data,Stocks,IBKR,INTERACTIVE BROKERS GRO-CL A,43645865,US45841N1072,IBKR,NASDAQ,1,COMMON,
        """;

    /// <summary>To samo konto dwa lata później (brak wyciągu za 2024): inne saldo i 3 szt. AAA więcej niż wynika z operacji.</summary>
    public const string ThirdYear = """
        Statement,Header,Field Name,Field Value
        Statement,Data,Period,"January 1, 2025 - December 31, 2025"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Account,U5550001
        Account Information,Data,Base Currency,USD
        Cash Report,Header,Currency Summary,Currency,Total,
        Cash Report,Data,Starting Cash,USD,200,
        Mark-to-Market Performance Summary,Header,Asset Category,Symbol,Prior Quantity,Current Quantity,Prior Price,Current Price,Mark-to-Market P/L Position,Mark-to-Market P/L Transaction,Mark-to-Market P/L Commissions,Mark-to-Market P/L Other,Mark-to-Market P/L Total,Code
        Mark-to-Market Performance Summary,Data,Stocks,AAA,8,8,120,125,40,0,0,0,40,
        Mark-to-Market Performance Summary,Data,Stocks,IBKR,0.25,0.25,95,100,1.25,0,0,0,1.25,
        Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Open,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
        Open Positions,Data,Summary,Stocks,USD,AAA,-,8,1,107.5,860,125,1000,140,
        Open Positions,Data,Summary,Stocks,USD,IBKR,-,0.25,1,90,22.5,100,25,2.5,
        Grant Activity,Header,Symbol,Report Date,Description,Award Date,Vesting Date,Quantity,Price,Value
        Grant Activity,Data,IBKR,2025-01-02,Stock Award Vesting,2023-05-02,2024-05-02,0.25,90,22.5
        Financial Instrument Information,Header,Asset Category,Symbol,Description,Conid,Security ID,Underlying,Listing Exch,Multiplier,Type,Code
        Financial Instrument Information,Data,Stocks,AAA,AAA CORP,1001,US0000000001,AAA,NYSE,1,COMMON,
        Financial Instrument Information,Data,Stocks,IBKR,INTERACTIVE BROKERS GRO-CL A,43645865,US45841N1072,IBKR,NASDAQ,1,COMMON,
        """;

    /// <summary>Konto docelowe przeniesienia z <see cref="TransferredAccount"/> - ten sam rok, przyjęcie papierów i gotówki.</summary>
    public const string ReceivingAccount = """
        Statement,Header,Field Name,Field Value
        Statement,Data,Period,"January 1, 2024 - December 31, 2024"
        Account Information,Header,Field Name,Field Value
        Account Information,Data,Account,U9999999
        Account Information,Data,Base Currency,USD
        Cash Report,Header,Currency Summary,Currency,Total,
        Cash Report,Data,Starting Cash,USD,0,
        Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
        Open Positions,Data,Summary,Stocks,USD,AAA,12,1,50.2,602.4,61,732,129.6,
        Open Positions,Data,Summary,Stocks,USD,CHLD,5,1,0,0,31,155,155,
        Open Positions,Data,Summary,Stocks,USD,PRNT,22,1,100,2200,121,2662,462,
        Transfers,Header,Asset Category,Currency,Symbol,Date,Type,Direction,Xfer Company,Xfer Account,Qty,Xfer Price,Market Value,Realized P/L,Cash Amount,Code
        Transfers,Data,Stocks,USD,AAA,2024-10-17,Inter-Company,In,--,U7654321,12,--,720.00,0.00,0.00,
        Transfers,Data,Stocks,USD,CHLD,2024-10-17,Inter-Company,In,--,U7654321,5,--,150.00,0.00,0.00,
        Transfers,Data,Stocks,USD,PRNT,2024-10-17,Inter-Company,In,--,U7654321,22,--,"2,640.00",0.00,0.00,
        Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
        Deposits & Withdrawals,Data,USD,2024-10-18,Internal (Transfer to U9999999),13.65
        Financial Instrument Information,Header,Asset Category,Symbol,Description,Conid,Security ID,Underlying,Listing Exch,Multiplier,Type,Code
        Financial Instrument Information,Data,Stocks,AAA,AAA CORP,1001,US0000000001,AAA,NYSE,1,COMMON,
        Financial Instrument Information,Data,Stocks,CHLD,CHILD CORP,1002,US0000000004,CHLD,NYSE,1,COMMON,
        Financial Instrument Information,Data,Stocks,PRNT,PARENT CO,1003,US0000000003,PRNT,NYSE,1,COMMON,
        """;
}

/// <summary>Historia transakcji i historia finansowa z eMaklera (CSV, Windows-1250) - dane syntetyczne.</summary>
public static class MBankSamples
{
    private static readonly System.Text.CompositeFormat PreambleFormat = System.Text.CompositeFormat.Parse(Preamble);

    private const string Preamble = """
        mBank S.A. Bankowość Detaliczna
        Skrytka Pocztowa 1000
        00-001 Łódź 1

        eMAKLER - {0}

        #Imię i nazwisko
        Jan Testowy

        #Nr rachunku mBM
        00012345

        #Nr rachunku powiązanego
        #

        Kryteria wyszukiwania
        #Data od
        01.01.2025
        #Data do
        31.03.2025

        """;

    public static readonly string Trades = string.Format(null, PreambleFormat, "Historia transakcji") + """
        Czas transakcji;Papier;Giełda;K/S;Liczba;Kurs;Waluta;Prowizja;Waluta;Wartość;Waluta
        03.03.2025 10:15:11;PZU;GPW;K;10;45,30;PLN;3,00;PLN;453,00;PLN
        19.03.2025 18:45:11;INTEL CORP;USA-NASDAQ;K;30;23,50;USD;31,82;PLN;2 750,00;PLN
        20.03.2025 09:05:00;PZU;GPW;S;5;47,10;PLN;3,00;PLN;235,50;PLN
        21.03.2025 09:05:00;CDPROJEKT;GPW;K;1;250,00;PLN;3,00;PLN;250,00;PLN
        """;

    public static readonly string Finance = string.Format(null, PreambleFormat, "Historia finansowa") + """
        Data;Opis;Kwota
        20.03.2025 12:04:39;WYC: 1 NOT: 2 ZLC: 3 PW: PLPZU0000011;232,50
        20.03.2025 10:00:00;Wypłata środków;-100,00
        19.03.2025 18:55:16;Podatek transakcyjny zagraniczny ID: 1                    ;-5,50
        19.03.2025 18:45:17;Odblokowanie środków pod zlecenie nr 1 (całkowita realizacja);201,66
        19.03.2025 18:44:15;Blokada środków pod zlecenie kupna nr 1;-2 983,48
        18.03.2025 10:00:00;Korekta nieznana;-2,00
        17.03.2025 10:00:00;Coś zupełnie nowego;1,00
        16.03.2025 10:00:00;Rozliczenie transakcji kupna;-456,00
        15.03.2025 10:00:00;Opłata za prowadzenie rachunku;-5,00
        10.03.2025 15:34:29;Dywidenda: DP: 2025-02-17 PLPZU0000011 (PZU);;48,00
        01.03.2025 17:43:17;Dywidenda: DP: 2025-02-01 GB0004544929 (IMPERIAL BRA);;46,84
        06.01.2025 17:40:17;ZASILENIE IKE                                        ;500,00
        05.01.2025 21:46:52;PRZELEW                                              ;2 000,00
        02.01.2025 09:00:00;Wpłata na rachunek;10 000,00
        """;

    /// <summary>Rachunek z kontraktem terminowym i akcjami z oferty publicznej (zapis „-IPO”, potem sprzedaż pod nazwą spółki).</summary>
    public static readonly string FuturesTrades = string.Format(null, PreambleFormat, "Historia transakcji") + """
        Czas transakcji;Papier;Giełda;K/S;Liczba;Kurs;Waluta;Prowizja;Waluta;Wartość;Waluta
        14.03.2025 12:00:00;ALLEGRO;WWA-GPW;S;10;40,00;PLN;3,00;PLN;400,00;PLN
        12.03.2025 10:00:00;FW20H2520;WWA-GPW;S;2;2 500,00;PKT;18,00;PLN;100 000,00;PLN
        11.03.2025 10:00:00;FW20H2520;WWA-GPW;K;1;2 480,00;PKT;9,00;PLN;49 600,00;PLN
        10.03.2025 10:00:00;FW20H2520;WWA-GPW;K;2;2 450,00;PKT;18,00;PLN;98 000,00;PLN
        05.03.2025 10:00:00;ALLEGRO-IPO;WWA-GPW;K;10;35,00;PLN;0,00;PLN;350,00;PLN
        """;

    /// <summary>Dzienne wyniki kontraktu - ostatni dzień to wygaśnięcie pozostałego kontraktu (bez transakcji zamknięcia).</summary>
    public static readonly string FuturesResults = string.Format(null, PreambleFormat, "Wyniki na kontraktach") + """
        Data;Portfel;ISIN;Papier;Zysk/Strata
        21.03.2025;01;PL0GF0099999;FW20H2520;800,00
        12.03.2025;01;PL0GF0099999;FW20H2520;400,00
        11.03.2025;01;PL0GF0099999;FW20H2520;600,00
        10.03.2025;01;PL0GF0099999;FW20H2520;1 000,00
        """;

    /// <summary>Seria czerwcowa (wygasa 20.06.2025) otwarta na koniec okresu eksportu: kupno 2, sprzedaż 1, jeden kontrakt zostaje.</summary>
    public static readonly string OpenFuturesTrades = string.Format(null, PreambleFormat, "Historia transakcji") + """
        Czas transakcji;Papier;Giełda;K/S;Liczba;Kurs;Waluta;Prowizja;Waluta;Wartość;Waluta
        19.03.2025 10:00:00;FW20M2520;WWA-GPW;S;1;2 650,00;PKT;9,00;PLN;53 000,00;PLN
        17.03.2025 10:00:00;FW20M2520;WWA-GPW;K;2;2 600,00;PKT;18,00;PLN;104 000,00;PLN
        """;

    /// <summary>Dzienne wyniki otwartej pozycji do ostatniej sesji okresu (31.03.2025) - niezrealizowane, seria nie wygasła.</summary>
    public static readonly string OpenFuturesResults = string.Format(null, PreambleFormat, "Wyniki na kontraktach") + """
        Data;Portfel;ISIN;Papier;Zysk/Strata
        31.03.2025;01;PL0GF0088888;FW20M2520;-200,00
        20.03.2025;01;PL0GF0088888;FW20M2520;-200,00
        19.03.2025;01;PL0GF0088888;FW20M2520;1 000,00
        18.03.2025;01;PL0GF0088888;FW20M2520;400,00
        17.03.2025;01;PL0GF0088888;FW20M2520;400,00
        """;

    /// <summary>Seria sierpniowa kontraktu walutowego - trzeci piątek (15.08.2025) to święto, więc ostatnia sesja serii to 14.08.2025.</summary>
    public static readonly string HolidayExpiryFuturesTrades = string.Format(null, PreambleFormat, "Historia transakcji").Replace("31.03.2025", "31.08.2025") + """
        Czas transakcji;Papier;Giełda;K/S;Liczba;Kurs;Waluta;Prowizja;Waluta;Wartość;Waluta
        01.08.2025 10:00:00;FUSDQ25;WWA-GPW;K;1;3,7000;PLN;5,00;PLN;37 000,00;PLN
        """;

    public static readonly string HolidayExpiryFuturesResults = string.Format(null, PreambleFormat, "Wyniki na kontraktach").Replace("31.03.2025", "31.08.2025") + """
        Data;Portfel;ISIN;Papier;Zysk/Strata
        14.08.2025;01;PL0GF0077777;FUSDQ25;-50,00
        01.08.2025;01;PL0GF0077777;FUSDQ25;100,00
        """;

    /// <summary>Starsze i rzadsze opisy historii finansowej (dywidenda zagraniczna netto, depozyt kontraktów, storno przelewu).</summary>
    public static readonly string FinanceVariants = string.Format(null, PreambleFormat, "Historia finansowa") + """
        Data;Opis;Kwota
        11.03.2025 14:00:00;K100 Dywid. 10 szt CP EXXON MOBI US30231G1022; brutto 1.00 USD/szt; USD/PLN 4.0000;34,00
        10.03.2025 13:00:01;Pobranie podatku od dywidendy, PW: PLTAURN00011;-19,00
        10.03.2025 13:00:00;Wyp. dywidendy, PLTAURN00011; DP: 2025-02-20;100,00
        09.03.2025 18:00:00;Uzupełnienie niedoboru DZ IP. NKK: 1, portfel: 01;-120,00
        09.03.2025 17:00:00;Odblok. środków wst. dep. pod zlecenie nr 7 (całkowita realizacja);2 500,00
        09.03.2025 16:00:00;Operacja zamykania zlecenia nr 8;300,00
        08.03.2025 12:10:00;Stornowanie (czerwone) operacji 9;50,00
        08.03.2025 12:00:00;Przelew z r-ku brokerskiego na bankowy - wolne środki;-50,00
        """;

    /// <summary>Kodowanie eksportu eMaklera (Windows-1250) dla polskich znaków użytych w danych testowych.</summary>
    public static byte[] Cp1250(string text)
    {
        const string pl = "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ";
        byte[] codes = [0xB9, 0xE6, 0xEA, 0xB3, 0xF1, 0xF3, 0x9C, 0x9F, 0xBF, 0xA5, 0xC6, 0xCA, 0xA3, 0xD1, 0xD3, 0x8C, 0x8F, 0xAF];
        return text.Select(c => pl.IndexOf(c) is var i and >= 0 ? codes[i] : (byte)c).ToArray();
    }

    public static IReadOnlyList<ImportFile> Files(string tradesName = "eMAKLER_historia_transakcji.csv") =>
        [new ImportFile(tradesName, Cp1250(Trades)), new ImportFile("eMAKLER_historia_finansowa.csv", Cp1250(Finance))];
}

/// <summary>Eksport transakcji Trade Republic (CSV) - dane syntetyczne w układzie kolumn aplikacji.</summary>
public static class TradeRepublicSamples
{
    public const string Header =
        "\"datetime\",\"date\",\"account_type\",\"category\",\"type\",\"asset_class\",\"name\",\"symbol\",\"shares\",\"price\",\"amount\",\"fee\",\"tax\",\"currency\",\"original_amount\",\"original_currency\",\"fx_rate\",\"description\",\"transaction_id\",\"counterparty_name\",\"counterparty_iban\",\"payment_reference\",\"mcc_code\"";

    public static readonly string First = Header + "\n" + """
        "2025-03-03T09:00:00.000Z","2025-03-03","DEFAULT","CASH","CUSTOMER_INPAYMENT","","Jan Testowy","","","","1000.000000","","","PLN","","","","Card Top up with ****0000","t-01","Jan Testowy","","",""
        "2025-03-03T10:30:00.000Z","2025-03-03","DEFAULT","TRADING","BUY","STOCK","Netflix","US64110L1061","2.0000000000","400.0000000000","-800.00","-1.00","","PLN","","","","Buy trade US64110L1061 NETFLIX INC., quantity: 2","t-02","","","",""
        "2025-03-04T11:00:00.000Z","2025-03-04","DEFAULT","CASH","STOCKPERK","STOCK","Netflix","US64110L1061","","","20.000000","","","PLN","","","","Stockperk","t-03","","","",""
        "2025-03-04T11:00:01.000Z","2025-03-04","DEFAULT","TRADING","BUY","STOCK","Netflix","US64110L1061","0.0500000000","400.0000000000","-20.00","","","PLN","","","","Buy trade US64110L1061 NETFLIX INC., quantity: 0.05","t-04","","","",""
        "2025-04-01T05:00:00.000Z","2025-04-01","DEFAULT","CASH","INTEREST_PAYMENT","","","","","","10.000000","","-1.90","PLN","","","","Interest payment for payout collection","t-05","","","",""
        "2025-04-10T12:00:00.000Z","2025-04-10","DEFAULT","TRADING","SELL","ETF","iShares Core MSCI World","IE00B4L5Y983","-1.0000000000","420.0000000000","420.00","-1.00","","PLN","","","","Sell trade IE00B4L5Y983, quantity: 1","t-06","","","",""
        "2025-04-15T12:00:00.000Z","2025-04-15","DEFAULT","CASH","DIVIDEND","STOCK","Netflix","US64110L1061","","","5.000000","","-0.75","PLN","","","","Dividend","t-07","","","",""
        "2025-04-20T08:00:00.000Z","2025-04-20","DEFAULT","CASH","VIBAN_TRANSFER_OUTBOUND","","Jan Testowy","","","","-100.000000","","","PLN","","","","Outgoing transfer for Jan Testowy","t-08","Jan Testowy","PL00000000000000000000000000","",""
        "2025-04-21T08:00:00.000Z","2025-04-21","DEFAULT","CASH","CARD_TRANSACTION","","Sklep","","","","-12.340000","","","PLN","","","","Sklep spożywczy","t-09","Sklep","","","5411"
        "2025-04-22T08:00:00.000Z","2025-04-22","DEFAULT","CASH","MYSTERY_EVENT","","","","","","1.000000","","","PLN","","","","?","t-10","","","",""
        """;

    /// <summary>Kolejny eksport: powtórzona operacja t-08 i nowa wpłata w EUR.</summary>
    public static readonly string Second = Header + "\n" + """
        "2025-04-20T08:00:00.000Z","2025-04-20","DEFAULT","CASH","VIBAN_TRANSFER_OUTBOUND","","Jan Testowy","","","","-100.000000","","","PLN","","","","Outgoing transfer for Jan Testowy","t-08","Jan Testowy","PL00000000000000000000000000","",""
        "2025-05-02T08:00:00.000Z","2025-05-02","DEFAULT","CASH","VIBAN_TRANSFER_INBOUND","","Jan Testowy","","","","250.000000","","","EUR","","","","Incoming transfer from Jan Testowy","t-11","Jan Testowy","","",""
        """;

    public static IReadOnlyList<ImportFile> Files() =>
        [new ImportFile("trade_republic.csv", System.Text.Encoding.UTF8.GetBytes(First))];
}

/// <summary>BOSSA: historia transakcji (UTF-8 z BOM) i historia finansowa (Windows-1250) - dane syntetyczne.</summary>
public static class BossaSamples
{
    public const string Trades = """
        Data;Walor;Rachunek;Waluta;Liczba;Strona;Cena;Wartość przed prowizją;Prowizja;Wartość po prowizji
        03.03.2025 10:15:00;iShares Core MSCI World UCITS ETF;IKE 555;PLN;10,00;K;400,00;4000,00;0,00;4000,00
        03.03.2025 10:20:00;iShares Core MSCI World UCITS ETF;IKE 555;PLN;1,00;K;400,00;400,00;0,00;400,00
        03.03.2025 10:20:00;iShares Core MSCI World UCITS ETF;IKE 555;PLN;1,00;K;400,00;400,00;0,00;400,00
        10.03.2025 11:00:00;KGHM;123;PLN;5,00;K;150,00;750,00;2,93;752,93
        20.03.2025 12:00:00;KGHM;123;PLN;2,00;S;160,00;320,00;1,25;318,75
        """;

    public const string Finance = """
        Data;Rachunek;Waluta;Tytuł operacji;Wartość
        01.03.2025;IKE 555;PLN;Przelew do DM BOŚ;5000,00
        03.03.2025;IKE 555;PLN;Rozliczenie transakcji kupna: iShares Core MSCI World UCITS ETF (IE00B4L5Y983) EUNL 10.000000 x 400.000000 PLN nr Z1;-4000,00
        03.03.2025;IKE 555;PLN;Rozliczenie transakcji kupna: iShares Core MSCI World UCITS ETF (IE00B4L5Y983) EUNL 1.000000 x 400.000000 PLN nr Z2;-400,00
        03.03.2025;IKE 555;PLN;Rozliczenie transakcji kupna: iShares Core MSCI World UCITS ETF (IE00B4L5Y983) EUNL 1.000000 x 400.000000 PLN nr Z2;-400,00
        05.03.2025;123;PLN;Przelew do DM BOŚ;1000,00
        12.03.2025;123;PLN;Rozliczenie transakcji kupna: KGHM POLSKA MIEDŹ SA (PLKGHM000017) KGH 5.000000 x 150.000000 PLN nr Z3;-752,93
        25.06.2025;IKE 555;PLN;Wypłata dywidendy PKNORLEN;52,80
        30.06.2025;123;PLN;Opłata za prowadzenie rachunku;-10,00
        01.07.2025;123;PLN;Podatek od dywidendy;-5,00
        02.07.2025;123;PLN;Coś nowego;1,00
        15.07.2025;123;PLN;Przelew z DM BOŚ;-200,00
        """;

    public static ImportFile TradesFile() =>
        new("bossa_hisPW.csv", [.. System.Text.Encoding.UTF8.GetPreamble(), .. System.Text.Encoding.UTF8.GetBytes(Trades)]);

    public static ImportFile FinanceFile() => new("bossa_financeHistory.csv", MBankSamples.Cp1250(Finance));

    public static IReadOnlyList<ImportFile> Files() => [TradesFile(), FinanceFile()];
}

/// <summary>Historia dyspozycji z obligacjeskarbowe.pl - dane syntetyczne (zakupy, zamiana ROS → EDO z wykupem, kupon COI).</summary>
public static class BondSamples
{
    public const string Csv = """
        DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
        2025-03-02;dyspozycja zakupu;EDO0335;111;3;10;1000;zrealizowana;
        2025-03-03;zakup papierów;EDO0335;111;3;10;1000;zrealizowana;
        2025-04-10;dyspozycja zakupu;COI0429;112;10;5;500;anulowana;
        2025-05-05;dyspozycja zakupu;ROD0537;113;5;20;2000;zrealizowana;
        2025-05-05;zakup papierów;ROD0537;113;5;20;2000;zrealizowana;
        2025-06-12;zamiana obligacji;ROS0625;0;20;0;3000;zrealizowana;
        2025-06-12;zamiana obligacji;ROS0625;0;20;30;3000;zrealizowana;
        2025-06-13;naliczenie wykupu na 2025-06-20;ROS0625;6;20;0;3000;zrealizowana;
        2025-06-13;wykup - odsetki;ROS0625;6;20;0;1000;zrealizowana;
        2025-06-20;zakup papierów - zamiana;ROS0625;0;20;0;3796,2;zrealizowana;
        2025-06-20;podatek;ROS0625;0;;0;-190;zrealizowana;
        2025-06-20;wypłata przelewem;ROS0625;0;;0;-13,8;zrealizowana;
        2025-06-20;zakup papierów;EDO0635;2000;20;38;3796,2;zrealizowana;
        2025-08-01;wypłata odsetek;COI0828;0;1;0;150;zrealizowana;
        2025-08-01;podatek;COI0828;0;;0;-28,5;zrealizowana;
        2025-09-09;tajemnicza operacja;EDO0335;0;;0;1;zrealizowana;
        """;

    /// <summary>
    /// Dwie partie COI z kuponami (naliczenie tydzień przed wypłatą) i przedterminowy wykup młodszej partii - odsetki i opłata w wierszach bez daty
    /// pod kwotą nominalną, jak w eksporcie; dane syntetyczne.
    /// </summary>
    public const string EarlyRedemptionCsv = """
        DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
        2023-05-04;dyspozycja zakupu;COI0527;301;4;20;2000;zrealizowana;
        2023-05-04;zakup papierów;COI0527;301;4;20;2000;zrealizowana;
        2023-05-18;dyspozycja zakupu;COI0527;302;19;10;1000;zrealizowana;
        2023-05-19;zakup papierów;COI0527;302;19;10;1000;zrealizowana;
        2024-04-27;naliczenie odsetek na 2024-05-04;COI0527;0;4;0;140;zrealizowana;
        2024-05-04;podatek;COI0527;0;;0;-26,6;zrealizowana;
        2024-05-04;wypłata przelewem;COI0527;0;;0;-113,4;zrealizowana;
        2024-05-12;naliczenie odsetek na 2024-05-19;COI0527;0;19;0;70;zrealizowana;
        2024-05-19;podatek;COI0527;0;;0;-13,3;zrealizowana;
        2024-05-19;wypłata przelewem;COI0527;0;;0;-56,7;zrealizowana;
        2024-06-03;dyspozycja przedterminowego wykupu;COI0527;0;19;10;0;zrealizowana;
        2024-06-12;przedterminowy wykup;COI0527;0;19;0;1000;zrealizowana;
        ;odsetki;COI0527;0;;0;4,5;zrealizowana;
        ;opłata za przedterminowy wykup;COI0527;0;;0;-7;zrealizowana;
        2024-06-12;wypłata przelewem;COI0527;0;;0;-997,5;zrealizowana;
        """;

    /// <summary>Te same dyspozycje jako arkusz (liczby jako liczby, daty jako tekst - jak w eksporcie).</summary>
    public static byte[] Xlsx(string csv = Csv)
    {
        var rows = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(';')).ToList();
        object?[][] cells = rows.Select((r, i) => r.Select((c, j) => i > 0 && j is 3 or 4 or 5 or 6 && c.Length > 0
            ? (object?)decimal.Parse(c.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture)
            : c.Length > 0 ? c : null).ToArray()).ToArray();
        return TestSupport.XlsxBuilder.Build(("Historia dyspozycji", cells));
    }
}

