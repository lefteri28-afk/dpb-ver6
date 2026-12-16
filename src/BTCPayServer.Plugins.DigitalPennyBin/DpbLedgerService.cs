using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.DigitalPennyBin;

public class DpbLedgerService
{
    private const decimal Step = 1.00m;

    private readonly object _lock = new();
    private readonly List<string> _entries = new();
    private readonly ILogger<DpbLedgerService> _logger;
    private readonly string? _connectionString;

    private decimal _currentBin = 0.00m;
    private int _nextSeq = 1;
    private bool _initialized;

    public DpbLedgerService(IConfiguration configuration, ILogger<DpbLedgerService> logger)
    {
        _logger = logger;
        _connectionString = ResolveConnectionString(configuration);
    }

    private static string? ResolveConnectionString(IConfiguration configuration)
    {
        string? envPostgres = Environment.GetEnvironmentVariable("BTCPAY_POSTGRES");
        if (!string.IsNullOrWhiteSpace(envPostgres))
            return envPostgres;

        return configuration["BTCPAY_POSTGRES"]
            ?? configuration["Postgres"]
            ?? configuration["ConnectionStrings:Postgres"];
    }

    private void EnsureInitializedLocked()
    {
        if (_initialized)
            return;

        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            _initialized = true;
            _logger.LogWarning("DigitalPennyBin running in memory-only mode; no PostgreSQL connection string found.");
            return;
        }

