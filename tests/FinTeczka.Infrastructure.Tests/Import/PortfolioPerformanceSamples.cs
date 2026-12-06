namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>
/// Ręcznie przygotowane pliki Portfolio Performance (XStream). Kwoty × 100, liczba akcji × 1e8, ceny "v" × 1e8.
/// </summary>
internal static class PortfolioPerformanceSamples
{
    /// <summary>
    /// Starszy zapis: referencje jako względne ścieżki XPath. Portfel jest zapisany "w miejscu" przy pierwszym
    /// wystąpieniu (crossEntry zakupu na koncie gotówkowym), dalej wyłącznie odwołania.
    /// <list type="bullet">
    /// <item>konto "mBank PLN" (konto referencyjne portfela "mBank eMakler"): wpłata, kupno AAPL (forex USD), sprzedaż AAPL (forex), dywidenda z podatkiem, przelew do konta EUR,</item>
    /// <item>konto "Revolut EUR" (samodzielne): przyjęcie przelewu, odsetki,</item>
    /// <item>portfel: przyjęcie (DELIVERY_INBOUND) 10 szt. ETF EUNL.</item>
    /// </list>
    /// </summary>
    public const string XPathStyle = """
        <?xml version="1.0" encoding="UTF-8"?>
        <client>
          <version>66</version>
          <baseCurrency>PLN</baseCurrency>
          <securities>
            <security>
              <uuid>sec-aapl</uuid>
              <name>Apple Inc.</name>
              <currencyCode>USD</currencyCode>
              <isin>US0378331005</isin>
              <tickerSymbol>AAPL</tickerSymbol>
              <feed>YAHOO</feed>
              <prices>
                <price t="2024-03-01" v="17950000000"/>
                <price t="2024-03-04" v="17500000000"/>
              </prices>
              <isRetired>false</isRetired>
            </security>
            <security>
              <uuid>sec-eunl</uuid>
              <name>iShares Core MSCI World UCITS ETF</name>
              <currencyCode>EUR</currencyCode>
              <isin>IE00B4L5Y983</isin>
              <tickerSymbol>EUNL.DE</tickerSymbol>
              <feed>YAHOO</feed>
              <prices/>
              <isRetired>false</isRetired>
            </security>
          </securities>
          <watchlists/>
          <accounts>
            <account>
              <uuid>acc-pln</uuid>
              <name>mBank PLN</name>
              <currencyCode>PLN</currencyCode>
              <isRetired>false</isRetired>
              <transactions>
                <account-transaction>
                  <uuid>t-dep</uuid>
                  <date>2024-02-01T00:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>1000000</amount>
                  <shares>0</shares>
                  <type>DEPOSIT</type>
                </account-transaction>
                <account-transaction>
                  <uuid>t-buy</uuid>
                  <date>2024-03-01T15:30</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>401000</amount>
                  <security reference="../../../../../securities/security"/>
                  <crossEntry class="buysell">
                    <portfolio>
                      <uuid>port-1</uuid>
                      <name>mBank eMakler</name>
                      <isRetired>false</isRetired>
                      <referenceAccount reference="../../../../.."/>
                      <transactions>
                        <portfolio-transaction>
                          <uuid>p-buy</uuid>
                          <date>2024-03-01T15:30</date>
                          <currencyCode>PLN</currencyCode>
                          <amount>401000</amount>
                          <security reference="../../../../../../../../../securities/security"/>
                          <crossEntry class="buysell" reference="../../../.."/>
                          <shares>500000000</shares>
                          <note>Pierwszy zakup</note>
                          <units>
                            <unit type="GROSS_VALUE">
                              <amount currency="PLN" amount="400000"/>
                              <forex currency="USD" amount="100000"/>
                              <exchangeRate>4.0000</exchangeRate>
                            </unit>
                            <unit type="FEE">
                              <amount currency="PLN" amount="1000"/>
                            </unit>
                          </units>
                          <type>BUY</type>
                        </portfolio-transaction>
                        <portfolio-transaction>
                          <uuid>p-sell</uuid>
                          <date>2024-04-02T16:00</date>
                          <currencyCode>PLN</currencyCode>
                          <amount>163300</amount>
                          <security reference="../../../../../../../../../securities/security"/>
                          <crossEntry class="buysell" reference="../../../../../../account-transaction[3]/crossEntry"/>
                          <shares>200000000</shares>
                          <units>
                            <unit type="GROSS_VALUE">
                              <amount currency="PLN" amount="163800"/>
                              <forex currency="USD" amount="42000"/>
                              <exchangeRate>3.9000</exchangeRate>
                            </unit>
                            <unit type="FEE">
                              <amount currency="PLN" amount="500"/>
                            </unit>
                          </units>
                          <type>SELL</type>
                        </portfolio-transaction>
                        <portfolio-transaction>
                          <uuid>p-deliv</uuid>
                          <date>2024-02-15T00:00</date>
                          <currencyCode>EUR</currencyCode>
                          <amount>100000</amount>
                          <security reference="../../../../../../../../../securities/security[2]"/>
                          <shares>1000000000</shares>
                          <type>DELIVERY_INBOUND</type>
                        </portfolio-transaction>
                      </transactions>
                    </portfolio>
                    <portfolioTransaction reference="../portfolio/transactions/portfolio-transaction"/>
                    <account reference="../../../.."/>
                    <accountTransaction reference="../.."/>
                  </crossEntry>
                  <shares>0</shares>
                  <type>BUY</type>
                </account-transaction>
                <account-transaction>
                  <uuid>t-sell</uuid>
                  <date>2024-04-02T16:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>163300</amount>
                  <security reference="../../../../../securities/security"/>
                  <crossEntry class="buysell">
                    <portfolio reference="../../../account-transaction[2]/crossEntry/portfolio"/>
                    <portfolioTransaction reference="../../../account-transaction[2]/crossEntry/portfolio/transactions/portfolio-transaction[2]"/>
                    <account reference="../../../.."/>
                    <accountTransaction reference="../.."/>
                  </crossEntry>
                  <shares>0</shares>
                  <type>SELL</type>
                </account-transaction>
                <account-transaction>
                  <uuid>t-div</uuid>
                  <date>2024-05-16T00:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>1020</amount>
                  <security reference="../../../../../securities/security"/>
                  <shares>300000000</shares>
                  <units>
                    <unit type="TAX">
                      <amount currency="PLN" amount="180"/>
                    </unit>
                  </units>
                  <type>DIVIDENDS</type>
                </account-transaction>
                <account-transaction>
                  <uuid>t-trf-out</uuid>
                  <date>2024-06-03T00:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>200000</amount>
                  <crossEntry class="account-transfer">
                    <transactionFrom reference="../.."/>
                    <accountFrom reference="../../../.."/>
                    <transactionTo>
                      <uuid>t-trf-in</uuid>
                      <date>2024-06-03T00:00</date>
                      <currencyCode>EUR</currencyCode>
                      <amount>46512</amount>
                      <crossEntry class="account-transfer" reference="../.."/>
                      <shares>0</shares>
                      <type>TRANSFER_IN</type>
                    </transactionTo>
                    <accountTo reference="../../../../../account[2]"/>
                  </crossEntry>
                  <shares>0</shares>
                  <type>TRANSFER_OUT</type>
                </account-transaction>
              </transactions>
            </account>
            <account>
              <uuid>acc-eur</uuid>
              <name>Revolut EUR</name>
              <currencyCode>EUR</currencyCode>
              <isRetired>false</isRetired>
              <transactions>
                <account-transaction reference="../../../account/transactions/account-transaction[5]/crossEntry/transactionTo"/>
                <account-transaction>
                  <uuid>t-int</uuid>
                  <date>2024-06-30T00:00</date>
                  <currencyCode>EUR</currencyCode>
                  <amount>150</amount>
                  <shares>0</shares>
                  <type>INTEREST</type>
                </account-transaction>
              </transactions>
            </account>
          </accounts>
          <portfolios>
            <portfolio reference="../../accounts/account/transactions/account-transaction[2]/crossEntry/portfolio"/>
          </portfolios>
          <plans/>
          <taxonomies/>
          <dashboards/>
          <properties/>
          <settings/>
        </client>
        """;

