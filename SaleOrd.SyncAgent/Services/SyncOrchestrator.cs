using SaleOrd.SyncAgent.Models;

namespace SaleOrd.SyncAgent.Services;

public class StatusEventArgs : EventArgs
{
    public bool SqlReachable { get; init; }
    public bool TallyReachable { get; init; }
    public bool IsSyncing { get; init; }
    public DateTime? LastMasterSyncAt { get; init; }
    public DateTime? LastOrderCycleAt { get; init; }
    public DateTime? NextMasterSyncAt { get; init; }
    public DateTime? NextOrderCycleAt { get; init; }
}

// Mirrors MasterSyncJob + OrderPushJob + the manual-sync fold-in already
// built into the web app's SyncController — just re-homed here since this
// agent, not the web app, is the one talking to Tally now (TallySync:Mode
// = Agent). The SQL Server it writes to may be local or remote — the agent
// doesn't distinguish, it just uses whatever connection string is
// configured. Master sync and the order-push/invoice-check cycle run on
// independent timers but share one overlap guard, because they both
// ultimately hit the same Tally instance and must never run concurrently
// (same reasoning as the web app's SyncCoordinator).
public class SyncOrchestrator
{
    private readonly SqlDataService _sql = new();
    private readonly TallyService _tally;
    private readonly VoucherInventorySyncService _voucherSync;
    private readonly AgentLogger _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private System.Threading.Timer? _masterTimer;
    private System.Threading.Timer? _orderTimer;
    private System.Threading.Timer? _ratesTimer;
    private System.Threading.Timer? _precloseTimer;
    private AgentConfig _config = new();
    private string _connString = "";
    private volatile bool _running;

    // Set for the whole time Rates sync either wants or holds the lock —
    // Master/Order check this BEFORE even attempting to acquire the lock
    // and skip their own tick outright if it's set, rather than competing
    // for it. This is what makes Rates sync's priority real: without it,
    // Rates only gets a lock the instant nothing else happens to be
    // grabbing it right then, which a short Order-push interval (e.g. 2
    // minutes) can starve out almost indefinitely (confirmed on a client
    // install — "another sync is already in progress" on nearly every
    // Rates poll for days). Master/Order skipping one tick costs at most
    // their own interval (a couple of minutes) — cheap — versus Rates
    // sync's own long-interval, easy-to-starve schedule.
    private volatile bool _ratesWantsLock;

    // Same purpose/reasoning as _ratesWantsLock, for the pre-close check
    // (RunPreCloseCheckAsync) — it's its own always-on background job (not
    // gated behind the opt-in Rates sync setting), so it needs its own
    // intent flag rather than reusing _ratesWantsLock.
    private volatile bool _preCloseWantsLock;

    public event EventHandler<StatusEventArgs>? StatusChanged;

    public DateTime? LastMasterSyncAt { get; private set; }
    public DateTime? LastOrderCycleAt { get; private set; }
    public DateTime? NextMasterSyncAt { get; private set; }
    public DateTime? NextOrderCycleAt { get; private set; }
    public bool IsRunning => _running;

    public SyncOrchestrator(AgentLogger logger)
    {
        _logger = logger;
        _tally = new TallyService(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, logger);
        _voucherSync = new VoucherInventorySyncService(_sql, _tally, logger);
    }

