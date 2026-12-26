# Digital Penny Bin (`dpb-plugin`) for BTCPay Server

**The industry's first decentralized, settlement-less payment engine.**

The future of the digital dollar begins with a digital penny. Imagine the classic "leave a penny/take a penny" bin often found sitting next to a cash register. Now, imagine millions of these bins sitting at cash registers around the country. Digital Penny Bin (DPB) takes that exact concept into the digital world—tokenizing spare change from everyday transactions and recirculating it to create the first true money-sharing economy.

This repository (`lefteri28-afk/dpb-ver6`, working directory `/home/lefteri28/dpb-plugin`) implements `BTCPayServer.Plugins.DigitalPennyBin` on **.NET 10.0** for **BTCPay Server (`2.4.5`)**, pairing a PostgreSQL-backed `DpbLedgerService` (`NpgsqlDataSource`) and `InvoiceEventWatcher` so ledger balances, postings, reversals, and Lightning settlements stay consistent across server restarts.

> **Status:** Active RegTest verification and Plugin Builder packaging prep. Contributions are welcome for concurrency review, test coverage, and security hardening.

---

## Architecture & Core Components

- **Rounding & Rollover Engine (`$0.00–$0.99` whole-dollar mode):**
  - For a raw transaction amount with a fractional part, `delta` is the amount needed to round up to the next whole dollar (`0.00` when already an exact whole dollar).
  - `sum = current_bin + delta`. When `sum >= $1.00`, `rolled` is set to `true` and `bin_after = sum - $1.00`; otherwise `rolled` is `false` and `bin_after = sum`.
- **`DpbLedgerService` (`NpgsqlDataSource`):**
  - Executes transactional ledger commands (`LedgerCommand` / `LedgerResult`) against PostgreSQL using `SELECT ... FOR UPDATE`, leg-count validation (3 legs for `ISSUE`; 2 legs for `REDEEM`, `REVERSE`, and `SETTLE`), and reversal tracking (`reverses_tx_id`).
  - Enforces zero-sum conservation (`SUM(delta_minor) = 0`) across postings and maintains account balances.
- **`InvoiceEventWatcher`:**
  - Subscribes to BTCPay Server `InvoiceEvent` signals (`PaidInFull`, `Completed`, `MarkedCompleted`).
  - Derives idempotent keys (`btcpay:invoice:{id}:InvoiceSettled`) so duplicate invoice events do not double-post.
- **`DpbLedgerDataSourceProvider` & `Plugin`:**
  - Configures PostgreSQL connectivity in `Plugin.cs` for non-blocking startup and clean shutdown.
- **HTTP Status & Ledger Endpoint:**
  - Exposes live state at `http://127.0.0.1:23002/plugins/digital-penny-bin` (and supports test ledger queries).

## PostgreSQL Schema

Current tables used by the plugin and verification suite:

- `dpb_accounts`
- `dpb_transactions`
- `dpb_postings`
- `dpb_account_balances`
- `dpb_lightning_settlements`

This replaces the earlier `dpb_ledger_entries` and `dpb_seen_invoices` table layout.

---

## Local RegTest Stack & Configuration

Verified local RegTest environment running on `.NET 10` (`/home/lefteri28/.dotnet`) inside the Linux environment (`lefteri28@penguin`):

| Service | Version / Runtime | Endpoint / Database | Notes |
| :--- | :--- | :--- | :--- |
| `bitcoind` (`-regtest`) | RegTest node | `127.0.0.1:18443` | Mined past initial block download (`"initialblockdownload": false`) |
| `NBXplorer` | `2.6.19` (.NET 10) | `127.0.0.1:24446` | Config in `~/.nbxplorer/RegTest/settings.config` |
| PostgreSQL | Local server | `127.0.0.1:5432`, DB `btcpay_regtest` | `postgres` role password set to `regtestpass` |
| `BTCPayServer` | `2.4.5` (.NET 10) | `127.0.0.1:23002` | Built under `~/dpb-plugin/submodules/btcpayserver/BTCPayServer` |
| `BTCPayServer.Plugins.DigitalPennyBin.dll` | .NET 10.0 plugin | Deployed to `~/.btcpayserver/Plugins/` | Loads `DpbLedgerService` and `InvoiceEventWatcher` |

### PostgreSQL Connection & Auth Alignment

Prefer `DPB_PG_CONN` for plugin-specific configuration, with `BTCPAY_POSTGRES` as the host fallback where applicable (avoid hardcoding credentials or local ports in source):

    export DPB_PG_CONN="User ID=postgres;Password=regtestpass;Host=127.0.0.1;Port=5432;Database=btcpay_regtest"
    export BTCPAY_POSTGRES="$DPB_PG_CONN"

---

## Verified RegTest & Ledger Checks

