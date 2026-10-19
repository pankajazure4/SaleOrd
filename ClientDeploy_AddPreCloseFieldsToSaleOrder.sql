-- Adds Tally-side "Pre-Close" detection for Sales Orders (Item Allocations
-- dialog, "Reason for Pre-Close") — SaleOrd.SyncAgent's new
-- RunPreCloseCheckAsync reads a pushed SO's OWN voucher back from Tally to
-- find ORDERPRECLOSUREQTY/DATE/ORDERCLOSUREREASON on its remaining
-- quantity, independent of whatever happens to any Invoice raised against
-- it (even one later cancelled in Tally) — a Synced order whose remaining
-- qty gets pre-closed previously stayed plain "Synced" forever in the web
-- UI with no way to tell it's actually dead.
-- Run this on the client's live SaleOrd database, then insert the matching
-- EF migration history row so `dotnet ef database update` doesn't try to
-- re-apply it.

ALTER TABLE SaleOrders ADD PreCloseQty decimal(18,3) NOT NULL CONSTRAINT DF_SaleOrders_PreCloseQty DEFAULT (0);
ALTER TABLE SaleOrders ADD PreCloseDate datetime2 NULL;
ALTER TABLE SaleOrders ADD PreCloseReason nvarchar(max) NULL;
ALTER TABLE SaleOrders ADD IsFullyPreClosed bit NOT NULL CONSTRAINT DF_SaleOrders_IsFullyPreClosed DEFAULT (0);

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261019025819_AddPreCloseFieldsToSaleOrder', N'8.0.29');
