# Digital Penny Bin (`dpb-plugin`) for BTCPay Server

**The industry's first decentralized, settlement-less payment engine.**

The future of the digital dollar begins with a digital penny. Imagine the classic "leave a penny/take a penny" bin often found sitting next to a cash register. Now, imagine millions of these bins sitting at cash registers around the country. Digital Penny Bin (DPB) takes that exact concept into the digital world—tokenizing spare change from everyday transactions and recirculating it to create the first true money-sharing economy.

This repository (`lefteri28-afk/dpb-ver6`, working directory `/home/lefteri28/dpb-plugin`) implements `BTCPayServer.Plugins.DigitalPennyBin` on **.NET 10.0** for **BTCPay Server (`2.4.5`)**, pairing a singleton `DpbLedgerService` and `InvoiceEventWatcher` with **PostgreSQL (`Npgsql`)** persistence so ledger sequences, rollover flags, and seen invoice events survive server restarts.

> **Status:** Early pre-production / active RegTest verification. Contributions are welcome for concurrency review, test coverage, and security hardening.

---

## Architecture & Core Components

* **Rounding & Rollover Engine (`$0.00–$0.99` whole-dollar mode):**
  * For a raw transaction amount with a fractional part, `delta` is the amount needed to round up to the next whole dollar (`0.00` when already an exact whole dollar).
  * `sum = current_bin + delta`. When `sum >= $1.00`, `rolled` is set to `true` and `bin_after = sum - $1.00`; otherwise `rolled` is `false` and `bin_after = sum`.
* **`DpbLedgerService` (Singleton):**
  * Uses `Npgsql` against PostgreSQL (`btcpay_regtest` in RegTest) to auto-initialize and persist `dpb_ledger_entries` and `dpb_seen_invoices`.
  * Maintains ordered sequence numbers (`seq`), `raw_amount`, `delta_amount`, `bin_after`, `rolled`, `source_tag`, `formatted_line`, and `created_at`.
  * Reloads persisted entries on startup so in-memory state stays aligned with PostgreSQL across `BTCPayServer` restarts.
* **`InvoiceEventWatcher`:**
  * Subscribes to BTCPay Server `InvoiceEvent` signals (`PaidInFull`, `Completed`, `MarkedCompleted`).
  * Uses `dpb_seen_invoices` (`invoice_id`, `event_name`, `seen_at`) to deduplicate invoice events idempotently.
* **HTTP Status & Ledger Endpoint:**
  * Exposes live state at `[http://127.0.0.1:23002/plugins/digital-penny-bin](http://127.0.0.1:23002/plugins/digital-penny-bin)` (and supports test ledger queries).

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

To avoid PostgreSQL `28P01` authentication errors, align the local `postgres` user password with `~/.nbxplorer/RegTest/settings.config` (`regtestpass`) and export `BTCPAY_POSTGRES` before launching `BTCPayServer`:

~~~bash
export BTCPAY_POSTGRES="User ID=postgres;Password=regtestpass;Host=127.0.0.1;Port=5432;Database=btcpay_regtest"

~~~
---
## Verified RegTest End-to-End Test Results

### 1. Live Endpoint Output (/plugins/digital-penny-bin)
~~~text
Digital Penny Bin Plugin is active and running!
Current bin: $0.63
Recorded sequences: 3
seq=1 | raw=$2.10 | delta=$0.90 | bin=$0.05 | rolled=True | src=http
seq=2 | raw=$2.10 | delta=$0.90 | bin=$0.95 | rolled=False | src=invoice_paidInFull:2rYrr4WPBad1jGDT1Jvbdx
seq=3 | raw=$2.32 | delta=$0.68 | bin=$0.63 | rolled=True | src=invoice_markedComplete:6Nr2ecKLEBqoXMQcmv2LRo
~~~

### 2. PostgreSQL Tables (btcpay_regtest)
~~~text
Inspect dpb_ledger_entries and dpb_seen_invoices:

PGPASSWORD=regtestpass psql -h 127.0.0.1 -p 5432 -U postgres -d btcpay_regtest \
  -c "SELECT seq, raw_amount, delta_amount, bin_after, rolled, source_tag FROM dpb_ledger_entries ORDER BY seq;" \
  -c "SELECT * FROM dpb_seen_invoices ORDER BY seen_at;"

Verified dpb_ledger_entries rows:seqraw_amountdelta_amountbin_afterrolledsource_tag12.100.900.05thttp22.100.900.95finvoice_paidInFull:2rYrr4WPBad1jGDT1Jvbdx32.320.680.63tinvoice_markedComplete:6Nr2ecKLEBqoXMQcmv2LRo

seq,raw_amount,delta_amount,bin_after,rolled,source_tag
1,2.10,0.90,0.05,t,http
2,2.10,0.90,0.95,f,invoice_paidInFull:2rYrr4WPBad1jGDT1Jvbdx
3,2.32,0.68,0.63,t,invoice_markedComplete:6Nr2ecKLEBqoXMQcmv2LRo

Verified dpb_seen_invoices rows:
invoice_id,event_name,seen_at
2rYrr4WPBad1jGDT1Jvbdx,invoice_paidInFull,2026-12-12 11:25:03.409078-08
6Nr2ecKLEBqoXMQcmv2LRo,invoice_markedComplete,2026-12-12 11:38:31.335523-08
~~~

### 3. RegTest bitcoin-cli Tips
On RegTest, fee estimation may fail (error code: -6: Fee estimation failed. Fallbackfee is disabled.) unless you pass -named with fee_rate or enable fallback fees:
```bash

bitcoin-cli -regtest -named sendtoaddress \
  address="<BCRT_ADDRESS>" \
  amount=<BTC_AMOUNT> \
  fee_rate=1 && \
bitcoin-cli -regtest generatetoaddress 1 "$(bitcoin-cli -regtest getnewaddress)"

```
---

## Building, Submodules & BTCPay Server Plugin Development

See the BTCPay Server plugin documentation for full developer guidance.

Requirements
.NET SDK 10.0 or later

Git with submodule support

Docker (for running BTCPay Server test/development dependencies when using docker compose)

### Cloning & Updating submodules/btcpayserver

git clone --recurse-submodules [https://github.com/lefteri28-afk/dpb-ver6.git](https://github.com/lefteri28-afk/dpb-ver6.git)
cd dpb-ver6
git submodule update --init --recursive

To update the btcpayserver submodule to the latest tagged release:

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

Update PluginDependency in Plugin.cs to match the fetched BTCPay Server version, update Product, Description, and Version in your .csproj, verify with dotnet build, and deploy BTCPayServer.Plugins.DigitalPennyBin.dll into ~/.btcpayserver/Plugins/.

### Debugging & Adding Plugin Code
Register the plugin in a template/dev setup via ./plugin-register.sh or launch BTCPayServer (Bitcoin-HTTPS profile) after starting development dependencies (cd submodules/btcpayserver/BTCPayServer.Tests && docker compose up -d dev).

Place area views under Plugins/{AreaName}/Views (using Plugin.ViewsDirectory for account-menu or out-of-area UI extensions), and register services, controllers, hosted services, or migrations in Plugin.Execute.

Review LICENSE, .csproj package metadata, and reference examples in BTCPay Server plugins or submodules/btcpayserver/BTCPayServer/Plugins.

### Contributing & Next Steps
Concurrency and locking review around singleton DpbLedgerService reads, writes, and rollovers.
 in the plugin `.csproj` file.

Expanded unit and integration test coverage for rounding edge cases ($0.00 deltas, exact $1.00 rollovers, duplicate invoice events, and restart recovery).

Security hardening and configuration validation for production deployments.