        try
        {
            using var conn = new NpgsqlConnection(_connectionString);
            conn.Open();

            using (var createCmd = conn.CreateCommand())
            {
                createCmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS dpb_ledger_entries (
                        seq INTEGER PRIMARY KEY,
                        raw_amount NUMERIC(18, 2) NOT NULL,
                        delta_amount NUMERIC(18, 2) NOT NULL,
                        bin_after NUMERIC(18, 2) NOT NULL,
                        rolled BOOLEAN NOT NULL,
                        source_tag TEXT NULL,
                        formatted_line TEXT NOT NULL,
                        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );

                    CREATE TABLE IF NOT EXISTS dpb_seen_invoices (
                        invoice_id TEXT PRIMARY KEY,
                        event_name TEXT NOT NULL,
                        seen_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );
                    """;
                createCmd.ExecuteNonQuery();
            }

            _entries.Clear();
            _currentBin = 0.00m;
            int maxSeq = 0;

            using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.CommandText = "SELECT seq, formatted_line, bin_after FROM dpb_ledger_entries ORDER BY seq ASC;";
                using var reader = selectCmd.ExecuteReader();
                while (reader.Read())
                {
                    int seq = reader.GetInt32(0);
                    string line = reader.GetString(1);
                    decimal binAfter = decimal.Round(reader.GetDecimal(2), 2, MidpointRounding.AwayFromZero);

                    _entries.Add(line);
                    _currentBin = binAfter;
                    if (seq > maxSeq)
                        maxSeq = seq;
                }
            }

            _nextSeq = Math.Max(maxSeq, _entries.Count) + 1;
            _initialized = true;

            _logger.LogInformation(
                "DigitalPennyBin loaded {Count} persisted sequences from PostgreSQL (next seq: {NextSeq}, current bin: ${Bin:0.00}).",
                _entries.Count,
                _nextSeq,
                _currentBin);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DigitalPennyBin failed to initialize PostgreSQL persistence; will retry on next operation.");
        }
    }

    public bool TryRecordInvoiceOnce(string invoiceId, string eventName, decimal rawAmount)
    {
        if (string.IsNullOrWhiteSpace(invoiceId) || rawAmount <= 0m)
            return false;

        string tag = $"{eventName}:{invoiceId}";

        lock (_lock)
        {
            EnsureInitializedLocked();

            decimal normalizedRaw = decimal.Round(rawAmount, 2, MidpointRounding.AwayFromZero);
            if (normalizedRaw <= 0m)
                return false;

            var (delta, nextBin, rolled, line) = ComputeNextEntryLocked(normalizedRaw, overrideBin: null, sourceTag: tag);

            if (string.IsNullOrWhiteSpace(_connectionString))
            {
                _entries.Add(line);
                _currentBin = nextBin;
                _nextSeq++;
                return true;
            }

            try
            {
                using var conn = new NpgsqlConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();

                int seenRows;
                using (var seenCmd = conn.CreateCommand())
                {
                    seenCmd.Transaction = tx;
                    seenCmd.CommandText = """
                        INSERT INTO dpb_seen_invoices (invoice_id, event_name)
                        VALUES (@invoiceId, @eventName)
                        ON CONFLICT (invoice_id) DO NOTHING;
                        """;
                    seenCmd.Parameters.AddWithValue("invoiceId", invoiceId);
                    seenCmd.Parameters.AddWithValue("eventName", eventName);
                    seenRows = seenCmd.ExecuteNonQuery();
                }

                if (seenRows == 0)
                {
                    tx.Commit();
                    return false;
                }

                int seqToUse = _nextSeq;
                using (var ledgerCmd = conn.CreateCommand())
                {
                    ledgerCmd.Transaction = tx;
                    ledgerCmd.CommandText = """
                        INSERT INTO dpb_ledger_entries (seq, raw_amount, delta_amount, bin_after, rolled, source_tag, formatted_line)
                        VALUES (@seq, @rawAmount, @deltaAmount, @binAfter, @rolled, @sourceTag, @formattedLine);
                        """;
                    ledgerCmd.Parameters.AddWithValue("seq", seqToUse);
                    ledgerCmd.Parameters.AddWithValue("rawAmount", normalizedRaw);
                    ledgerCmd.Parameters.AddWithValue("deltaAmount", delta);
                    ledgerCmd.Parameters.AddWithValue("binAfter", nextBin);
                    ledgerCmd.Parameters.AddWithValue("rolled", rolled);
                    ledgerCmd.Parameters.AddWithValue("sourceTag", tag);
                    ledgerCmd.Parameters.AddWithValue("formattedLine", line);
                    ledgerCmd.ExecuteNonQuery();
                }

                tx.Commit();

                _entries.Add(line);
                _currentBin = nextBin;
                _nextSeq = seqToUse + 1;
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DigitalPennyBin failed to atomically record invoice {InvoiceId} ({EventName}) in PostgreSQL.", invoiceId, eventName);
                return false;
            }
        }
    }

    public string Apply(decimal? amount = null, decimal? bin = null, bool reset = false, string? sourceTag = null)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();

            if (reset)
            {
                if (!string.IsNullOrWhiteSpace(_connectionString))
                {
                    try
                    {
                        using var conn = new NpgsqlConnection(_connectionString);
                        conn.Open();
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "TRUNCATE TABLE dpb_ledger_entries, dpb_seen_invoices RESTART IDENTITY;";
                        cmd.ExecuteNonQuery();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "DigitalPennyBin failed to reset PostgreSQL ledger tables.");
                        throw;
                    }
                }

                _entries.Clear();
                _currentBin = 0.00m;
                _nextSeq = 1;
            }

            if (amount.HasValue)
            {
                decimal normalizedRaw = decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero);
                if (normalizedRaw < 0m)
                    throw new ArgumentOutOfRangeException(nameof(amount), "Amount cannot be negative.");

                var (delta, nextBin, rolled, line) = ComputeNextEntryLocked(normalizedRaw, bin, sourceTag);
                int seqToUse = _nextSeq;

                if (!string.IsNullOrWhiteSpace(_connectionString))
                {
                    try
                    {
                        using var conn = new NpgsqlConnection(_connectionString);
                        conn.Open();
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = """
                            INSERT INTO dpb_ledger_entries (seq, raw_amount, delta_amount, bin_after, rolled, source_tag, formatted_line)
                            VALUES (@seq, @rawAmount, @deltaAmount, @binAfter, @rolled, @sourceTag, @formattedLine);
                            """;
                        cmd.Parameters.AddWithValue("seq", seqToUse);
                        cmd.Parameters.AddWithValue("rawAmount", normalizedRaw);
                        cmd.Parameters.AddWithValue("deltaAmount", delta);
                        cmd.Parameters.AddWithValue("binAfter", nextBin);
                        cmd.Parameters.AddWithValue("rolled", rolled);
                        cmd.Parameters.AddWithValue("sourceTag", string.IsNullOrWhiteSpace(sourceTag) ? DBNull.Value : sourceTag);
                        cmd.Parameters.AddWithValue("formattedLine", line);
                        cmd.ExecuteNonQuery();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "DigitalPennyBin failed to persist sequence {Seq} to PostgreSQL.", seqToUse);
                        throw;
                    }
                }

                _entries.Add(line);
                _currentBin = nextBin;
                _nextSeq = seqToUse + 1;
            }

            var sb = new StringBuilder();
            sb.AppendLine("Digital Penny Bin Plugin is active and running!");
            sb.AppendLine($"Current bin: ${_currentBin:0.00}");
            sb.AppendLine($"Recorded sequences: {_entries.Count}");
            foreach (var entry in _entries)
            {
                sb.AppendLine(entry);
            }
            return sb.ToString();
        }
    }

    private (decimal Delta, decimal NextBin, bool Rolled, string FormattedLine) ComputeNextEntryLocked(
        decimal normalizedRaw,
        decimal? overrideBin,
        string? sourceTag)
    {
        decimal remainder = normalizedRaw % Step;
        decimal delta = remainder == 0m
            ? 0.00m
            : decimal.Round(Step - remainder, 2, MidpointRounding.AwayFromZero);

        decimal startBin = overrideBin.HasValue
            ? decimal.Round(Math.Clamp(overrideBin.Value, 0.00m, 0.99m), 2, MidpointRounding.AwayFromZero)
            : _currentBin;

        decimal sum = startBin + delta;
        bool rolled = sum >= Step;
        decimal nextBin = rolled
            ? decimal.Round(sum - Step, 2, MidpointRounding.AwayFromZero)
            : decimal.Round(sum, 2, MidpointRounding.AwayFromZero);

        string suffix = string.IsNullOrWhiteSpace(sourceTag) ? string.Empty : $" | src={sourceTag}";
        string line = $"seq={_nextSeq} | raw=${normalizedRaw:0.00} | delta=${delta:0.00} | bin=${nextBin:0.00} | rolled={rolled}{suffix}";
        return (delta, nextBin, rolled, line);
    }
}