    public void Start(AgentConfig config)
    {
        _config = config;
        _connString = ConfigService.BuildConnectionString(config);
        _running = true;

        var masterMs = Math.Max(1, config.MasterSyncIntervalMinutes) * 60_000;
        var orderMs  = Math.Max(1, config.OrderPushIntervalMinutes) * 60_000;

        _masterTimer?.Dispose();
        _orderTimer?.Dispose();
        _ratesTimer?.Dispose();
        _precloseTimer?.Dispose();
        _ratesTimer = null;
        _precloseTimer = null;

        // Master sync uses the non-blocking skip-if-busy form — if it loses
        // the race to a still-running order cycle, the next scheduled tick
        // (a few minutes away) tries again, so nothing is really lost.
        //
        // Order push does NOT normally skip — losing a scheduled push cycle
        // outright (rather than just running it a bit late) means an order
        // can sit unsynced for a full extra interval, which is the actual
        // client-facing symptom ("SO push nahi ho rahe"). blocking:true
        // makes it wait for whatever's running to finish instead of
        // skipping, so every scheduled order cycle is guaranteed to
        // actually run eventually. The one exception is Rates sync wanting
        // the lock (_ratesWantsLock) — see that field's comment for why
        // both cycles step aside for it specifically rather than compete.
        _masterTimer = new System.Threading.Timer(async _ =>
        {
            if (_ratesWantsLock) { _logger.Info("Skipping Master sync this tick — Rates sync has priority."); return; }
            if (_preCloseWantsLock) { _logger.Info("Skipping Master sync this tick — Pre-close check has priority."); return; }
            await SafeRun(RunMasterSyncAsync, "Master sync");
        }, null, 0, masterMs);
        _orderTimer = new System.Threading.Timer(async _ =>
        {
            if (_ratesWantsLock) { _logger.Info("Skipping Order cycle this tick — Rates sync has priority, will retry next cycle."); return; }
            if (_preCloseWantsLock) { _logger.Info("Skipping Order cycle this tick — Pre-close check has priority, will retry next cycle."); return; }
            await SafeRun(RunOrderCycleAsync, "Order cycle", blocking: true);
        }, null, 2000, orderMs);

        // Rates sync stays opt-in (0 = off, manual "Sync Rates" button only)
        // — it's the slow one (full historical backfill on first run), so it
        // gets the same non-blocking skip-if-busy treatment as master sync
        // rather than blocking anything time-sensitive.
        //
        // The timer itself now polls frequently (at most every 10 minutes,
        // or the configured interval if that's shorter) instead of firing
        // exactly once per configured interval — RunVoucherInventorySyncAsync
        // checks real history (SyncLogs) to decide per-company whether a
        // sync is actually due, so a poll finding nothing due yet is a cheap
        // no-op. With the old one-shot-per-interval timer, a single bad-
        // timing moment (Tally happened to be unreachable right when a
        // 24h timer fired) cost a WHOLE day with no retry — confirmed on a
        // client install where LastSyncedAt gaps of a week or more showed up
        // in VoucherInventoryEntries despite a daily interval being
        // configured. Polling this often means the same bad moment now
        // costs minutes, not days.
        if (config.VoucherRatesSyncIntervalMinutes > 0)
        {
            var pollMs = Math.Min(config.VoucherRatesSyncIntervalMinutes, 10) * 60_000;
            _ratesTimer = new System.Threading.Timer(async _ => await RunRatesSyncPrioritizedAsync(manual: false), null, 5000, pollMs);
        }

        // Pre-close check (RunPreCloseCheckAsync) — was unconditionally always
        // on; now gated behind PreCloseCheckIntervalMinutes (0 = disabled)
        // the same way Rates sync is gated above, so it can be switched off
        // on its own to isolate it from Master sync/Order push while
        // diagnosing agent-side slowness, without reverting the feature
        // entirely. RunPreCloseCheckAsync's own per-company due-check
        // (hourly, against SyncLogs) still decides whether a poll actually
        // needs to hit Tally, same pattern as RunVoucherInventorySyncAsync.
        if (config.PreCloseCheckIntervalMinutes > 0)
        {
            var precloseMs = Math.Min(config.PreCloseCheckIntervalMinutes, 15) * 60_000;
            _precloseTimer = new System.Threading.Timer(async _ => await RunPreCloseCheckPrioritizedAsync(), null, 8000, precloseMs);
        }

        NextMasterSyncAt = DateTime.Now.AddMilliseconds(masterMs);
        NextOrderCycleAt = DateTime.Now.AddMilliseconds(2000 + orderMs);
        _logger.Info($"Agent started. Master sync every {config.MasterSyncIntervalMinutes}m, order cycle every {config.OrderPushIntervalMinutes}m, " +
            (config.VoucherRatesSyncIntervalMinutes > 0 ? $"rates sync every {config.VoucherRatesSyncIntervalMinutes}m, " : "rates sync manual only, ") +
            (config.PreCloseCheckIntervalMinutes > 0 ? $"pre-close check every {Math.Min(config.PreCloseCheckIntervalMinutes, 15)}m." : "pre-close check disabled."));
        RaiseStatus();
    }

    public void Stop()
    {
        _running = false;
        _masterTimer?.Dispose();
        _orderTimer?.Dispose();
        _ratesTimer?.Dispose();
        _precloseTimer?.Dispose();
        _masterTimer = null;
        _orderTimer = null;
        _ratesTimer = null;
        _precloseTimer = null;
        _logger.Info("Agent stopped.");
        RaiseStatus();
    }

    public async Task<(bool Ok, string Message)> TestSqlAsync(AgentConfig config)
    {
        var conn = ConfigService.BuildConnectionString(config);
        return await _sql.TestConnectionAsync(conn);
    }

    public async Task<(bool Ok, string Message)> TestTallyAsync(AgentConfig config)
    {
        var (reachable, companies) = await _tally.CheckStatusAsync(config.TallyUrl);
        return reachable
            ? (true, companies.Count > 0 ? $"Reachable. Open: {string.Join(", ", companies)}" : "Reachable. No company currently open.")
            : (false, "Not reachable");
    }

    // Manual "Sync Now" — runs both cycles back-to-back regardless of timers.
    // Blocking: a user just clicked expecting this to actually run, not
    // silently no-op because a timer tick happened to be mid-cycle.
    public async Task RunNowAsync()
    {
        await SafeRun(async () =>
        {
            await RunMasterSyncAsync();
            await RunOrderCycleAsync();
        }, "Manual sync (Master + Order)", blocking: true);
    }