    /// <summary>
    /// Nowszy zapis: każdy element ma atrybut id, odwołania to reference="numer".
    /// <list type="bullet">
    /// <item>konto "XTB PLN" (referencyjne dla portfela "XTB Akcje"): wpłata, kupno MSFT (forex), sprzedaż CDR (bez jednostek GROSS_VALUE), dywidenda MSFT (GROSS_VALUE + TAX), przelew na "Lokata PLN",</item>
    /// <item>konto "Lokata PLN" (samodzielne): przyjęcie przelewu,</item>
    /// <item>portfel: przyjęcie 20 szt. CDR,</item>
    /// <item>papier bez tickera (obligacja korporacyjna wyceniana ręcznie) z notowaniami.</item>
    /// </list>
    /// </summary>
    public const string IdReferenceStyle = """
        <?xml version="1.0" encoding="UTF-8"?>
        <client id="1">
          <version>66</version>
          <baseCurrency>PLN</baseCurrency>
          <securities id="2">
            <security id="3">
              <uuid>sec-msft</uuid>
              <name>Microsoft Corp.</name>
              <currencyCode>USD</currencyCode>
              <isin>US5949181045</isin>
              <tickerSymbol>MSFT</tickerSymbol>
              <feed>YAHOO</feed>
              <prices id="4">
                <price t="2024-05-02" v="40000000000"/>
              </prices>
            </security>
            <security id="5">
              <uuid>sec-cdr</uuid>
              <name>CD Projekt SA</name>
              <currencyCode>PLN</currencyCode>
              <isin>PLOPTTC00011</isin>
              <tickerSymbol>CDR.WA</tickerSymbol>
              <feed>YAHOO</feed>
              <prices id="6"/>
            </security>
            <security id="7">
              <uuid>sec-bond</uuid>
              <name>Obligacje PKN0727</name>
              <currencyCode>PLN</currencyCode>
              <isin>PLPKN0000123</isin>
              <feed>MANUAL</feed>
              <prices id="8">
                <price t="2024-05-31" v="10150000000"/>
              </prices>
            </security>
          </securities>
          <accounts id="10">
            <account id="11">
              <uuid>acc-xtb</uuid>
              <name>XTB PLN</name>
              <currencyCode>PLN</currencyCode>
              <isRetired>false</isRetired>
              <transactions id="12">
                <account-transaction id="13">
                  <uuid>t-dep2</uuid>
                  <date>2024-04-01T09:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>500000</amount>
                  <shares>0</shares>
                  <type>DEPOSIT</type>
                </account-transaction>
                <account-transaction id="14">
                  <uuid>t-buy2</uuid>
                  <date>2024-05-02T15:45</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>487944</amount>
                  <security reference="3"/>
                  <crossEntry class="buysell" id="15">
                    <portfolio id="16">
                      <uuid>port-xtb</uuid>
                      <name>XTB Akcje</name>
                      <isRetired>false</isRetired>
                      <referenceAccount reference="11"/>
                      <transactions id="17">
                        <portfolio-transaction id="18">
                          <uuid>p-buy2</uuid>
                          <date>2024-05-02T15:45</date>
                          <currencyCode>PLN</currencyCode>
                          <amount>487944</amount>
                          <security reference="3"/>
                          <crossEntry class="buysell" reference="15"/>
                          <shares>300000000</shares>
                          <units id="19">
                            <unit type="GROSS_VALUE" id="20">
                              <amount currency="PLN" amount="486000"/>
                              <forex currency="USD" amount="120000"/>
                              <exchangeRate>4.0500</exchangeRate>
                            </unit>
                            <unit type="FEE" id="21">
                              <amount currency="PLN" amount="1944"/>
                            </unit>
                          </units>
                          <type>BUY</type>
                        </portfolio-transaction>
                        <portfolio-transaction id="22">
                          <uuid>p-sell2</uuid>
                          <date>2024-05-20T11:00</date>
                          <currencyCode>PLN</currencyCode>
                          <amount>64700</amount>
                          <security reference="5"/>
                          <crossEntry class="buysell" reference="31"/>
                          <shares>500000000</shares>
                          <units id="23">
                            <unit type="FEE" id="24">
                              <amount currency="PLN" amount="300"/>
                            </unit>
                          </units>
                          <type>SELL</type>
                        </portfolio-transaction>
                        <portfolio-transaction id="25">
                          <uuid>p-deliv2</uuid>
                          <date>2024-04-02T00:00</date>
                          <currencyCode>PLN</currencyCode>
                          <amount>240000</amount>
                          <security reference="5"/>
                          <shares>2000000000</shares>
                          <type>DELIVERY_INBOUND</type>
                        </portfolio-transaction>
                      </transactions>
                    </portfolio>
                    <portfolioTransaction reference="18"/>
                    <account reference="11"/>
                    <accountTransaction reference="14"/>
                  </crossEntry>
                  <shares>0</shares>
                  <type>BUY</type>
                </account-transaction>
                <account-transaction id="30">
                  <uuid>t-sell2</uuid>
                  <date>2024-05-20T11:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>64700</amount>
                  <security reference="5"/>
                  <crossEntry class="buysell" id="31">
                    <portfolio reference="16"/>
                    <portfolioTransaction reference="22"/>
                    <account reference="11"/>
                    <accountTransaction reference="30"/>
                  </crossEntry>
                  <shares>0</shares>
                  <type>SELL</type>
                </account-transaction>
                <account-transaction id="40">
                  <uuid>t-div2</uuid>
                  <date>2024-06-13T00:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>3400</amount>
                  <security reference="3"/>
                  <shares>300000000</shares>
                  <units id="41">
                    <unit type="GROSS_VALUE" id="42">
                      <amount currency="PLN" amount="4000"/>
                      <forex currency="USD" amount="1000"/>
                      <exchangeRate>4.0000</exchangeRate>
                    </unit>
                    <unit type="TAX" id="43">
                      <amount currency="PLN" amount="600"/>
                    </unit>
                  </units>
                  <type>DIVIDENDS</type>
                </account-transaction>
                <account-transaction id="50">
                  <uuid>t-trf2</uuid>
                  <date>2024-06-20T00:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>100000</amount>
                  <note>Na lokatę</note>
                  <crossEntry class="account-transfer" id="51">
                    <transactionFrom reference="50"/>
                    <accountFrom reference="11"/>
                    <transactionTo id="52">
                      <uuid>t-trf2-in</uuid>
                      <date>2024-06-20T00:00</date>
                      <currencyCode>PLN</currencyCode>
                      <amount>100000</amount>
                      <crossEntry class="account-transfer" reference="51"/>
                      <shares>0</shares>
                      <type>TRANSFER_IN</type>
                    </transactionTo>
                    <accountTo reference="60"/>
                  </crossEntry>
                  <shares>0</shares>
                  <type>TRANSFER_OUT</type>
                </account-transaction>
              </transactions>
            </account>
            <account id="60">
              <uuid>acc-lokata</uuid>
              <name>Lokata PLN</name>
              <currencyCode>PLN</currencyCode>
              <isRetired>false</isRetired>
              <transactions id="61">
                <account-transaction reference="52"/>
              </transactions>
            </account>
          </accounts>
          <portfolios id="70">
            <portfolio reference="16"/>
          </portfolios>
        </client>
        """;

