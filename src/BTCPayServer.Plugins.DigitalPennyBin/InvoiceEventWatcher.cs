using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Events;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.DigitalPennyBin;

public class InvoiceEventWatcher : IHostedService, IDisposable
{
    private readonly EventAggregator _eventAggregator;
    private readonly DpbLedgerService _ledger;
    private readonly ILogger<InvoiceEventWatcher> _logger;
    private IDisposable? _subscription;

    public InvoiceEventWatcher(
        EventAggregator eventAggregator,
        DpbLedgerService ledger,
        ILogger<InvoiceEventWatcher> logger)
    {
        _eventAggregator = eventAggregator;
        _ledger = ledger;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = _eventAggregator.Subscribe<InvoiceEvent>(OnInvoiceEvent);
        _logger.LogInformation("DigitalPennyBin InvoiceEventWatcher subscribed to InvoiceEvent.");
        return Task.CompletedTask;
    }

    private void OnInvoiceEvent(InvoiceEvent evt)
    {
        try
        {
            if (evt?.Invoice is null)
                return;

            bool isCompletionEvent =
                evt.EventCode == InvoiceEventCode.Completed ||
                evt.EventCode == InvoiceEventCode.MarkedCompleted ||
                evt.EventCode == InvoiceEventCode.PaidInFull;

            if (!isCompletionEvent)
                return;

            decimal amount = evt.Invoice.Price;
            if (amount <= 0m)
                return;

            string eventName = string.IsNullOrWhiteSpace(evt.Name) ? evt.EventCode.ToString() : evt.Name;
            if (!_ledger.TryRecordInvoiceOnce(evt.Invoice.Id, eventName, amount))
                return;

            _logger.LogInformation(
                "DigitalPennyBin recorded invoice {InvoiceId} ({EventName}) amount={Amount} {Currency}",
                evt.Invoice.Id,
                eventName,
                amount,
                evt.Invoice.Currency);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DigitalPennyBin failed while handling InvoiceEvent for invoice {InvoiceId}.", evt?.Invoice?.Id);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }
}
