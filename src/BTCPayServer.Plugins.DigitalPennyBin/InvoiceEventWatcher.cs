using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Events;
using BTCPayServer.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.DigitalPennyBin;

public class InvoiceEventWatcher : IHostedService, IDisposable
{
    private static readonly Guid CustomerAccountId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BinPoolAccountId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly EventAggregator _eventAggregator;
    private readonly NpgsqlDataSource _dataSource;
    private readonly DpbLedgerService _ledger;
    private readonly ILogger<InvoiceEventWatcher> _logger;
    private IDisposable? _subscription;

    public InvoiceEventWatcher(EventAggregator eventAggregator, NpgsqlDataSource dataSource, DpbLedgerService ledger, ILogger<InvoiceEventWatcher> logger)
    {
        _eventAggregator = eventAggregator; _dataSource = dataSource; _ledger = ledger; _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = _eventAggregator.Subscribe<InvoiceEvent>(OnInvoiceEvent);
        return Task.CompletedTask;
    }

    private void OnInvoiceEvent(InvoiceEvent evt) => _ = Task.Run(async () =>
    {
        try
        {
            if (evt?.Invoice is null) return;
            if (evt.EventCode is not (InvoiceEventCode.Completed or InvoiceEventCode.MarkedCompleted or InvoiceEventCode.PaidInFull)) return;
            long checkoutMinor = (long)Math.Round(evt.Invoice.Price * 100m, MidpointRounding.AwayFromZero);
            if (checkoutMinor <= 0) return;

            const long stepMinor = 100L;
            var merchantId = await ResolveMerchantAccountIdAsync(evt.Invoice.StoreId, CancellationToken.None);
            if (merchantId is null) return;

            var startBin = await ReadCustomerBinMinorAsync(CustomerAccountId, stepMinor, CancellationToken.None);
            var total = checked(startBin + checkoutMinor);
            var rolledMinor = (total / stepMinor) * stepMinor;
            var endBinMinor = total % stepMinor;
            var clearingMinor = -(endBinMinor + (-rolledMinor));
            var meta = JsonSerializer.Serialize(new { store_id = evt.Invoice.StoreId, invoice_id = evt.Invoice.Id, checkout_minor = checkoutMinor, rolled_minor = rolledMinor, ending_bin_minor = endBinMinor });

            var cmd = new LedgerCommand(Guid.NewGuid(), DpbTxType.ISSUE, $"btcpay:invoice:{evt.Invoice.Id}:InvoiceSettled",
                "btcpay-invoice-event", evt.Invoice.Id, null,
                new List<LedgerLeg> { new(CustomerAccountId, endBinMinor, "CUSTOMER_BIN_CREDIT"), new(merchantId.Value, -rolledMinor, "MERCHANT_FUNDING_OBLIGATION"), new(BinPoolAccountId, clearingMinor, "BIN_ROLLOVER_CLEARING") }, meta);
            await _ledger.ExecuteAsync(cmd, CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogError(ex, "DPB InvoiceEvent failed for {InvoiceId}", evt?.Invoice?.Id); }
    });

    private async Task<Guid?> ResolveMerchantAccountIdAsync(string storeId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT account_id FROM dpb_accounts WHERE external_ref = @ref AND account_type = 'MERCHANT' LIMIT 1;", conn);
        cmd.Parameters.AddWithValue("ref", storeId);
        return await cmd.ExecuteScalarAsync(ct) is Guid id ? id : null;
    }

    private async Task<long> ReadCustomerBinMinorAsync(Guid accountId, long stepMinor, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT available_minor FROM dpb_account_balances WHERE account_id = @id;", conn);
        cmd.Parameters.AddWithValue("id", accountId);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? 0L : Math.Max(0L, Convert.ToInt64(v) % stepMinor);
    }

    public Task StopAsync(CancellationToken cancellationToken) { _subscription?.Dispose(); _subscription = null; return Task.CompletedTask; }
    public void Dispose() => _subscription?.Dispose();
}
