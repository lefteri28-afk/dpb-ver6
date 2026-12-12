# Digital Penny Bin (`dpb-plugin`) for BTCPay Server

**The industry's first decentralized, settlement-less payment engine.**

The future of the digital dollar begins with a digital penny. Imagine the classic "leave a penny/take a penny" bin often found sitting next to a cash register. Now, imagine millions of these bins sitting at cash registers around the country. Digital Penny Bin (DPB) takes that exact concept into the digital world—tokenizing spare change from everyday transactions and recirculating it to create the first true money-sharing economy.

This repository (`dpb-plugin`) implements `BTCPayServer.Plugins.DigitalPennyBin` on **.NET 10.0** for **BTCPay Server (`2.4.5`)**, pairing a singleton `DpbLedgerService` and `InvoiceEventWatcher` with **PostgreSQL (`Npgsql`)** persistence so ledger sequences, rollover flags, and seen invoice events survive server restarts.

> **Status:** Early pre-production / active RegTest verification. Contributions are welcome for concurrency review, test coverage, and security hardening.

## Architecture & Core Components

- **Rounding & Rollover Engine (`$0.00–$0.99` whole-dollar mode):**
  - For a raw transaction amount with a fractional part, `delta` is the amount needed to round up to the next whole dollar (`0.00` when already an exact whole dollar).
  - `sum = current_bin + delta`. When `sum >= $1.00`, `rolled` is set to `true` and `bin_after = sum - $1.00`; otherwise `rolled` is `false` and `bin_after = sum`.
- **`DpbLedgerService` (Singleton):**
  - Uses `Npgsql` against PostgreSQL (`btcpay_regtest` in RegTest) to auto-initialize and persist `dpb_ledger_entries` and `dpb_seen_invoices`.
  - Maintains ordered sequence numbers (`seq`), `raw_amount`, `delta_amount`, `bin_after`, `rolled`, `source_tag`, `formatted_line`, and `created_at`.
  - Reloads persisted entries on startup so in-memory state stays aligned with PostgreSQL across `BTCPayServer` restarts.
- **`InvoiceEventWatcher`:**
  - Subscribes to BTCPay Server `InvoiceEvent` signals (`PaidInFull`, `Completed`, `MarkedCompleted`).
  - Uses `dpb_seen_invoices` (`invoice_id`, `event_name`, `seen_at`) to deduplicate invoice events idempotently.
- **HTTP Status & Ledger Endpoint:**
  - Exposes live state at `http://127.0.0.1:23002/plugins/digital-penny-bin` (and supports test ledger queries).

## Local RegTest Stack & Configuration

| Service | Version / Runtime | Endpoint / Database | Notes |
| :--- | :--- | :--- | :--- |
| `bitcoind` (`-regtest`) | RegTest node | `127.0.0.1:18443` | Mined past initial block download (`"initialblockdownload": false`) |
| `NBXplorer` | `2.6.19` (.NET 10) | `127.0.0.1:24446` | Config in `~/.nbxplorer/RegTest/settings.config` |
| PostgreSQL | Local server | `127.0.0.1:5432`, DB `btcpay_regtest` | `postgres` role password set to `regtestpass` |
| `BTCPayServer` | `2.4.5` (.NET 10) | `127.0.0.1:23002` | Built under `~/dpb-plugin/submodules/btcpayserver/BTCPayServer` |
| `BTCPayServer.Plugins.DigitalPennyBin.dll` | .NET 10.0 plugin | Deployed to `~/.btcpayserver/Plugins/` | Loads `DpbLedgerService` and `InvoiceEventWatcher` |

## Verified RegTest Results

- Endpoint `/plugins/digital-penny-bin`: `Current bin: $0.63`, `Recorded sequences: 3` (`seq=1` HTTP `$2.10` -> `bin=$0.05`, `seq=2` `invoice_paidInFull:2rYrr4WPBad1jGDT1Jvbdx` `$2.10` -> `bin=$0.95`, `seq=3` `invoice_markedComplete:6Nr2ecKLEBqoXMQcmv2LRo` `$2.32` -> `bin=$0.63`, `rolled=True`).
- PostgreSQL (`btcpay_regtest`): `dpb_ledger_entries` (3 rows) and `dpb_seen_invoices` (2 rows) verified.