    // Manual "Sync Rates" — the voucher-inventory (last-sale-rate) backfill,
    // pulled out of the regular master cycle (see RunMasterSyncAsync's
    // comment) so it can be run on its own schedule/trigger without holding
    // up ledgers/items/godowns or starving order push. Skip-if-busy like
    // master sync — it's an on-demand convenience sync, not something that
    // needs to guarantee running on every click.
    public async Task RunRatesSyncNowAsync() => await RunRatesSyncPrioritizedAsync(manual: true);

    // Manual "Check Pre-close" — lets the check still be run on demand even
    // when PreCloseCheckIntervalMinutes is set to 0 (disabled) for
    // isolation testing, same relationship RunRatesSyncNowAsync has to the
    // opt-in Rates sync timer.
    public async Task RunPreCloseCheckNowAsync() => await RunPreCloseCheckPrioritizedAsync(manual: true);

    // _ratesWantsLock is set for the ENTIRE attempt — from before the lock
    // is even requested until after it's released — so Master/Order see the
    // intent and step aside (see their timer callbacks in Start()) instead
    // of racing Rates sync for it. Manual runs (the "Sync Rates" button)
    // block for the lock like RunNowAsync does; the timer-driven poll only
    // waits up to 3 minutes so a stuck run elsewhere can't wedge it forever.
    private async Task RunRatesSyncPrioritizedAsync(bool manual)
    {
        _ratesWantsLock = true;
        try
        {
            if (manual)
                await SafeRun(RunVoucherInventorySyncAsync, "Rates sync (manual)", blocking: true);
            else
                await SafeRun(RunVoucherInventorySyncAsync, "Rates sync", waitTimeout: TimeSpan.FromMinutes(3));
        }
        finally
        {
            _ratesWantsLock = false;
        }
    }

    // Timer-driven poll only, so bounded wait (same reasoning as Rates
    // sync's timer path) rather than blocking — a stuck run elsewhere can't
    // wedge this forever, and the next 15-minute poll just tries again.
    private async Task RunPreCloseCheckPrioritizedAsync(bool manual = false)
    {
        _preCloseWantsLock = true;
        try
        {
            if (manual)
                await SafeRun(RunPreCloseCheckAsync, "Pre-close check (manual)", blocking: true);
            else
                await SafeRun(RunPreCloseCheckAsync, "Pre-close check", waitTimeout: TimeSpan.FromMinutes(3));
        }
        finally
        {
            _preCloseWantsLock = false;
        }
    }

