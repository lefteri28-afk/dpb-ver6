using System;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BTCPayServer.Plugins.DigitalPennyBin;

public class Plugin : BaseBTCPayServerPlugin
{
    public override string Identifier => "BTCPayServer.Plugins.DigitalPennyBin";
    public override string Name => "Digital Penny Bin";
    public override string Description => "Idempotent rolling-bin ledger and settlement bridge.";

    public override void Execute(IServiceCollection services)
    {
        services.AddSingleton<DpbLedgerDataSourceProvider>();
        services.AddSingleton(sp => sp.GetRequiredService<DpbLedgerDataSourceProvider>().DataSource);
        services.AddSingleton<DpbLedgerService>();
        services.AddHostedService<InvoiceEventWatcher>();
    }
}

public sealed class DpbLedgerDataSourceProvider : IAsyncDisposable
{
    public NpgsqlDataSource DataSource { get; }

    public DpbLedgerDataSourceProvider()
    {
        var connString = Environment.GetEnvironmentVariable("DPB_PG_CONN")
            ?? Environment.GetEnvironmentVariable("BTCPAY_POSTGRES")
            ?? "User ID=postgres;Include Error Detail=true;Host=127.0.0.1;Port=39372;Database=dpb_test";

        DataSource = NpgsqlDataSource.Create(connString);
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();
}
