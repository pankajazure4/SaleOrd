using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SalesPush.SyncAgent.Models;

namespace SalesPush.SyncAgent.Services;

// Talks to Tally's local XML HTTP gateway. Ported from SaleOrd.SyncAgent's
// TallyService — same XML plumbing (invalid-char stripping, UDF namespace
// fix, parsing helpers) — but trimmed down to just what a Sales Invoice
// push needs: no master sync, no voucher-inventory history, no invoice
// look-up/matching, since this agent pushes a finished invoice directly
// rather than a Sales Order that later gets converted in Tally.
public class TallyService
{
    private readonly HttpClient _http;
    private readonly AgentLogger _logger;

    public TallyService(HttpClient http, AgentLogger logger)
    {
        _http = http;
        _logger = logger;
    }

    private async Task<XDocument?> PostXmlAsync(string url, string xml)
    {
        try
        {
            var content = new StringContent(xml, Encoding.UTF8, "application/xml");
            var response = await _http.PostAsync(url, content);
            var body = await response.Content.ReadAsStringAsync();
            return XDocument.Parse(DeclareUdfNamespace(StripInvalidXmlChars(body)));
        }
        catch (Exception ex)
        {
            _logger.Error($"Tally XML request failed for {url}", ex);
            return null;
        }
    }

    public async Task<(bool Reachable, List<string> OpenCompanies)> CheckStatusAsync(string tallyUrl)
    {
        try
        {
            var xml = "<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Collection</TYPE><ID>List of Companies</ID></HEADER><BODY><DESC><STATICVARIABLES><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT></STATICVARIABLES></DESC></BODY></ENVELOPE>";
            var content = new StringContent(xml, Encoding.UTF8, "application/xml");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await _http.PostAsync(tallyUrl, content, cts.Token);
            if (!response.IsSuccessStatusCode) return (false, new());

            var body = await response.Content.ReadAsStringAsync();
            var doc  = XDocument.Parse(body);
            var companies = doc.Descendants("COMPANY")
                .Select(c => c.Attribute("NAME")?.Value ?? c.Element("NAME")?.Value ?? "")
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();
            return (true, companies);
        }
        catch { return (false, new()); }
    }

