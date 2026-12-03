namespace SalesPush.SyncAgent.Models;

// A pending Receipt (customer payment) voucher, as returned by a (planned)
// GET pending-receipts endpoint — pushed into Tally as a Receipt voucher.
// Unlike SaleInvoice's flat, open-array contract, this client's Receipt
// payload (confirmed from one real sample, 2026-11-27) is a nested,
// versioned schema — SchemaVersion is sent explicitly, so a future shape
// change should bump it rather than silently break this model. Field
// shapes below are taken directly from that one real sample; anything not
// yet seen non-empty/non-null (BillAllocation.AllocationType values other
// than "AGAINST_REFERENCE", AdditionalInformation.CustomFields, CostCentres)
// is a best guess and must be re-checked against a second real sample
// before being trusted.
//
// Deliberately a separate model from SaleInvoice, not a bent-to-fit reuse
// of it — a Receipt has no Items/stock and a completely different voucher
// shape (bank/cash ledger + bill-wise allocation against existing invoices,
// not a sales ledger + item lines), so sharing one model would just mean
// a pile of fields that are null on every receipt or every invoice.
public class Receipt
{
    public string SchemaVersion { get; set; } = string.Empty;

    // Expected to always be "RECEIPT" for this endpoint — kept as a string
    // (not assumed) in case the same endpoint is ever reused for a sibling
    // transaction type (e.g. "PAYMENT") the way SaleInvoice.VoucherType is
    // left open rather than hardcoded.
    public string TransactionType { get; set; } = string.Empty;

    public ReceiptExternalReference ExternalReference { get; set; } = new();
    public ReceiptCompany Company { get; set; } = new();
    public ReceiptVoucherInfo Voucher { get; set; } = new();
    public ReceiptParty Party { get; set; } = new();
    public ReceiptDetails ReceiptDetails { get; set; } = new();
    public ReceiptPaymentInstrument PaymentInstrument { get; set; } = new();

    // Agst Ref-style settlement lines against specific outstanding
    // invoices — see BillAllocation.cs. Almost always present and
    // non-empty for a Receipt (a pure on-account receipt with no
    // allocations would presumably send an empty list, not yet confirmed).
    public List<BillAllocation> BillAllocations { get; set; } = new();

    public ReceiptDimensions Dimensions { get; set; } = new();
    public ReceiptAdditionalInformation AdditionalInformation { get; set; } = new();
}

// transactionId is this client's own idempotency key (same role as
// SaleInvoice.SaleInvoiceId) — needed once a sync-result callback exists
// for Receipts, same as ApiDataService.ReportPushResultAsync does for
// sales via SaleInvoiceId.
public class ReceiptExternalReference
{
    public string TransactionId { get; set; } = string.Empty;
    public string? VoucherNumber { get; set; }
    public string? ReferenceNumber { get; set; }
    public string? SourceSystem { get; set; }
}

// Confirmed: the single CompanyCode field's value is the full Tally
// company display name (including the book-period suffix, e.g.
// "... - MB (2022-26) - (from 1-Jan-25)") — i.e. this plays exactly the
// same role as SaleInvoice.CompanyName (must match Tally's SVCURRENTCOMPANY
// exactly), just named differently by this client's API.
public class ReceiptCompany
{
    public string CompanyCode { get; set; } = string.Empty;
}

public class ReceiptVoucherInfo
{
    public DateTime VoucherDate { get; set; } = DateTime.Today;
    public DateTime? EffectiveDate { get; set; }

    // Confirmed value "Receipt" — kept as a plain string (not an enum),
    // same reasoning as SaleInvoice.VoucherType, in case this client later
    // sends a differently-named Receipt voucher type in some company.
    public string VoucherType { get; set; } = "Receipt";

    public string? Narration { get; set; }

    // Unlike SaleInvoice (always pushed ISOPTIONAL=Yes via
    // AgentConfig.PushAsOptional, a per-install switch), this payload sends
    // IsOptional explicitly per transaction — so a Receipt's optional-ness
    // is this field's value, not AgentConfig.PushAsOptional. Re-confirm
    // this reading once BuildReceiptVoucherXml is written.
    public bool IsOptional { get; set; }