### 1. Live Endpoint Output (`/plugins/digital-penny-bin`)

    Digital Penny Bin Plugin is active and running!
    Current bin: $0.63
    Recorded sequences: 3
    seq=1 | raw=$2.10 | delta=$0.90 | bin=$0.05 | rolled=True | src=http
    seq=2 | raw=$2.10 | delta=$0.90 | bin=$0.95 | rolled=False | src=invoice_paidInFull:2rYrr4WPBad1jGDT1Jvbdx
    seq=3 | raw=$2.32 | delta=$0.68 | bin=$0.63 | rolled=True | src=invoice_markedComplete:6Nr2ecKLEBqoXMQcmv2LRo

### 2. PostgreSQL Integrity Queries

    PG="psql -h 127.0.0.1 -p 5432 -U postgres -d btcpay_regtest"

    # Global net across all postings (must be 0)
    $PG -c "SELECT COALESCE(SUM(delta_minor), 0) AS global_net_minor FROM dpb_postings;"

    # Any unbalanced tx_id (must return 0 rows)
    $PG -c "SELECT tx_id, COUNT(*) AS legs, SUM(delta_minor) AS net_minor
            FROM dpb_postings
            GROUP BY tx_id
            HAVING SUM(delta_minor) <> 0;"

    # Transaction vs. posting counts by type and status
    $PG -c "SELECT t.tx_type, t.status, COUNT(DISTINCT t.tx_id) AS txs, COUNT(p.*) AS postings
            FROM dpb_transactions t
            LEFT JOIN dpb_postings p ON p.tx_id = t.tx_id
            GROUP BY t.tx_type, t.status
            ORDER BY t.tx_type, t.status;"

### 3. RegTest `bitcoin-cli` Tips

On RegTest, fee estimation may fail (`error code: -6: Fee estimation failed. Fallbackfee is disabled.`) unless you pass `-named` with `fee_rate` or enable fallback fees:

    bitcoin-cli -regtest -named sendtoaddress \
      address="<BCRT_ADDRESS>" \
      amount=<BTC_AMOUNT> \
      fee_rate=1 && \
    bitcoin-cli -regtest generatetoaddress 1 "$(bitcoin-cli -regtest getnewaddress)"

---

## Building, Submodules & BTCPay Server Plugin Development

See the BTCPay Server plugin documentation for full developer guidance.

### Requirements

- .NET SDK 10.0 or later
- Git with submodule support
- Docker (for running BTCPay Server test/development dependencies when using `docker compose`)

### Cloning & Updating `submodules/btcpayserver`

    git clone --recurse-submodules https://github.com/lefteri28-afk/dpb-ver6.git
    cd dpb-ver6
    git submodule update --init --recursive

To update the `btcpayserver` submodule to the latest tagged release:

    cd submodules/btcpayserver
    git fetch --tags
    latest_tag=$(
      git tag -l 'v[0-9]*.[0-9]*.[0-9]*' \
        | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' \
        | sort -V \
        | tail -n 1
    )
    git checkout "$latest_tag"
    cd ../..

Update `PluginDependency` in `Plugin.cs` to match the fetched BTCPay Server version, update `Product`, `Description`, and `Version` in your `.csproj`, verify with `dotnet build`, and deploy `BTCPayServer.Plugins.DigitalPennyBin.dll` into `~/.btcpayserver/Plugins/`.

Keep standalone harnesses (such as `DpbPosSidecar`) and local test databases separated from the plugin assembly when packaging for BTCPay Server Plugin Builder.

### Debugging & Adding Plugin Code

- Register the plugin in a template/dev setup via `./plugin-register.sh` or launch `BTCPayServer` (`Bitcoin-HTTPS` profile) after starting development dependencies (`cd submodules/btcpayserver/BTCPayServer.Tests && docker compose up -d dev`).
- Place area views under `Plugins/{AreaName}/Views` (using `Plugin.ViewsDirectory` for account-menu or out-of-area UI extensions), and register services, controllers, hosted services, or migrations in `Plugin.Execute`.
- Review `LICENSE`, `.csproj` package metadata, and reference examples in BTCPay Server plugins or `submodules/btcpayserver/BTCPayServer/Plugins`.

### Contributing & Next Steps

- Concurrency and locking review around `DpbLedgerService` reads, writes, reversals, and rollovers.
- Clean `.csproj` metadata and release notes for upstream NuGet advisories (such as `NU1902`/`NU1903` from pinned dependency graphs).
- Expanded unit and integration test coverage for rounding edge cases (`$0.00` deltas, exact `$1.00` rollovers, duplicate invoice events, and restart recovery).
- Security hardening, configuration validation, and policy confirmation on whether `dpb_lightning_settlements.fee_minor` remains outside `dpb_postings`.