    // Guards against re-pushing a sale that's already in Tally — e.g. a
    // prior cycle's push actually succeeded but the API's "mark as synced"
    // callback failed (network blip, API-side error), so pending-orders
    // keeps handing back the same invoice forever. Pushing it again risks
    // a duplicate voucher or a Tally exception on the reused REMOTEID.
    // Matched on VoucherTypeName + VoucherNumber — now that
    // PushSalesInvoiceAsync sets VOUCHERNUMBER = invoice.InvoiceNo
    // explicitly (2026-09-03, per client request, rather than leaving it
    // to Tally's auto-numbering), this can filter on VoucherNumber same as
    // LoheBgService's proven-working exists-check, instead of the earlier
    // Reference-based filter (2026-09-03 test: matched a "voucher" with
    // every field blank — a $Reference filter that likely wasn't actually
    // being applied by Tally; switched to VoucherNumber to fix that).
    public async Task<bool> VoucherExistsAsync(string tallyUrl, string companyName, string voucherTypeName, string voucherNumber)
    {
        if (string.IsNullOrWhiteSpace(voucherNumber)) return false;

        var fetchXml = $@"<ENVELOPE>
  <HEADER>
    <VERSION>1</VERSION>
    <TALLYREQUEST>EXPORT</TALLYREQUEST>
    <TYPE>COLLECTION</TYPE>
    <ID>SalesPushVoucherExistsCheck</ID>
  </HEADER>
  <BODY>
    <DESC>
      <STATICVARIABLES>
        <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
        <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
      </STATICVARIABLES>
      <TDL>
        <TDLMESSAGE>
          <COLLECTION NAME=""SalesPushVoucherExistsCheck"" ISINITIALIZE=""Yes"">
            <TYPE>Voucher</TYPE>
            <FETCH>Date, VoucherNumber, VoucherTypeName, Reference, MasterId</FETCH>
            <FILTERS>TypeFilter, NumberFilter</FILTERS>
          </COLLECTION>
          <SYSTEM TYPE=""Formulae"" NAME=""TypeFilter"">
            $VoucherTypeName = ""{Escape(voucherTypeName)}""
          </SYSTEM>
          <SYSTEM TYPE=""Formulae"" NAME=""NumberFilter"">
            $VoucherNumber = ""{Escape(voucherNumber)}""
          </SYSTEM>
        </TDLMESSAGE>
      </TDL>
    </DESC>
  </BODY>
</ENVELOPE>";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var content = new StringContent(fetchXml, Encoding.UTF8, "application/xml");
            var response = await _http.PostAsync(tallyUrl, content, cts.Token);
            // Inconclusive on any failure — never block a genuine push on a
            // guess; only skip when Tally positively confirms the voucher
            // is already there.
            if (!response.IsSuccessStatusCode)
            {
                _logger.Warn($"VoucherExistsAsync: HTTP {(int)response.StatusCode} for VoucherNumber='{voucherNumber}' — treating as not-found.");
                return false;
            }

            var raw = await response.Content.ReadAsStringAsync();
            var doc = XDocument.Parse(DeclareUdfNamespace(StripInvalidXmlChars(raw)));
            var vouchers = doc.Descendants("VOUCHER").ToList();

            // Diagnostic while this guard is still being validated
            // (2026-09-03, switched from a Reference filter that matched a
            // blank-fields "voucher" — likely never actually applied by
            // Tally) — dumps every matched voucher's own VoucherNumber/
            // Reference so a bad match is obvious from the log.
            _logger.Info($"VoucherExistsAsync: Type='{voucherTypeName}' VoucherNumber='{voucherNumber}' -> {vouchers.Count} voucher(s) matched.");
            foreach (var v in vouchers.Take(10))
            {
                var vNo = v.Element("VOUCHERNUMBER")?.Value ?? "";
                var vRef = v.Element("REFERENCE")?.Value ?? "";
                var vDate = v.Element("DATE")?.Value ?? "";
                _logger.Info($"    matched voucher: Number='{vNo}' Reference='{vRef}' Date='{vDate}'");
            }

            return vouchers.Count > 0;
        }
        catch (Exception ex)
        {
            _logger.Warn($"VoucherExistsAsync failed for VoucherNumber='{voucherNumber}': {ex.Message} — treating as not-found.");
            return false;
        }
    }

    // Pushes one SaleInvoice into Tally as a Sales Invoice voucher (ISINVOICE
    // = Yes, unlike SaleOrd.SyncAgent's Sales Order push). Always
    // ACTION="Create" — this agent has no local record of what it already
    // pushed (no local DB), and the contract has no notion of "this is a
    // correction, Alter the existing voucher" yet. If a push fails partway
    // (e.g. network drops after Tally already created the voucher but
    // before we read the response), the next cycle will try to Create the
    // same REMOTEID again — Tally's own duplicate-REMOTEID handling is what
    // guards against that today; revisit if that turns out not to be enough
    // once real usage/the voucher XML sample is in.
    //
    // Ledger/tax lines and item sales-ledger splits are entirely generic —
    // built from invoice.LedgerEntries and item.AccountingAllocations
    // rather than named fields, so nothing here is India/GST- or UAE/VAT-
    // specific. The party/registration block was reconciled against two
    // real exported "Sales AY TAX" (UAE VAT) vouchers — see field-by-field
    // notes inline below.
    public async Task<(bool Success, string Message)> PushSalesInvoiceAsync(
        string tallyUrl, SaleInvoice invoice, string companyName,
        string defaultVoucherType  = "Sales",
        string defaultBatchName   = "Primary Batch",
        string defaultVoucherClass = "",
        bool   isOptional         = true)
    {
        var xml = BuildVoucherXml(invoice, companyName, defaultVoucherType, defaultBatchName, defaultVoucherClass, isOptional);

        // Full request XML logged unconditionally while diagnosing pushes
        // that fail with no LINEERROR (a bare ERRORS=1) — the request is
        // the other half of that picture and the log has no other record
        // of exactly what was sent for a given invoice.
        _logger.Info($"Tally request for {invoice.InvoiceNo}:\n{xml}");

        var doc = await PostXmlAsync(tallyUrl, xml);
        if (doc == null) return (false, "Could not connect to Tally");

        var rawResponse = doc.ToString();
        _logger.Info($"Tally response for {invoice.InvoiceNo}:\n{rawResponse}");

        var lineError = doc.Descendants("LINEERROR").FirstOrDefault()?.Value;
        if (!string.IsNullOrEmpty(lineError)) return (false, lineError);

        if (doc.Descendants("CREATED").FirstOrDefault()?.Value == "1") return (true, "Synced");
        if (doc.Descendants("ALTERED").FirstOrDefault()?.Value == "1") return (true, "Updated");

        // ERRORS>0 with no LINEERROR — Tally rejected the whole import
        // without per-line detail. Seen so far on a retried push of an
        // invoice/REMOTEID that already failed once before (this agent
        // has no local DB, so it can't tell a genuinely-new invoice from
        // one the API is still returning because ReportPushResultAsync is
        // currently disabled — see SyncOrchestrator). The full request/
        // response above are the only way to tell that apart from a new
        // structural XML problem until that's confirmed either way.
        return (false, rawResponse.Length > 500 ? rawResponse[..500] + "…" : rawResponse);
    }

    // Pulled out of PushSalesInvoiceAsync as its own method so it can be
    // called on its own (no Tally connection needed) to produce a real,
    // code-path-verified XML file for manual "Import Data" testing in
    // Tally — exactly how the diagnostic one-off script does it.
    public static string BuildVoucherXml(
        SaleInvoice invoice, string companyName,
        string defaultVoucherType  = "Sales",
        string defaultBatchName   = "Primary Batch",
        string defaultVoucherClass = "",
        bool   isOptional         = true)
    {
        var dateStr     = invoice.InvoiceDate.ToString("yyyyMMdd");
        var voucherType = string.IsNullOrWhiteSpace(invoice.VoucherType) ? defaultVoucherType : invoice.VoucherType;
        var narration   = string.IsNullOrWhiteSpace(invoice.EnteredBy)
            ? $"Ref: {invoice.InvoiceNo}"
            : $"Ref: {invoice.InvoiceNo} | Entered by {invoice.EnteredBy}";
        var remoteId    = $"salespush{invoice.SaleInvoiceId:D7}";

        var itemsXml = new StringBuilder();
        foreach (var item in invoice.Items)
        {
            // 3 decimal places, not 2 — confirmed against real exports:
            // every RATE/AMOUNT in both sample vouchers (and the original
            // contract JSON) is 3-decimal ("6.400/Kg", "640.000"), not 2.
            var rateStr    = $"{item.Rate:F3}/{item.Unit}";
            // Trimmed, not fixed-3-decimal — a real Tally export of a
            // pushed voucher shows whole-number quantities as plain "2",
            // never "2.000". "0.###" matches that (and still allows up to
            // 3 decimals for a genuinely fractional quantity).
            var actualQty  = $" {item.ActualQty.ToString("0.###")} {item.Unit}";
            var billedQty  = $" {item.BilledQty.ToString("0.###")} {item.Unit}";
            var batchName  = string.IsNullOrWhiteSpace(item.BatchName) ? defaultBatchName : item.BatchName;

            var batchXml = string.Empty;
            if (!string.IsNullOrWhiteSpace(item.GodownName))
            {
                // INDENTNO/ORDERNO/TRACKINGNUMBER — Tally's reserved "Any/Not
                // Applicable" sentinel (the raw 0x04 control char, written as
                // the literal "&#4;" reference — NOT run through Escape(),
                // which would turn "&" into "&amp;" and defeat the whole
                // point). Present on every real export even when this item
                // has no order/indent/tracking link at all, so sent
                // unconditionally rather than only when we'd have a real
                // value for them (we never do — this API has no such concept).
                batchXml = $@"
              <BATCHALLOCATIONS.LIST>
                <GODOWNNAME>{Escape(item.GodownName)}</GODOWNNAME>
                <BATCHNAME>{Escape(batchName)}</BATCHNAME>
                <DESTINATIONGODOWNNAME>{Escape(item.GodownName)}</DESTINATIONGODOWNNAME>
                <INDENTNO>&#4; Not Applicable</INDENTNO>
                <ORDERNO>&#4; Not Applicable</ORDERNO>
                <TRACKINGNUMBER>&#4; Not Applicable</TRACKINGNUMBER>
                <DYNAMICCSTISCLEARED>No</DYNAMICCSTISCLEARED>
                <AMOUNT>{item.Amount:F3}</AMOUNT>
                <ACTUALQTY>{actualQty}</ACTUALQTY>
                <BILLEDQTY>{billedQty}</BILLEDQTY>
                <ADDITIONALDETAILS.LIST></ADDITIONALDETAILS.LIST>
                <VOUCHERCOMPONENTLIST.LIST></VOUCHERCOMPONENTLIST.LIST>
              </BATCHALLOCATIONS.LIST>";
            }

            var allocationsXml = new StringBuilder();
            foreach (var alloc in item.AccountingAllocations)
            {
                // Every field below (GSTCLASS through ISCAPVATNOTCLAIMED,
                // and the SERVICETAXDETAILS/BANKALLOCATIONS/INPUTCRALLOCS
                // tag names) confirmed against a real exported voucher —
                // this block used to be missing 8 fields and had 3 typo'd
                // tag names (SERVICETATXDETAILS, BANKALLOCATION singular,
                // INPUTCRALOCS) that don't match any real Tally field name.
                allocationsXml.Append($@"
              <ACCOUNTINGALLOCATIONS.LIST>
                <LEDGERNAME>{Escape(alloc.LedgerName)}</LEDGERNAME>
                <GSTCLASS>&#4; Not Applicable</GSTCLASS>
                <ISDEEMEDPOSITIVE>No</ISDEEMEDPOSITIVE>
                <LEDGERFROMITEM>No</LEDGERFROMITEM>
                <REMOVEZEROENTRIES>No</REMOVEZEROENTRIES>
                <ISPARTYLEDGER>No</ISPARTYLEDGER>
                <GSTOVERRIDDEN>No</GSTOVERRIDDEN>
                <ISGSTASSESSABLEVALUEOVERRIDDEN>No</ISGSTASSESSABLEVALUEOVERRIDDEN>
                <STRDISGSTAPPLICABLE>No</STRDISGSTAPPLICABLE>
                <STRDGSTISPARTYLEDGER>No</STRDGSTISPARTYLEDGER>
                <STRDGSTISDUTYLEDGER>No</STRDGSTISDUTYLEDGER>
                <CONTENTNEGISPOS>No</CONTENTNEGISPOS>
                <ISLASTDEEMEDPOSITIVE>No</ISLASTDEEMEDPOSITIVE>
                <ISCAPVATTAXALTERED>No</ISCAPVATTAXALTERED>
                <ISCAPVATNOTCLAIMED>No</ISCAPVATNOTCLAIMED>
                <AMOUNT>{alloc.Amount:F3}</AMOUNT>
                <SERVICETAXDETAILS.LIST></SERVICETAXDETAILS.LIST>
                <CATEGORYALLOCATIONS.LIST></CATEGORYALLOCATIONS.LIST>
                <BANKALLOCATIONS.LIST></BANKALLOCATIONS.LIST>
                <BILLALLOCATIONS.LIST></BILLALLOCATIONS.LIST>
                <INTERESTCOLLECTION.LIST></INTERESTCOLLECTION.LIST>
                <OLDAUDITENTRIES.LIST></OLDAUDITENTRIES.LIST>
                <ACCOUNTAUDITENTRIES.LIST></ACCOUNTAUDITENTRIES.LIST>
                <AUDITENTRIES.LIST></AUDITENTRIES.LIST>
                <INPUTCRALLOCS.LIST></INPUTCRALLOCS.LIST>
                <DUTYHEADDETAILS.LIST></DUTYHEADDETAILS.LIST>
                <RATEDETAILS.LIST></RATEDETAILS.LIST>
                <REFVOUCHERDETAILS.LIST></REFVOUCHERDETAILS.LIST>
                <INVOICEWISEDETAILS.LIST></INVOICEWISEDETAILS.LIST>
                <TAXTYPEALLOCATIONS.LIST></TAXTYPEALLOCATIONS.LIST>
              </ACCOUNTINGALLOCATIONS.LIST>");
            }

            itemsXml.Append($@"
            <ALLINVENTORYENTRIES.LIST>
              <STOCKITEMNAME>{Escape(item.StockItemName)}</STOCKITEMNAME>
              <ISDEEMEDPOSITIVE>No</ISDEEMEDPOSITIVE>
              <RATE>{rateStr}</RATE>
              <AMOUNT>{item.Amount:F3}</AMOUNT>
              <ACTUALQTY>{actualQty}</ACTUALQTY>
              <BILLEDQTY>{billedQty}</BILLEDQTY>
              {batchXml}
              {allocationsXml}
              <DUTYHEADDETAILS.LIST></DUTYHEADDETAILS.LIST>
              <RATEDETAILS.LIST></RATEDETAILS.LIST>
              <SUPPLEMENTARYDUTYHEADDETAILS.LIST></SUPPLEMENTARYDUTYHEADDETAILS.LIST>
              <TAXOBJECTALLOCATIONS.LIST></TAXOBJECTALLOCATIONS.LIST>
              <REFVOUCHERDETAILS.LIST></REFVOUCHERDETAILS.LIST>
              <EXCISEALLOCATIONS.LIST></EXCISEALLOCATIONS.LIST>
              <EXPENSEALLOCATIONS.LIST></EXPENSEALLOCATIONS.LIST>
            </ALLINVENTORYENTRIES.LIST>");
        }

        // Party's own balancing entry — the only amount we compute
        // ourselves, plain addition to satisfy Tally's debit=credit
        // requirement (never a tax/rate calculation): -(sum of item
        // amounts + sum of voucher-level ledgerEntries amounts).
        var partyAmount = invoice.Items.Sum(i => i.Amount) + invoice.LedgerEntries.Sum(l => l.Amount);

        // Credit period on the bill-wise reference — confirmed shape from a
        // real Tally export: BILLCREDITPERIOD carries BOTH a JD-encoded due
        // date (invoice date + N days, Tally's own day-count format — see
        // TallyJd) AND the plain "N Days" text, not just the day count on
        // its own. invoice.CreditDays comes in as free text like "90 days"
        // / "30 Days" (Siena Bathroom's API) — only the leading number
        // matters, the rest is discarded and rebuilt in Tally's own casing.
        var creditDaysMatch = invoice.CreditDays != null ? System.Text.RegularExpressions.Regex.Match(invoice.CreditDays, @"\d+") : null;
        var billCreditPeriodXml = "";
        if (creditDaysMatch is { Success: true } && int.TryParse(creditDaysMatch.Value, out var creditDays) && creditDays > 0)
        {
            var dueDate = invoice.InvoiceDate.AddDays(creditDays);
            var jd = TallyJd(dueDate);
            var p = $"{creditDays} Days";
            billCreditPeriodXml = $@"
                <BILLCREDITPERIOD JD=""{jd}"" P=""{p}"">{p}</BILLCREDITPERIOD>";
        }

        // Bill-wise reference on the party's own entry — confirmed present
        // on every real voucher sampled, registered and cash-sale party
        // alike, so treated as always-required rather than optional.
        // NAME uses invoice.InvoiceNo, same as VOUCHERNUMBER below (2026-09-03:
        // explicitly set VOUCHERNUMBER = InvoiceNo per client request, instead
        // of leaving it to Tally's own auto-numbering) — so this now matches
        // the voucher's real number, not a separate reference.
        var billAllocXml = $@"
              <BILLALLOCATIONS.LIST>
                <NAME>{Escape(invoice.InvoiceNo)}</NAME>{billCreditPeriodXml}
                <BILLTYPE>New Ref</BILLTYPE>
                <TDSDEDUCTEEISSPECIALRATE>No</TDSDEDUCTEEISSPECIALRATE>
                <AMOUNT>-{partyAmount:F3}</AMOUNT>
                <INTERESTCOLLECTION.LIST></INTERESTCOLLECTION.LIST>
                <STBILLCATEGORIES.LIST></STBILLCATEGORIES.LIST>
              </BILLALLOCATIONS.LIST>";

        // Same confirmed-against-a-real-export field set/tag-name fixes as
        // the item-level ACCOUNTINGALLOCATIONS.LIST above.
        var ledgersXml = new StringBuilder();
        ledgersXml.Append($@"
            <LEDGERENTRIES.LIST>
              <OLDAUDITENTRYIDS.LIST TYPE=""Number""><OLDAUDITENTRYIDS>-1</OLDAUDITENTRYIDS></OLDAUDITENTRYIDS.LIST>
              <LEDGERNAME>{Escape(invoice.PartyLedgerName)}</LEDGERNAME>
              <GSTCLASS>&#4; Not Applicable</GSTCLASS>
              <ISDEEMEDPOSITIVE>Yes</ISDEEMEDPOSITIVE>
              <LEDGERFROMITEM>No</LEDGERFROMITEM>
              <REMOVEZEROENTRIES>No</REMOVEZEROENTRIES>
              <ISPARTYLEDGER>Yes</ISPARTYLEDGER>
              <GSTOVERRIDDEN>No</GSTOVERRIDDEN>
              <ISGSTASSESSABLEVALUEOVERRIDDEN>No</ISGSTASSESSABLEVALUEOVERRIDDEN>
              <STRDISGSTAPPLICABLE>No</STRDISGSTAPPLICABLE>
              <STRDGSTISPARTYLEDGER>No</STRDGSTISPARTYLEDGER>
              <STRDGSTISDUTYLEDGER>No</STRDGSTISDUTYLEDGER>
              <CONTENTNEGISPOS>No</CONTENTNEGISPOS>
              <ISLASTDEEMEDPOSITIVE>Yes</ISLASTDEEMEDPOSITIVE>
              <ISCAPVATTAXALTERED>No</ISCAPVATTAXALTERED>
              <ISCAPVATNOTCLAIMED>No</ISCAPVATNOTCLAIMED>
              <AMOUNT>-{partyAmount:F3}</AMOUNT>
              <SERVICETAXDETAILS.LIST></SERVICETAXDETAILS.LIST>
              <CATEGORYALLOCATIONS.LIST></CATEGORYALLOCATIONS.LIST>
              <BANKALLOCATIONS.LIST></BANKALLOCATIONS.LIST>
              {billAllocXml}
              <INTERESTCOLLECTION.LIST></INTERESTCOLLECTION.LIST>
              <OLDAUDITENTRIES.LIST></OLDAUDITENTRIES.LIST>
              <ACCOUNTAUDITENTRIES.LIST></ACCOUNTAUDITENTRIES.LIST>
              <AUDITENTRIES.LIST></AUDITENTRIES.LIST>
              <INPUTCRALLOCS.LIST></INPUTCRALLOCS.LIST>
              <DUTYHEADDETAILS.LIST></DUTYHEADDETAILS.LIST>
              <RATEDETAILS.LIST></RATEDETAILS.LIST>
              <REFVOUCHERDETAILS.LIST></REFVOUCHERDETAILS.LIST>
              <INVOICEWISEDETAILS.LIST></INVOICEWISEDETAILS.LIST>
              <TAXTYPEALLOCATIONS.LIST></TAXTYPEALLOCATIONS.LIST>
            </LEDGERENTRIES.LIST>");

        // Every other ledgerEntries line (VAT, discount, freight, round-off,
        // whatever the client's API decided applies) — generic, no line
        // "type" to special-case. Sign convention mirrors the party entry
        // above: a positive amount is a credit line (ISDEEMEDPOSITIVE=No,
        // added to what the party owes — e.g. VAT payable); a negative
        // amount (e.g. a discount) is a debit line (ISDEEMEDPOSITIVE=Yes).
        foreach (var entry in invoice.LedgerEntries)
            ledgersXml.Append(GenericLedgerEntry(entry.LedgerName, entry.Amount));

        // Customer's own Local Purchase Order ref — "Order No(s)" / "Date"
        // on Tally's Party Details screen, confirmed from a real screenshot
        // AND a real non-empty INVOICEORDERLIST.LIST export (exactly these
        // 2 fields, no ORDERTYPE — an earlier version of this guessed
        // ORDERTYPE="Purchase Order" in here; dropped once the real export
        // showed it isn't actually part of this block). BASICORDERDATE is
        // the INVOICE's own date, not a separate LPO date (the API doesn't
        // send one).
        var invoiceOrderListXml = string.IsNullOrWhiteSpace(invoice.LpoNumber) ? "" : $@"
            <INVOICEORDERLIST.LIST>
              <BASICORDERDATE>{dateStr}</BASICORDERDATE>
              <BASICPURCHASEORDERNO>{Escape(invoice.LpoNumber)}</BASICPURCHASEORDERNO>
            </INVOICEORDERLIST.LIST>";

        var partyTrn      = invoice.PartyTRN?.Trim() ?? "";
        var partyState    = invoice.PartyState?.Trim() ?? "";
        var partyCountry  = invoice.PartyCountry?.Trim() ?? "";
        var voucherClass  = string.IsNullOrWhiteSpace(invoice.VoucherClass) ? defaultVoucherClass : invoice.VoucherClass;

        // Reconciled against two real exported "Sales AY TAX" vouchers —
        // this UAE VAT localisation does NOT use PARTYGSTIN/CONSIGNEEGSTIN
        // (an India/GST-only pair, never present in either sample) or a
        // state-level PLACEOFSUPPLY. The TRN instead goes into
        // TRADERCONSVATTINNO + BASICBUYERSSALESTAXNO (both hold the same
        // value in every sample), and PLACEOFSUPPLYCOUNTRY (not
        // PLACEOFSUPPLY) carries the country. GSTREGISTRATIONTYPE and
        // VATDEALERTYPE values below are copied verbatim from what real
        // registered vs. unregistered/cash-sale parties actually show.
        // PartyEmirate still isn't mapped anywhere — every sample shows
        // EMIRATEPOS as an unset "Not Applicable" placeholder even for a
        // Dubai party with PartyState=PartyEmirate="Dubai", so state
        // appears to be what actually drives location and Emirate is left
        // unused pending evidence otherwise.
        var hasTrn = !string.IsNullOrEmpty(partyTrn);
        var gstRegistrationType = hasTrn ? "Unknown" : "Unregistered/Consumer";
        var vatDealerType       = hasTrn ? "Regular"  : "Unregistered";

        var partyAddressLines = (invoice.PartyAddress ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var addressXml = partyAddressLines.Length == 0 ? "" : $@"
            <ADDRESS.LIST TYPE=""String"">{string.Concat(partyAddressLines.Select(a => $@"
              <ADDRESS>{Escape(a)}</ADDRESS>"))}
            </ADDRESS.LIST>
            <BASICBUYERADDRESS.LIST TYPE=""String"">{string.Concat(partyAddressLines.Select(a => $@"
              <BASICBUYERADDRESS>{Escape(a)}</BASICBUYERADDRESS>"))}
            </BASICBUYERADDRESS.LIST>";

        var xml = $@"<ENVELOPE>
  <HEADER>
    <TALLYREQUEST>Import Data</TALLYREQUEST>
  </HEADER>
  <BODY>
    <IMPORTDATA>
      <REQUESTDESC>
        <REPORTNAME>Vouchers</REPORTNAME>
        <STATICVARIABLES>
          <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
        </STATICVARIABLES>
      </REQUESTDESC>
      <REQUESTDATA>
        <TALLYMESSAGE xmlns:UDF=""TallyUDF"">
          <VOUCHER REMOTEID=""{remoteId}"" VCHTYPE=""{Escape(voucherType)}"" ACTION=""Create"" OBJVIEW=""Invoice Voucher View"">{addressXml}
            <DATE>{dateStr}</DATE>
            <EFFECTIVEDATE>{dateStr}</EFFECTIVEDATE>
            <NARRATION>{Escape(narration)}</NARRATION>
            <OBJECTUPDATEACTION>Create</OBJECTUPDATEACTION>
            {(string.IsNullOrEmpty(partyCountry) ? "" : $"<COUNTRYOFRESIDENCE>{Escape(partyCountry)}</COUNTRYOFRESIDENCE>")}
            <GSTREGISTRATIONTYPE>{gstRegistrationType}</GSTREGISTRATIONTYPE>
            <VATDEALERTYPE>{vatDealerType}</VATDEALERTYPE>
            {(string.IsNullOrEmpty(partyState) ? "" : $"<STATENAME>{Escape(partyState)}</STATENAME>")}
            {(string.IsNullOrEmpty(partyTrn) ? "" : $@"<TRADERCONSVATTINNO>{Escape(partyTrn)}</TRADERCONSVATTINNO>
            <BASICBUYERSSALESTAXNO>{Escape(partyTrn)}</BASICBUYERSSALESTAXNO>")}
            {(string.IsNullOrEmpty(partyCountry) ? "" : $"<PLACEOFSUPPLYCOUNTRY>{Escape(partyCountry)}</PLACEOFSUPPLYCOUNTRY>")}
            {(string.IsNullOrEmpty(partyCountry) ? "" : $"<CONSIGNEECOUNTRYNAME>{Escape(partyCountry)}</CONSIGNEECOUNTRYNAME>")}
            {(string.IsNullOrEmpty(partyState) ? "" : $"<CONSIGNEESTATENAME>{Escape(partyState)}</CONSIGNEESTATENAME>")}
            <VOUCHERTYPENAME>{Escape(voucherType)}</VOUCHERTYPENAME>
            {(string.IsNullOrEmpty(voucherClass) ? "" : $"<CLASSNAME>{Escape(voucherClass)}</CLASSNAME>")}
            <PARTYNAME>{Escape(invoice.PartyLedgerName)}</PARTYNAME>
            <PARTYLEDGERNAME>{Escape(invoice.PartyLedgerName)}</PARTYLEDGERNAME>
            <VOUCHERNUMBER>{Escape(invoice.InvoiceNo)}</VOUCHERNUMBER>
            <PARTYMAILINGNAME>{Escape(invoice.PartyLedgerName)}</PARTYMAILINGNAME>
            <BASICBUYERNAME>{Escape(invoice.PartyLedgerName)}</BASICBUYERNAME>
            <REFERENCE>{Escape(invoice.InvoiceNo)}</REFERENCE>
            <ISINVOICE>Yes</ISINVOICE>
            <ISOPTIONAL>{(isOptional ? "Yes" : "No")}</ISOPTIONAL>
            <HASDISCOUNTS>No</HASDISCOUNTS>
            {string.Concat(invoice.Udf
                // SrpCode (the dedicated field, when the API sends it)
                // takes priority over a same-named entry in the open Udf
                // dict — avoids pushing VCHAGENTNAMESTOUDF twice.
                .Where(kv => !(string.Equals(kv.Key, "vchAgentNameStoUDf", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(invoice.SrpCode)))
                .Select(kv => BuildUdfXml(kv.Key, kv.Value)))}
            {(string.IsNullOrWhiteSpace(invoice.SrpCode) ? "" : BuildUdfXml("vchAgentNameStoUDf", invoice.SrpCode))}
            {itemsXml}{invoiceOrderListXml}
            {ledgersXml}
            <CONTRITRANS.LIST></CONTRITRANS.LIST>
            <GST.LIST></GST.LIST>
            <PAYROLLMODEOFPAYMENT.LIST></PAYROLLMODEOFPAYMENT.LIST>
          </VOUCHER>
        </TALLYMESSAGE>
      </REQUESTDATA>
    </IMPORTDATA>
  </BODY>
</ENVELOPE>";

        return xml;
    }

    // ROUNDTYPE/METHODTYPE deliberately left out — a real export shows
    // these (e.g. METHODTYPE "VAT" vs "As Flat Rate"), but they're specific
    // to what KIND of ledger line this is, which the API's open
    // ledgerEntries array doesn't tell us; guessing one risks being wrong
    // more often than Tally tolerates the field being absent. Everything
    // else below (including REMOVEZEROENTRIES=Yes, confirmed on both the
    // VAT and Round Off lines in that same export — unlike the party
    // entry's own No) is confirmed against that real export.
    private static string GenericLedgerEntry(string ledgerName, decimal amount) => $@"
            <LEDGERENTRIES.LIST>
              <OLDAUDITENTRYIDS.LIST TYPE=""Number""><OLDAUDITENTRYIDS>-1</OLDAUDITENTRYIDS></OLDAUDITENTRYIDS.LIST>
              <LEDGERNAME>{Escape(ledgerName)}</LEDGERNAME>
              <GSTCLASS>&#4; Not Applicable</GSTCLASS>
              <ISDEEMEDPOSITIVE>{(amount >= 0 ? "No" : "Yes")}</ISDEEMEDPOSITIVE>
              <LEDGERFROMITEM>No</LEDGERFROMITEM>
              <REMOVEZEROENTRIES>Yes</REMOVEZEROENTRIES>
              <ISPARTYLEDGER>No</ISPARTYLEDGER>
              <GSTOVERRIDDEN>No</GSTOVERRIDDEN>
              <ISGSTASSESSABLEVALUEOVERRIDDEN>No</ISGSTASSESSABLEVALUEOVERRIDDEN>
              <STRDISGSTAPPLICABLE>No</STRDISGSTAPPLICABLE>
              <STRDGSTISPARTYLEDGER>No</STRDGSTISPARTYLEDGER>
              <STRDGSTISDUTYLEDGER>No</STRDGSTISDUTYLEDGER>
              <CONTENTNEGISPOS>No</CONTENTNEGISPOS>
              <ISLASTDEEMEDPOSITIVE>No</ISLASTDEEMEDPOSITIVE>
              <ISCAPVATTAXALTERED>No</ISCAPVATTAXALTERED>
              <ISCAPVATNOTCLAIMED>No</ISCAPVATNOTCLAIMED>
              <AMOUNT>{amount:F3}</AMOUNT>
              <VATEXPAMOUNT>{amount:F3}</VATEXPAMOUNT>
              <SERVICETAXDETAILS.LIST></SERVICETAXDETAILS.LIST>
              <BANKALLOCATIONS.LIST></BANKALLOCATIONS.LIST>
              <BILLALLOCATIONS.LIST></BILLALLOCATIONS.LIST>
              <INTERESTCOLLECTION.LIST></INTERESTCOLLECTION.LIST>
              <OLDAUDITENTRIES.LIST></OLDAUDITENTRIES.LIST>
              <ACCOUNTAUDITENTRIES.LIST></ACCOUNTAUDITENTRIES.LIST>
              <AUDITENTRIES.LIST></AUDITENTRIES.LIST>
              <INPUTCRALLOCS.LIST></INPUTCRALLOCS.LIST>
              <DUTYHEADDETAILS.LIST></DUTYHEADDETAILS.LIST>
              <RATEDETAILS.LIST></RATEDETAILS.LIST>
              <REFVOUCHERDETAILS.LIST></REFVOUCHERDETAILS.LIST>
              <INVOICEWISEDETAILS.LIST></INVOICEWISEDETAILS.LIST>
              <TAXTYPEALLOCATIONS.LIST></TAXTYPEALLOCATIONS.LIST>
            </LEDGERENTRIES.LIST>";

    private static readonly Regex LiteralInvalidXmlChars =
        new(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.Compiled);

    private static readonly Regex XmlNumericCharRef =
        new(@"&#(?:x([0-9a-fA-F]+)|([0-9]+));", RegexOptions.Compiled);

    // Vouchers on a Voucher Type with User Defined Fields configured get their
    // UDF values wrapped in <UDF:...> tags in Tally's XML export, but Tally
    // never declares the "UDF" namespace prefix on the root <ENVELOPE> —
    // XDocument.Parse then throws "'UDF' is an undeclared prefix" for any
    // response that happens to include such a voucher. We don't read UDF data
    // at all, so it's enough to just declare the prefix so the doc parses.
    private static string DeclareUdfNamespace(string xml) =>
        xml.Contains("UDF:") && !xml.Contains("xmlns:UDF")
            ? xml.Replace("<ENVELOPE>", "<ENVELOPE xmlns:UDF=\"TallyUDF\">")
            : xml;

    private static string StripInvalidXmlChars(string xml)
    {
        xml = XmlNumericCharRef.Replace(xml, m =>
        {
            int cp = m.Groups[1].Success
                ? Convert.ToInt32(m.Groups[1].Value, 16)
                : int.Parse(m.Groups[2].Value);
            bool valid = cp is 0x9 or 0xA or 0xD
                      || (cp >= 0x20  && cp <= 0xD7FF)
                      || (cp >= 0xE000 && cp <= 0xFFFD)
                      || cp >= 0x10000;
            return valid ? m.Value : string.Empty;
        });

        return LiteralInvalidXmlChars.Replace(xml, string.Empty);
    }

    private static string Escape(string val) => System.Security.SecurityElement.Escape(val) ?? val;

    // Tally's own day-count format (epoch 1899-12-30, same as Excel's serial
    // dates) — ported from SaleOrd.SyncAgent's TallyService, which already
    // proved this against a real ORDERDUEDATE export.
    private static int TallyJd(DateTime date) =>
        (int)(date.Date - new DateTime(1899, 12, 30)).TotalDays;

    // Known exceptions to the plain <UDF:key>value</UDF:key> shape below —
    // confirmed from a real voucher EXPORTed from this client's own Tally,
    // where this particular field showed up wrapped in a .LIST with an
    // unusual compound DESC (two backtick-wrapped names chained together:
    // the field's parent "type" grouping, then its own name) rather than
    // the single-name DESC every other named UDF field in that same export
    // used. The plain flat tag (no .LIST/DESC at all) this method used to
    // emit for every Udf entry doesn't match how Tally itself exports
    // EITHER style of named field, so it likely wasn't resolving correctly
    // on import — this is the one field we have confirmed real evidence
    // for; add more JSON-key -> (TallyTag, Desc) entries here as other
    // fields get the same live-Tally confirmation, same way this one did.
    private static readonly Dictionary<string, (string Tag, string Desc)> NamedUdfOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vchAgentNameStoUDf"] = ("VCHAGENTNAMESTOUDF", "`ND_UDFLeveType``VCHAgentNameStoUDf`"),
    };

    private static string BuildUdfXml(string jsonKey, string value)
    {
        if (NamedUdfOverrides.TryGetValue(jsonKey, out var named))
            return $@"
            <UDF:{named.Tag}.LIST DESC=""{named.Desc}"" ISLIST=""YES"" TYPE=""String"">
              <UDF:{named.Tag} DESC=""{named.Desc}"">{Escape(value)}</UDF:{named.Tag}>
            </UDF:{named.Tag}.LIST>";

        // Unconfirmed fields keep the old plain-tag shape, unchanged — safer
        // than guessing a .LIST/DESC shape for fields we have no real
        // export evidence for, which risks breaking whatever currently
        // works for them.
        return $@"
            <UDF:{jsonKey}>{Escape(value)}</UDF:{jsonKey}>";
    }
}
