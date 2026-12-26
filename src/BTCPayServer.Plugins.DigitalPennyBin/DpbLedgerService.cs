using System.Linq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Data;
using Npgsql;

namespace BTCPayServer.Plugins.DigitalPennyBin;

public enum DpbTxType { ISSUE, TRANSFER, REDEEM, SETTLE, REVERSE }
public enum DpbTxStatus { PENDING, POSTED, FAILED, REVERSED }

public sealed record LedgerLeg(Guid AccountId, long DeltaMinor, string LegRole);

public sealed record LedgerCommand(
    Guid TxId,
    DpbTxType TxType,
    string IdempotencyKey,
    string SourceSystem,
    string? SourceEventId,
    Guid? ReversesTxId,
    IReadOnlyList<LedgerLeg> Legs,
    string MetadataJson = "{}"
);

public sealed record LedgerResult(Guid TxId, bool AlreadyExists, DpbTxStatus Status);

public sealed class DpbLedgerService
{
    private readonly NpgsqlDataSource _dataSource;

    public DpbLedgerService(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public async Task<LedgerResult> ExecuteAsync(LedgerCommand cmd, CancellationToken ct = default)
    {
        if (cmd.Legs.Count < 2)
            throw new ArgumentException("A balanced ledger command requires at least two legs.");

        long net = 0;
        foreach (var leg in cmd.Legs)
            net = checked(net + leg.DeltaMinor);

        if (net != 0)
            throw new InvalidOperationException($"Unbalanced postings: sum={net} (must be 0).");

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        Guid? existingId = null;
        DpbTxStatus existingStatus = DpbTxStatus.POSTED;

        const string findSql = """
            SELECT tx_id, status
            FROM dpb_transactions
            WHERE idempotency_key = @idem
            FOR UPDATE;
            """;
        await using (var findCmd = new NpgsqlCommand(findSql, conn, tx))
        {
            findCmd.Parameters.AddWithValue("idem", cmd.IdempotencyKey);
            await using var reader = await findCmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                existingId = reader.GetGuid(0);
                existingStatus = Enum.Parse<DpbTxStatus>(reader.GetString(1));
            }
        } // reader closed here

        if (existingId is Guid foundTxId)
        {
            await tx.CommitAsync(ct);
            return new LedgerResult(foundTxId, AlreadyExists: true, Status: existingStatus);
        }

        var lockedAccountIds = cmd.Legs.Select(l => l.AccountId).Distinct().OrderBy(id => id).ToArray();
        const string lockAcctsSql = """
            SELECT account_id
            FROM dpb_accounts
            WHERE account_id = ANY(@ids)
            ORDER BY account_id
            FOR UPDATE;
            """;
        var foundAccounts = new HashSet<Guid>();
        await using (var lockCmd = new NpgsqlCommand(lockAcctsSql, conn, tx))
        {
            lockCmd.Parameters.AddWithValue("ids", lockedAccountIds);
            await using var reader = await lockCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                foundAccounts.Add(reader.GetGuid(0));
        }

        if (foundAccounts.Count != lockedAccountIds.Length)
            throw new InvalidOperationException("One or more posting accounts do not exist.");

        const string insertTxSql = """
            INSERT INTO dpb_transactions (
                tx_id, tx_type, status, idempotency_key, source_system, source_event_id, reverses_tx_id, metadata
            )
            VALUES (
                @tx_id, @tx_type, @status, @idem, @source_system, @source_event_id, @reverses_tx_id, @metadata::jsonb
            )
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING tx_id;
            """;
        Guid insertedTxId;
        await using (var insTx = new NpgsqlCommand(insertTxSql, conn, tx))
        {
            insTx.Parameters.AddWithValue("tx_id", cmd.TxId);
            insTx.Parameters.AddWithValue("tx_type", cmd.TxType.ToString());
            insTx.Parameters.AddWithValue("status", DpbTxStatus.POSTED.ToString());
            insTx.Parameters.AddWithValue("idem", cmd.IdempotencyKey);
            insTx.Parameters.AddWithValue("source_system", cmd.SourceSystem);
            insTx.Parameters.AddWithValue("source_event_id", (object?)cmd.SourceEventId ?? DBNull.Value);
            insTx.Parameters.AddWithValue("reverses_tx_id", (object?)cmd.ReversesTxId ?? DBNull.Value);
            insTx.Parameters.AddWithValue("metadata", string.IsNullOrWhiteSpace(cmd.MetadataJson) ? "{}" : cmd.MetadataJson);

            var scalar = await insTx.ExecuteScalarAsync(ct);
            if (scalar is null)
            {
                await tx.RollbackAsync(ct);
                return new LedgerResult(cmd.TxId, AlreadyExists: true, Status: DpbTxStatus.POSTED);
            }
            insertedTxId = (Guid)scalar;
        }

        const string insertPostingSql = """
            INSERT INTO dpb_postings (tx_id, account_id, delta_minor, leg_role)
            VALUES (@tx_id, @account_id, @delta_minor, @leg_role);
            """;

        const string upsertBalSql = """
            INSERT INTO dpb_account_balances (account_id, available_minor, pending_minor, updated_at)
            VALUES (@account_id, @delta_minor, 0, now())
            ON CONFLICT (account_id) DO UPDATE
            SET available_minor = dpb_account_balances.available_minor + EXCLUDED.available_minor,
                updated_at      = now();
            """;

        foreach (var leg in cmd.Legs)
        {
            await using var pCmd = new NpgsqlCommand(insertPostingSql, conn, tx);
            pCmd.Parameters.AddWithValue("tx_id", insertedTxId);
            pCmd.Parameters.AddWithValue("account_id", leg.AccountId);
            pCmd.Parameters.AddWithValue("delta_minor", leg.DeltaMinor);
            pCmd.Parameters.AddWithValue("leg_role", leg.LegRole);
            await pCmd.ExecuteNonQueryAsync(ct);

            await using var bCmd = new NpgsqlCommand(upsertBalSql, conn, tx);
            bCmd.Parameters.AddWithValue("account_id", leg.AccountId);
            bCmd.Parameters.AddWithValue("delta_minor", leg.DeltaMinor);
            await bCmd.ExecuteNonQueryAsync(ct);
        }

        if (cmd.TxType == DpbTxType.REVERSE && cmd.ReversesTxId is Guid origId)
        {
            const string markRevSql = """
                UPDATE dpb_transactions
                SET status = 'REVERSED'
                WHERE tx_id = @orig_id AND status = 'POSTED';
                """;
            await using var rCmd = new NpgsqlCommand(markRevSql, conn, tx);
            rCmd.Parameters.AddWithValue("orig_id", origId);
            await rCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new LedgerResult(insertedTxId, AlreadyExists: false, Status: DpbTxStatus.POSTED);
    }
}