    public bool IsPostDated { get; set; }
}

public class ReceiptParty
{
    public string LedgerName { get; set; } = string.Empty;

    // This client's own internal party identifier — not pushed to Tally,
    // likely only useful for logging/diagnostics (same non-role as
    // SaleInvoiceId being absent from the actual pushed XML).
    public string? PartyCode { get; set; }

    public string? Currency { get; set; }
}

public class ReceiptDetails
{
    public decimal TotalAmount { get; set; }
    public string? Currency { get; set; }

    // Confirmed value "BANK" — presumably "CASH" is the other option
    // (no cash sample seen yet). Decides whether DepositLedger should be
    // treated as a bank ledger (triggering BANKALLOCATIONS.LIST) or a cash
    // ledger when the XML builder is written.
    public string ReceiptMode { get; set; } = string.Empty;

    // The Tally ledger being debited (money coming in) — the other side of
    // Party's credit entry.
    public string DepositLedger { get; set; } = string.Empty;
}

// Fields line up with Tally's own Bank Allocation sub-form shown under a
// bank ledger entry on a Receipt voucher (Transaction Type / Instr. No. /
// Instr. Date / Bank/Party's Name / Favouring Name) — not yet mapped to
// actual BANKALLOCATIONS.LIST XML tags; do that against a real Tally
// export, not by guessing the tag names here.
public class ReceiptPaymentInstrument
{
    public string InstrumentType { get; set; } = string.Empty;
    public string? InstrumentNumber { get; set; }
    public DateTime? InstrumentDate { get; set; }
    public string? BankReference { get; set; }
    public string? BankPartyName { get; set; }
    public string? PaymentFavouring { get; set; }
    public string? PaymentStatus { get; set; }
    public bool IsPdc { get; set; }
    public DateTime? PdcDate { get; set; }
}

// One settlement line. Confirmed sample has AllocationType
// "AGAINST_REFERENCE" (-> Tally's "Agst Ref") with BillReference being a
// human-written range ("28050 to 28739", i.e. free text, not necessarily
// one single bill/invoice number) — so this is NOT guaranteed to map 1:1
// to one BILLALLOCATIONS.LIST entry per outstanding Tally bill; may need
// to be pushed as a single Agst Ref line carrying that literal text,
// confirm against how Tally actually expects a multi-bill range reference
// once the real Tally XML sample is in hand. Other AllocationType values
// (e.g. "NEW_REF" / "ON_ACCOUNT" / "ADVANCE") are not yet confirmed.
public class BillAllocation
{
    public string BillReference { get; set; } = string.Empty;
    public string AllocationType { get; set; } = string.Empty;
    public string? CreditPeriod { get; set; }
    public decimal Amount { get; set; }
}

public class ReceiptDimensions
{
    // Not yet seen non-empty — shape (list of plain cost-centre names? or
    // {category, name} pairs like CustomDimensions below?) is unconfirmed.
    public List<string> CostCentres { get; set; } = new();

    // Same open name/value shape as SaleInvoice.Udf, but as a list rather
    // than a dictionary — this client's custom receipt-level fields
    // (RecCityName/RecSalesManName/RecAreaName confirmed from the sample).
    // Convert to a Dictionary<string,string> the same way Udf is consumed
    // if/when these get pushed as <UDF:{name}> tags — do that in the XML
    // builder, not here, so this model stays a direct mirror of the API
    // shape.
    public List<ReceiptCustomDimension> CustomDimensions { get; set; } = new();
}

public class ReceiptCustomDimension
{
    public string Name { get; set; } = string.Empty;
    public string? Value { get; set; }
}

// Empty in the only sample seen so far — shape is a guess (mirrors
// ReceiptCustomDimension's Name/Value) and must be revisited the first
// time a real payload sends something here.
public class ReceiptAdditionalInformation
{
    public List<ReceiptCustomDimension> CustomFields { get; set; } = new();
}