    /// <summary>
    /// Portfel złotowy z papierem w USD: przyjęcie (DELIVERY_INBOUND) 10 szt. AAPL zapisane w walucie konta referencyjnego -
    /// 7000 zł (jednostka GROSS_VALUE z forex 1750 USD, kurs 4,00) i 20 zł prowizji, bez rachunku pieniężnego.
    /// </summary>
    public const string DeliveryInReferenceCurrency = """
        <?xml version="1.0" encoding="UTF-8"?>
        <client id="1">
          <version>66</version>
          <baseCurrency>PLN</baseCurrency>
          <securities id="2">
            <security id="3">
              <uuid>sec-aapl</uuid>
              <name>Apple Inc.</name>
              <currencyCode>USD</currencyCode>
              <isin>US0378331005</isin>
              <tickerSymbol>AAPL</tickerSymbol>
              <feed>YAHOO</feed>
              <prices id="4"/>
            </security>
          </securities>
          <accounts id="10">
            <account id="11">
              <uuid>acc-pln</uuid>
              <name>mBank PLN</name>
              <currencyCode>PLN</currencyCode>
              <isRetired>false</isRetired>
              <transactions id="12"/>
            </account>
          </accounts>
          <portfolios id="20">
            <portfolio id="21">
              <uuid>port-1</uuid>
              <name>mBank eMakler</name>
              <isRetired>false</isRetired>
              <referenceAccount reference="11"/>
              <transactions id="22">
                <portfolio-transaction id="23">
                  <uuid>p-deliv</uuid>
                  <date>2024-03-04T00:00</date>
                  <currencyCode>PLN</currencyCode>
                  <amount>702000</amount>
                  <security reference="3"/>
                  <shares>1000000000</shares>
                  <units id="24">
                    <unit type="GROSS_VALUE" id="25">
                      <amount currency="PLN" amount="700000"/>
                      <forex currency="USD" amount="175000"/>
                      <exchangeRate>4.0000</exchangeRate>
                    </unit>
                    <unit type="FEE" id="26">
                      <amount currency="PLN" amount="2000"/>
                    </unit>
                  </units>
                  <type>DELIVERY_INBOUND</type>
                </portfolio-transaction>
              </transactions>
            </portfolio>
          </portfolios>
        </client>
        """;

    /// <summary>Ten sam plik z operacją na obligacji (papier bez operacji import pomija).</summary>
    public static string IdReferenceStyleWithBondDividend => IdReferenceStyle.Replace("<account-transaction id=\"50\">", """
        <account-transaction id="90">
          <uuid>t-bond</uuid>
          <date>2024-05-31T00:00</date>
          <currencyCode>PLN</currencyCode>
          <amount>500</amount>
          <security reference="7"/>
          <type>DIVIDENDS</type>
        </account-transaction>
        <account-transaction id="50">
        """, StringComparison.Ordinal);

    /// <summary>Plik ze starej wersji PP (version &lt; 51): ceny zapisane z dokładnością 1e4 zamiast 1e8.</summary>
    public const string OldVersionPricesOnly = """
        <client>
          <version>40</version>
          <securities>
            <security>
              <uuid>sec-old</uuid>
              <name>Old Corp</name>
              <currencyCode>USD</currencyCode>
              <tickerSymbol>OLD</tickerSymbol>
              <prices>
                <price t="2015-01-02" v="1795000"/>
              </prices>
            </security>
          </securities>
          <accounts/>
          <portfolios/>
        </client>
        """;
}