    // Detects Tally-side "Pre-Close" on a pushed Sales Order's remaining
    // quantity (see TallyService.GetOrderPreCloseDataAsync for the full
    // reasoning) — a Synced order whose remaining qty gets pre-closed in
    // Tally previously had nothing ever check its own SO voucher again, so
    // it sat as plain "Synced" forever even once genuinely dead. Due-checked
    // per company against SyncLogs (SyncType="PreCloseCheck"), same pattern
    // as RunVoucherInventorySyncAsync — polled every 15 minutes (see
    // Start()) but only actually hits Tally once an hour per company.
    private async Task RunPreCloseCheckAsync()
    {
        var companies = await _sql.GetActiveCompaniesAsync(_connString);
        var (reachable, openInTally) = await _tally.CheckStatusAsync(_config.TallyUrl);
        if (!reachable)
        {
            _logger.Warn("Pre-close check skipped — Tally unreachable.");
            return;
        }

        var toSync = companies.Where(c => openInTally.Any(o =>
            string.Equals(Norm(o), Norm(c.TallyCompanyName), StringComparison.OrdinalIgnoreCase))).ToList();
        if (toSync.Count == 0) return;

        var settings = await _sql.GetAppSettingsAsync(_connString);
        var voucherType = settings.TryGetValue("DefaultVoucherType", out var vt) ? vt : "Sales Order";

        const int dueMinutes = 60;
        foreach (var company in toSync)
        {
            var lastSuccess = await _sql.GetLastSuccessfulSyncAsync(_connString, company.CompanyId, "PreCloseCheck");
            var due = lastSuccess == null || (DateTime.Now - lastSuccess.Value).TotalMinutes >= dueMinutes;
            if (!due) continue;

            try
            {
                // Bounded to a recent window (see GetOrdersForPreCloseCheckAsync's
                // comment) — a client with years of order history otherwise
                // feeds an unbounded candidate set into both the SQL Items
                // lookup (hit SQL Server's 2100-parameter limit on
                // WESTERN MARKETING) and the Tally voucher pull below.
                var orders = await _sql.GetOrdersForPreCloseCheckAsync(_connString, company.CompanyId, DateTime.Today.AddDays(-180));
                if (orders.Count == 0)
                {
                    await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "PreCloseCheck", true, "No Synced orders to check.");
                    continue;
                }

                var fromDate = orders.Min(o => o.OrderDate);
                var records = await _tally.GetOrderPreCloseDataAsync(_config.TallyUrl, company.TallyCompanyName, voucherType, fromDate);

                int updated = 0;
                foreach (var order in orders)
                {
                    var matches = records.Where(r =>
                        string.Equals(r.OrderNo, order.OrderNo, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (matches.Count == 0) continue;

                    var preCloseQty = matches.Sum(m => m.PreCloseQty);
                    var orderedQty  = order.Items.Sum(it => it.Qty);
                    var isFullyPreClosed = orderedQty > 0 && preCloseQty >= orderedQty;
                    var preCloseDate = matches.Where(m => m.PreCloseDate.HasValue).Select(m => m.PreCloseDate!.Value)
                        .DefaultIfEmpty().Max();
                    var reason = matches.Select(m => m.ClosureReason).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));

                    await _sql.UpdatePreCloseStatusAsync(_connString, order.SaleOrderId, preCloseQty,
                        preCloseDate == default ? null : preCloseDate, reason, isFullyPreClosed);
                    updated++;
                    _logger.Info($"[{company.CompanyName}] Order {order.OrderNo}: Tally pre-close qty {preCloseQty}/{orderedQty}" +
                        (isFullyPreClosed ? " (fully pre-closed)." : "."));
                }

                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "PreCloseCheck", true,
                    $"{orders.Count} order(s) checked, {updated} updated.");
            }
            catch (Exception ex)
            {
                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "PreCloseCheck", false, ex.Message);
                _logger.Error($"Pre-close check failed for {company.CompanyName}", ex);
            }
        }
    }

    // jobName + the Stopwatch below exist purely so the log is readable —
    // previously there was no "this cycle is done" line at all, just
    // whatever the job's own internal Info lines happened to say, so from
    // the log alone it was impossible to tell whether a cycle had actually
    // finished, was still running, or had silently died. Every path out of
    // this method (skipped, succeeded, threw) now ends with exactly one
    // "=== End of ... ===" line carrying the elapsed time.
    private async Task SafeRun(Func<Task> job, string jobName, bool blocking = false, TimeSpan? waitTimeout = null)
    {
        if (blocking)
        {
            await _lock.WaitAsync();
        }
        else
        {
            // waitTimeout gives a non-blocking job a real (if bounded)
            // chance at the lock instead of an instant win-or-skip check —
            // Wait(0) against a short Order-push interval (e.g. 2 minutes)
            // that's often mid-cycle means an instant check loses almost
            // every single time, not occasionally. Confirmed on a client
            // install where Rates sync logged "another sync is already in
            // progress" on essentially every poll for days, despite Order
            // push cycles themselves being short — the lock just kept
            // getting re-taken between Rates' individual Wait(0) attempts.
            var acquired = waitTimeout.HasValue
                ? await _lock.WaitAsync(waitTimeout.Value)
                : _lock.Wait(0);
            if (!acquired)
            {
                _logger.Info($"Skipping {jobName} — another sync is already in progress.");
                return;
            }
        }

        _logger.Info($"=== Start of {jobName} ===");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = true;
        try
        {
            RaiseStatus(isSyncing: true);
            await job();
        }
        catch (Exception ex)
        {
            ok = false;
            _logger.Error("Sync cycle failed unexpectedly", ex);
        }
        finally
        {
            sw.Stop();
            _logger.Info($"=== End of {jobName} — {(ok ? "completed" : "failed")} in {FormatElapsed(sw.Elapsed)} ===");
            _lock.Release();
            RaiseStatus();
        }
    }

    private static string FormatElapsed(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{t.TotalSeconds:0.0}s";

    private async Task RunMasterSyncAsync()
    {
        var companies = await _sql.GetActiveCompaniesAsync(_connString);
        var (reachable, openInTally) = await _tally.CheckStatusAsync(_config.TallyUrl);
        if (!reachable)
        {
            _logger.Warn("Master sync skipped — Tally unreachable.");
            return;
        }

        var toSync = companies.Where(c => openInTally.Any(o =>
            string.Equals(Norm(o), Norm(c.TallyCompanyName), StringComparison.OrdinalIgnoreCase))).ToList();

        if (toSync.Count == 0)
        {
            _logger.Warn($"Master sync skipped — no mapped company currently open in Tally. Open: [{string.Join(", ", openInTally)}]");
            return;
        }

        for (int i = 0; i < toSync.Count; i++)
        {
            var company = toSync[i];
            try
            {
                // Paced, not back-to-back — hammering Tally's HTTP gateway
                // with rapid-fire requests was found to crash Tally itself
                // with a memory access violation on a client install.
                //
                // Logging BEFORE each call (not just after the batch
                // succeeds) is deliberate — a native Tally crash mid-request
                // doesn't throw a normal exception until PostXmlAsync's HTTP
                // call fails, so the last "Fetching X..." line in the Logs
                // tab is what actually pinpoints which specific query did it.
                _logger.Info($"[{company.CompanyName}] Fetching ledgers...");
                var ledgers = await _tally.GetLedgersAsync(_config.TallyUrl, company);
                // Logged immediately, not just folded into the final
                // "Ledgers +X ~Y" summary line — a sudden 0 here (Tally
                // reachable, no exception, just an empty/near-empty response)
                // is itself a red flag worth catching before it gets buried
                // among dozens of other cycles' summary lines, and is exactly
                // the kind of silent failure that doesn't show up as an error.
                if (ledgers.Count == 0)
                    _logger.Warn($"[{company.CompanyName}] Tally returned 0 ledgers — check Tally is actually open on this company and reachable.");
                else
                    _logger.Info($"[{company.CompanyName}] {ledgers.Count} ledger(s) fetched from Tally.");
                await Task.Delay(500);
                _logger.Info($"[{company.CompanyName}] Fetching stock items...");
                var (items, taxSlabRecords) = await _tally.GetStockItemsAsync(_config.TallyUrl, company);
                _logger.Info($"[{company.CompanyName}] {items.Count} stock item(s) fetched from Tally.");
                await Task.Delay(500);
                _logger.Info($"[{company.CompanyName}] Fetching godowns...");
                var godowns = await _tally.GetGodownsAsync(_config.TallyUrl, company);
                _logger.Info($"[{company.CompanyName}] {godowns.Count} godown(s) fetched from Tally.");
                await Task.Delay(500);

                _logger.Info($"[{company.CompanyName}] Saving ledgers to SQL...");
                var (lNew, lUpd) = await _sql.UpsertLedgersAsync(_connString, company.CompanyId, ledgers);
                _logger.Info($"[{company.CompanyName}] Ledgers saved: {lNew} new, {lUpd} updated.");
                _logger.Info($"[{company.CompanyName}] Saving stock items to SQL...");
                var (iNew, iUpd) = await _sql.UpsertStockItemsAsync(_connString, company.CompanyId, items);
                await _sql.UpsertStockItemTaxSlabsAsync(_connString, company.CompanyId, taxSlabRecords);
                _logger.Info($"[{company.CompanyName}] Saving godowns to SQL...");
                var (gNew, gUpd) = await _sql.UpsertGodownsAsync(_connString, company.CompanyId, godowns);

                await _sql.MarkCompanySyncedAsync(_connString, company.CompanyId);

                // Voucher inventory (last-sale-rate history) no longer runs
                // here — see RunVoucherInventorySyncAsync. A full historical
                // backfill on a company with years of vouchers can run for
                // minutes; inline here it was regularly starving order push
                // out of its own scheduled cycle (they share one lock — see
                // Start()) and delaying how fast a newly-created party even
                // got a chance to be picked up by the next master cycle.
                var msg = $"Ledgers +{lNew} ~{lUpd} | Items +{iNew} ~{iUpd} | Godowns +{gNew} ~{gUpd}";
                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "MasterSync", true, msg);
                _logger.Info($"[{company.CompanyName}] {msg}");
            }
            catch (Exception ex)
            {
                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "MasterSync", false, ex.Message);
                _logger.Error($"Master sync failed for {company.CompanyName}", ex);
            }

            if (i < toSync.Count - 1)
                await Task.Delay(800);
        }

        LastMasterSyncAt = DateTime.Now;
        NextMasterSyncAt = DateTime.Now.AddMinutes(_config.MasterSyncIntervalMinutes);
    }

    // Item rate history (VoucherInventoryEntries) for the last-sale-rate
    // convenience feature — split out from RunMasterSyncAsync so a long
    // first-time historical backfill can't hold the shared lock and delay
    // ledgers/items/godowns or order push. Triggered from FrmMain's
    // "Sync Rates" button, and optionally also on its own timer if
    // VoucherRatesSyncIntervalMinutes > 0 (0 = manual only, the default).
    private async Task RunVoucherInventorySyncAsync()
    {
        var companies = await _sql.GetActiveCompaniesAsync(_connString);
        var (reachable, openInTally) = await _tally.CheckStatusAsync(_config.TallyUrl);
        if (!reachable)
        {
            // No SQL row for this one — now that this whole method is polled
            // every few minutes (see Start()), a Tally-unreachable moment is
            // cheap and self-healing (the next poll just tries again), so
            // logging every single occurrence to SyncLogs would just be
            // noise (potentially dozens of rows overnight while Tally's
            // closed). agent.log still has it if anyone needs to look.
            _logger.Warn("Rate sync skipped — Tally unreachable.");
            return;
        }

        var toSync = companies.Where(c => openInTally.Any(o =>
            string.Equals(Norm(o), Norm(c.TallyCompanyName), StringComparison.OrdinalIgnoreCase))).ToList();

        if (toSync.Count == 0)
        {
            _logger.Warn($"Rate sync skipped — no mapped company currently open in Tally. Open: [{string.Join(", ", openInTally)}]");
            return;
        }

        // Per-company "is it actually due yet" — this method is now polled
        // every few minutes regardless of the configured interval (see
        // Start()'s comment), so without this check every poll would just
        // re-sync every open company every few minutes, defeating the whole
        // point of having an interval. Checked against real history
        // (SyncLogs), not an in-memory timestamp, so it's correct across
        // Agent restarts too — a restart doesn't reset the clock.
        var dueCompanies = new List<Company>();
        foreach (var c in toSync)
        {
            var lastSuccess = await _sql.GetLastSuccessfulSyncAsync(_connString, c.CompanyId, "RateSync");
            var due = lastSuccess == null || (DateTime.Now - lastSuccess.Value).TotalMinutes >= _config.VoucherRatesSyncIntervalMinutes;
            if (due) dueCompanies.Add(c);
        }
        toSync = dueCompanies;

        if (toSync.Count == 0) return; // nothing due yet this poll — expected most of the time, not worth a log line

        for (int i = 0; i < toSync.Count; i++)
        {
            var company = toSync[i];
            try
            {
                _logger.Info($"[{company.CompanyName}] Syncing voucher inventory ({(company.LastVoucherAlterId == null ? "full history" : "incremental")})...");
                var (vNew, vUpd, vMode) = await _voucherSync.SyncCompanyAsync(_connString, _config.TallyUrl, company);

                var msg = $"Vouchers +{vNew} ~{vUpd} ({vMode})";
                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "RateSync", true, msg);
                _logger.Info($"[{company.CompanyName}] {msg}");
            }
            catch (Exception ex)
            {
                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "RateSync", false, ex.Message);
                _logger.Error($"Rate sync failed for {company.CompanyName}", ex);
            }

            if (i < toSync.Count - 1)
                await Task.Delay(800);
        }
    }

    private async Task RunOrderCycleAsync()
    {
        // Logging BEFORE each step — this method previously had zero log
        // output until the first company-level "Pushing order..."/"Checking
        // invoice status..." line, which meant a hang anywhere in these
        // earlier SQL/Tally calls was completely invisible in the Logs tab.
        _logger.Info("Order cycle: loading active companies from SQL...");
        var allCompanies = await _sql.GetActiveCompaniesAsync(_connString);

        // Only touch companies that are actually open in Tally right now —
        // mirrors the same check RunMasterSyncAsync already does. Without
        // this, a stale/deprecated DB company row (IsActive=1 but not the
        // company currently loaded in Tally) still gets an invoice-check
        // query sent for it, which either errors or — as seen on a client
        // install — hangs until the 30s HttpClient timeout, every cycle,
        // for no useful result.
        _logger.Info("Order cycle: checking Tally status...");
        var (reachable, openInTally) = await _tally.CheckStatusAsync(_config.TallyUrl);
        if (!reachable)
        {
            _logger.Warn("Order cycle skipped — Tally unreachable.");
            return;
        }
        var companies = allCompanies.Where(c => openInTally.Any(o =>
            string.Equals(Norm(o), Norm(c.TallyCompanyName), StringComparison.OrdinalIgnoreCase))).ToList();

        _logger.Info("Order cycle: loading app settings from SQL...");
        var settings = await _sql.GetAppSettingsAsync(_connString);
        string Setting(string key, string def) => settings.TryGetValue(key, out var v) ? v : def;

        var igstLedger     = Setting("TaxLedgerIGST", "IGST");
        var cgstLedger     = Setting("TaxLedgerCGST", "CGST");
        var sgstLedger     = Setting("TaxLedgerSGST", "SGST");
        var salesLedger    = Setting("SalesLedger", "Sales");
        var roundOffLedger = Setting("TaxLedgerRoundOff", "Round Off");
        var voucherType    = Setting("DefaultVoucherType", "Sales Order");
        var fssaiUdfField  = settings.TryGetValue("TallyFssaiUdfField", out var fu) ? fu : null;
        var zoneUdfField   = settings.TryGetValue("TallyZoneUdfField", out var zu) ? zu : null;
        var soLastRateUdfField = settings.TryGetValue("TallySOLastRateUdfField", out var su) ? su : null;

        int pushed = 0, failed = 0, invoiced = 0, partiesPushed = 0, partiesFailed = 0;
        var companyList = companies.ToList();
        _logger.Info($"Order cycle: {companyList.Count} compan{(companyList.Count == 1 ? "y" : "ies")} to process.");

        for (int ci = 0; ci < companyList.Count; ci++)
        {
            var company = companyList[ci];
            _logger.Info($"[{company.CompanyName}] Loading pending orders from SQL...");
            var pending = await _sql.GetPendingOrdersAsync(_connString, company.CompanyId);
            _logger.Info($"[{company.CompanyName}] {pending.Count} pending order(s) loaded.");
            for (int i = 0; i < pending.Count; i++)
            {
                var order = pending[i];
                var isAlter = !string.IsNullOrEmpty(order.TallyVoucherNo);

                // Only bother with the lookup when the client actually has
                // this UDF configured — most installs don't, so this is a
                // no-op query-skip for them.
                if (!string.IsNullOrWhiteSpace(soLastRateUdfField) && order.Items.Count > 0)
                {
                    var lastRates = await _sql.GetLastSaleRatesAsync(_connString, company.CompanyId,
                        order.LedgerId, order.Items.Select(it => it.StockItemId));
                    foreach (var it in order.Items)
                        if (lastRates.TryGetValue(it.StockItemId, out var r)) it.LastSaleRate = r;
                }

                _logger.Info($"[{company.CompanyName}] Pushing order {order.OrderNo} ({(isAlter ? "Alter" : "Create")})...");
                var (success, message) = await _tally.PushSaleOrderAsync(
                    _config.TallyUrl, order, company.TallyCompanyName,
                    salesLedger, igstLedger, cgstLedger, sgstLedger,
                    roundOffLedger, isAlter, voucherType, isCancel: false,
                    soLastRateUdfField: soLastRateUdfField);

                await _sql.UpdateOrderPushResultAsync(_connString, order.SaleOrderId, success,
                    success ? order.OrderNo : null, message);
                await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "OrderPush", success,
                    $"Order {order.OrderNo}: {message}");

                if (success) { pushed++; _logger.Info($"Pushed {order.OrderNo} -> Tally ({(isAlter ? "Alter" : "Create")})"); }
                else { failed++; _logger.Warn($"Push failed for {order.OrderNo}: {message}"); }

                // Rapid-fire pushes with no spacing were implicated in
                // crashing Tally's process with a memory access violation.
                if (i < pending.Count - 1)
                    await Task.Delay(800);
            }

            // Orders cancelled in the app after already reaching Tally —
            // still owe Tally an ACTION="Cancel" push (see
            // GetCancelPendingOrdersAsync). Separate loop/query from the
            // pending-orders one above on purpose: cancelling flips Status
            // to Cancelled immediately in the app, so these never show up
            // in the Status=1/Pending queue at all.
            _logger.Info($"[{company.CompanyName}] Loading orders awaiting Tally cancellation...");
            var cancelPending = await _sql.GetCancelPendingOrdersAsync(_connString, company.CompanyId);
            if (cancelPending.Count > 0)
            {
                _logger.Info($"[{company.CompanyName}] {cancelPending.Count} order(s) awaiting Tally cancellation.");
                for (int i = 0; i < cancelPending.Count; i++)
                {
                    var order = cancelPending[i];
                    _logger.Info($"[{company.CompanyName}] Cancelling order {order.OrderNo} in Tally...");
                    var (success, message) = await _tally.PushSaleOrderAsync(
                        _config.TallyUrl, order, company.TallyCompanyName,
                        salesLedger, igstLedger, cgstLedger, sgstLedger,
                        roundOffLedger, isAlter: true, voucherType, isCancel: true);

                    await _sql.UpdateOrderCancelPushResultAsync(_connString, order.SaleOrderId, success, message);
                    await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "OrderCancelPush", success,
                        $"Order {order.OrderNo}: {message}");

                    if (success) _logger.Info($"Cancelled {order.OrderNo} in Tally");
                    else _logger.Warn($"Cancel push failed for {order.OrderNo}: {message}");

                    if (i < cancelPending.Count - 1)
                        await Task.Delay(800);
                }
            }

            // Manually-created parties approved in Admin > Pending Parties —
            // the web app only ever flips ApprovalStatus there (it has no
            // direct route to this client's Tally instance), so this Agent
            // is the one that actually creates them as Tally ledger masters.
            // TallyPushedAt IS NULL is what marks "approved, still owed a push".
            _logger.Info($"[{company.CompanyName}] Loading approved parties awaiting Tally push...");
            var pendingParties = await _sql.GetApprovedUnpushedManualPartiesAsync(_connString, company.CompanyId);
            if (pendingParties.Count > 0)
            {
                _logger.Info($"[{company.CompanyName}] {pendingParties.Count} approved part{(pendingParties.Count == 1 ? "y" : "ies")} awaiting Tally push.");
                foreach (var party in pendingParties)
                {
                    var (success, message) = await _tally.PushLedgerAsync(
                        _config.TallyUrl, party, company.TallyCompanyName, fssaiUdfField, zoneUdfField);

                    await _sql.InsertSyncLogAsync(_connString, company.CompanyId, "PartyApproval", success,
                        $"Party \"{party.LedgerName}\" (LedgerId {party.LedgerId}): {message}");

                    if (success)
                    {
                        await _sql.MarkLedgerPushedToTallyAsync(_connString, party.LedgerId);
                        partiesPushed++;
                        _logger.Info($"Pushed party \"{party.LedgerName}\" -> Tally");
                    }
                    else
                    {
                        partiesFailed++;
                        _logger.Warn($"Party push failed for \"{party.LedgerName}\": {message}");
                    }

                    await Task.Delay(800);
                }
            }

            _logger.Info($"[{company.CompanyName}] Loading uninvoiced synced orders from SQL...");
            var uninvoiced = await _sql.GetUninvoicedSyncedOrdersAsync(_connString, company.CompanyId);
            _logger.Info($"[{company.CompanyName}] {uninvoiced.Count} uninvoiced order(s) loaded.");
            if (uninvoiced.Count > 0)
            {
                // One Tally round-trip for this whole batch, not one per
                // order — see GetRecentSalesInvoicesAsync for why that matters.
                var fromDate = uninvoiced.Min(o => o.OrderDate);
                _logger.Info($"[{company.CompanyName}] Checking invoice status for {uninvoiced.Count} order(s), from {fromDate:dd-MMM-yyyy}...");

                // Must match every Sales-abbreviation voucher type, not just
                // the one literally named "Sales" — this company has several
                // (see the "Sales voucher types matched" line from master
                // sync). Missing this previously meant an invoice raised
                // under any other Sales-type name never matched here, so its
                // order's Invoiced status silently never got set.
                var salesTypes = await _tally.GetSalesVoucherTypeNamesAsync(_config.TallyUrl, company.TallyCompanyName);
                var invoices = await _tally.GetRecentSalesInvoicesAsync(_config.TallyUrl, company.TallyCompanyName, fromDate, salesTypes);
                _logger.Info($"[{company.CompanyName}] {invoices.Count} Sales voucher(s) fetched from Tally ({string.Join(", ", salesTypes)}) for matching.");

                int matchedThisCompany = 0;
                var unmatchedOrderNos = new List<string>();
                foreach (var order in uninvoiced)
                {
                    if (TallyService.TryMatchInvoice(invoices, order.OrderNo, out var invNo, out var invDate))
                    {
                        await _sql.UpdateOrderInvoiceStatusAsync(_connString, order.SaleOrderId, invNo, invDate);
                        invoiced++;
                        matchedThisCompany++;
                        _logger.Info($"Order {order.OrderNo} invoiced in Tally as {invNo}");
                    }
                    else
                    {
                        unmatchedOrderNos.Add(order.OrderNo);
                    }
                }

                // Quoted, side-by-side dump of what our own OrderNo strings
                // look like vs what Tally's vouchers actually carry as order
                // refs — a real mismatch (stray whitespace, case, an extra
                // character) is directly visible here without another manual
                // Postman round. Capped at 10 each so this stays readable.
                if (unmatchedOrderNos.Count > 0)
                {
                    var sampleOrders = unmatchedOrderNos.Take(10).Select(o => $"'{o}'");
                    _logger.Warn($"[{company.CompanyName}] {unmatchedOrderNos.Count} order(s) NOT matched — e.g. {string.Join(", ", sampleOrders)}" +
                        (unmatchedOrderNos.Count > 10 ? $" (+{unmatchedOrderNos.Count - 10} more)" : ""));

                    var allOrderRefs = invoices.SelectMany(inv => inv.OrderRefs).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var sampleRefs = allOrderRefs.Take(10).Select(r => $"'{r}'");
                    _logger.Info($"[{company.CompanyName}] {allOrderRefs.Count} distinct order-ref(s) found across {invoices.Count} fetched voucher(s) — e.g. {string.Join(", ", sampleRefs)}" +
                        (allOrderRefs.Count > 10 ? $" (+{allOrderRefs.Count - 10} more)" : ""));
                }

            }

            if (ci < companyList.Count - 1)
                await Task.Delay(800);
        }

        if (pushed > 0 || failed > 0 || invoiced > 0 || partiesPushed > 0 || partiesFailed > 0)
            _logger.Info($"Order cycle: {pushed} pushed, {failed} failed, {invoiced} newly invoiced, {partiesPushed} part{(partiesPushed == 1 ? "y" : "ies")} pushed, {partiesFailed} part{(partiesFailed == 1 ? "y" : "ies")} failed.");

        LastOrderCycleAt = DateTime.Now;
        NextOrderCycleAt = DateTime.Now.AddMinutes(_config.OrderPushIntervalMinutes);
    }

    private static string Norm(string? v) => (v ?? "").Trim();

    private void RaiseStatus(bool isSyncing = false)
    {
        StatusChanged?.Invoke(this, new StatusEventArgs
        {
            IsSyncing = isSyncing,
            LastMasterSyncAt = LastMasterSyncAt,
            LastOrderCycleAt = LastOrderCycleAt,
            NextMasterSyncAt = NextMasterSyncAt,
            NextOrderCycleAt = NextOrderCycleAt
        });
    }
}
