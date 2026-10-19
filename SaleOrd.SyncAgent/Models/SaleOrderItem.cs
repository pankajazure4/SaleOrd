namespace SaleOrd.SyncAgent.Models;

public class SaleOrderItem
{
    public int SaleOrderItemId { get; set; }
    public int SaleOrderId { get; set; }
    public int StockItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public string UOM { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal Discount { get; set; }
    public decimal Amount { get; set; }
    public int? GodownId { get; set; }
    public string? GodownName { get; set; }

    // Not a real column (SqlDataService's SELECT * on SaleOrderItems leaves
    // this unmapped/null) — populated at push time from VoucherInventoryEntries
    // (this party+item's most recent actual sale rate) so
    // TallyService.PushSaleOrderAsync can push it back into the client's
    // custom UDFWTMSOVchLastSalRt field. Null means "no known last rate",
    // in which case that UDF is simply omitted for this item.
    public decimal? LastSaleRate { get; set; }
}
