using AgentFox.Plugins.Observability;
﻿using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;
using TradingAgent.Analysis;
using TradingAgent.Config;
using TradingAgent.Manager;
using TradingAgent.Reconciliation;
using TradingAgent.Trading;
using TradingAgent.Watchlist;

namespace TradingAgent.Persistence;

/// <summary>
/// Transactional operational ledger. A unique idempotency key is claimed before broker access;
/// the recorded result is returned on replay instead of submitting another order.
/// </summary>
public sealed partial class SqliteTradingRepository : ITradingRepository, IAutomationCampaignRepository
{
    private readonly string _connectionString;
    private readonly ILogger<SqliteTradingRepository> _logger;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private volatile bool _initialized;

    public SqliteTradingRepository(
        IOptions<TradingAgentOptions> options,
        IConfiguration configuration,
        ILogger<SqliteTradingRepository> logger)
    {
        _logger = logger;
        var configured = options.Value.DatabasePath;
        var root = ResolveWorkspaceRoot(configuration);
        var path = Path.IsPathRooted(configured) ? configured : Path.Combine(root, configured);
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
    }

    /// <summary>
    /// The ambient correlation id as a SQLite parameter value, or <see cref="DBNull"/> when there
    /// is none.
    ///
    /// <para>
    /// Read here rather than passed in, deliberately. The alternative — a correlation parameter on
    /// every repository method — would put the burden on roughly twenty call sites across the
    /// manager, the endpoints, the tools and four background workers, and a caller who forgot
    /// would write an orphaned row that looks exactly like a correct one. Reading the ambient
    /// makes a new write path correlated by default.
    /// </para>
    ///
    /// <para>
    /// Absence is stored as NULL, never as an empty string or a freshly minted id: a row written
    /// outside any correlation genuinely has no cause to point at, and inventing one would create
    /// a correlation group of exactly one row that reads like real evidence.
    /// </para>
    /// </summary>
    private static object CorrelationParameter() =>
        CorrelationContext.Current is { Length: > 0 } id ? id : DBNull.Value;

    public async Task<ExecutionClaim> TryBeginExecutionAsync(
        string idempotencyKey,
        string requestJson,
        string policyVersion,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var executionId = Guid.NewGuid().ToString("N");
        var insert = connection.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = """
            INSERT OR IGNORE INTO trading_executions
                (execution_id, idempotency_key, state, request_json, policy_version, created_utc, updated_utc,
                 correlation_id)
            VALUES
                ($id, $key, 'submitting', $request, $policy, $now, $now, $correlation)
            """;
        insert.Parameters.AddWithValue("$id", executionId);
        insert.Parameters.AddWithValue("$correlation", CorrelationParameter());
        insert.Parameters.AddWithValue("$key", idempotencyKey);
        insert.Parameters.AddWithValue("$request", requestJson);
        insert.Parameters.AddWithValue("$policy", policyVersion);
        insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var inserted = await insert.ExecuteNonQueryAsync(ct) == 1;

        var selected = connection.CreateCommand();
        selected.Transaction = (SqliteTransaction)transaction;
        selected.CommandText =
            "SELECT execution_id, state, result_json FROM trading_executions WHERE idempotency_key = $key";
        selected.Parameters.AddWithValue("$key", idempotencyKey);
        await using var reader = await selected.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("Execution idempotency claim could not be read after insert.");
        var claim = new ExecutionClaim(
            inserted,
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
        await reader.DisposeAsync();
        await transaction.CommitAsync(ct);
        return claim;
    }

    public async Task<string> CreateProposalAsync(
        string idempotencyKey,
        string proposalJson,
        string policyVersion,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var proposalId = Guid.NewGuid().ToString("N");
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO trade_proposals
                (proposal_id, idempotency_key, status, proposal_json, policy_version, created_utc, updated_utc,
                 correlation_id)
            VALUES ($id, $key, 'proposed', $json, $policy, $now, $now, $correlation);
            SELECT proposal_id FROM trade_proposals WHERE idempotency_key = $key;
            """;
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$correlation", CorrelationParameter());
        command.Parameters.AddWithValue("$key", idempotencyKey);
        command.Parameters.AddWithValue("$json", proposalJson);
        command.Parameters.AddWithValue("$policy", policyVersion);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return (string)(await command.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("Proposal was not persisted."));
    }

    public async Task<TradingLedgerStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM trade_proposals WHERE status IN ('proposed','awaiting_approval')),
                (SELECT COUNT(*) FROM trading_executions WHERE state = 'submitting'),
                (SELECT COUNT(*) FROM trading_executions WHERE state = 'unknown'),
                (SELECT COUNT(*) FROM trading_executions WHERE state = 'accepted');
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new TradingLedgerStatus(
            reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), DateTime.UtcNow);
    }

    public async Task<IReadOnlyList<TradeProposalRecord>> GetProposalsAsync(
        int limit = 100,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT proposal_id, status, proposal_json, policy_version, created_utc, updated_utc
            FROM trade_proposals
            ORDER BY created_utc DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var records = new List<TradeProposalRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            records.Add(new TradeProposalRecord(
                reader.GetString(0), reader.GetString(1), ParseJson(reader.GetString(2)),
                reader.GetString(3), ParseUtc(reader.GetString(4)), ParseUtc(reader.GetString(5))));
        }
        return records;
    }

    public async Task<IReadOnlyList<TradingExecutionRecord>> GetExecutionsAsync(
        int limit = 100,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT execution_id, state, request_json, result_json, policy_version, created_utc, updated_utc
            FROM trading_executions
            ORDER BY created_utc DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var records = new List<TradingExecutionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            records.Add(new TradingExecutionRecord(
                reader.GetString(0), reader.GetString(1), ParseJson(reader.GetString(2)),
                reader.IsDBNull(3) ? null : ParseJson(reader.GetString(3)), reader.GetString(4),
                ParseUtc(reader.GetString(5)), ParseUtc(reader.GetString(6))));
        }
        return records;
    }

    public async Task<IReadOnlyList<TradingEventRecord>> GetEventsAsync(
        int limit = 200,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id, execution_id, event_type, payload_json, created_utc
            FROM trading_order_events
            ORDER BY event_id DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        var records = new List<TradingEventRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            records.Add(new TradingEventRecord(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                ParseJson(reader.GetString(3)), ParseUtc(reader.GetString(4))));
        }
        return records;
    }

    public async Task<IReadOnlyList<ReconciliationRunRecord>> GetReconciliationRunsAsync(
        int limit = 100,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT reconciliation_id, state, details_json, started_utc, completed_utc
            FROM reconciliation_runs
            ORDER BY started_utc DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var records = new List<ReconciliationRunRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            records.Add(new ReconciliationRunRecord(
                reader.GetString(0), reader.GetString(1), ParseJson(reader.GetString(2)),
                ParseUtc(reader.GetString(3)), reader.IsDBNull(4) ? null : ParseUtc(reader.GetString(4))));
        }
        return records;
    }

    public async Task RecordReconciliationAsync(
        BrokerReconciliationSnapshot snapshot,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO reconciliation_runs
                (reconciliation_id, state, details_json, started_utc, completed_utc, correlation_id)
            VALUES ($id, $state, $details, $checked, $checked, $correlation)
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$correlation", CorrelationParameter());
        command.Parameters.AddWithValue("$state", snapshot.Healthy ? "healthy" : "unhealthy");
        // Keep the verdict alongside the broker payload. A no-session pass has an intentionally empty
        // broker payload, and persisting only that "{}" made the reconciliation history unable to
        // answer the one question an unhealthy row raises: why?
        command.Parameters.AddWithValue("$details", JsonSerializer.Serialize(new
        {
            snapshot.Supported,
            snapshot.Healthy,
            snapshot.Reason,
            brokerSnapshot = ParseJson(snapshot.DetailsJson)
        }, JsonSerializerOptions.Web));
        command.Parameters.AddWithValue("$checked", snapshot.CheckedUtc.ToString("O"));
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Upserts one <c>broker_orders</c> row per attempt. Keyed on <c>client_order_id</c>
    /// (<c>{executionId}:{index}</c>) rather than the exchange number, because the exchange number is
    /// exactly what may be missing — and a re-record of the same attempt must update that attempt, not
    /// create a second row for it.
    ///
    /// <para>
    /// An attempt with no exchange number is stored with a <c>pending:</c> broker_order_id. The column is
    /// the table's primary key and cannot be null, and inventing a random id would make the row
    /// indistinguishable from a real order number to every later reader. The prefix says plainly that the
    /// broker never gave us one, and the row is still there to be found.
    /// </para>
    ///
    /// <para>
    /// <b>A broker order number is NOT a unique identity, and this method must survive that.</b>
    /// CONFIRMED live 2026-08-28 against AHL: order numbers are formed <c>{connection}11XK{seq}</c> and
    /// the sequence restarts on every new connection, so one number names several unrelated orders on
    /// the same account on the same day — a real capture had <c>0411XK1</c> as a MARI buy, a QTECH stop
    /// and a SELECT stop within six hours. Because <c>broker_order_id</c> is this table's primary key,
    /// the second such order threw <c>UNIQUE constraint failed</c>, the persist failed, and
    /// <see cref="TradingAgent.Manager.TradingManager"/> reported the BROKER OUTCOME as unknown — when
    /// the broker had in fact answered and only the bookkeeping had failed. A colliding number is now
    /// stored under a qualified id instead, so the row is always written and the collision is visible
    /// rather than fatal. The raw number is preserved inside <c>order_json</c> either way.
    /// </para>
    /// </summary>
    public async Task RecordBrokerOrdersAsync(
        string executionId,
        IReadOnlyList<TradingAgent.Models.OrderResult> orders,
        CancellationToken ct = default)
    {
        if (orders.Count == 0) return;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var now = DateTime.UtcNow.ToString("O");
        for (var i = 0; i < orders.Count; i++)
        {
            var order = orders[i];
            var clientOrderId = $"{executionId}:{i}";
            var brokerOrderId = string.IsNullOrWhiteSpace(order.OrderId)
                ? $"pending:{clientOrderId}"
                : order.OrderId!.Trim();

            // Is that number already taken by a DIFFERENT attempt? Re-recording the same attempt is
            // normal and handled by the ON CONFLICT below; a different one means the broker has reused
            // the number, and keeping it as the primary key would throw.
            var taken = connection.CreateCommand();
            taken.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            taken.CommandText =
                "SELECT client_order_id FROM broker_orders WHERE broker_order_id = $brokerId";
            taken.Parameters.AddWithValue("$brokerId", brokerOrderId);
            var owner = await taken.ExecuteScalarAsync(ct) as string;

            if (owner is not null && !string.Equals(owner, clientOrderId, StringComparison.Ordinal))
            {
                // Qualified with the attempt that actually produced it. The raw number stays at the
                // front so a human scanning the table still recognises it, and order_json keeps it
                // verbatim for anything matching on the broker's own value.
                brokerOrderId = $"{brokerOrderId}#{clientOrderId}";
                _logger.LogWarning(
                    "[Ledger] Broker order number {OrderNo} was already recorded for attempt {Owner}; "
                    + "storing {Symbol} attempt {ClientId} as {Qualified}. This broker reuses order "
                    + "numbers across connections, so the number alone does not identify an order.",
                    order.OrderId, owner, order.Symbol, clientOrderId, brokerOrderId);
            }

            var command = connection.CreateCommand();
            command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO broker_orders
                    (broker_order_id, execution_id, client_order_id, state, order_json, created_utc, updated_utc)
                VALUES ($brokerId, $executionId, $clientId, $state, $json, $now, $now)
                ON CONFLICT(client_order_id) DO UPDATE SET
                    broker_order_id = excluded.broker_order_id,
                    state           = excluded.state,
                    order_json      = excluded.order_json,
                    updated_utc     = excluded.updated_utc
                """;
            command.Parameters.AddWithValue("$brokerId", brokerOrderId);
            command.Parameters.AddWithValue("$executionId", executionId);
            command.Parameters.AddWithValue("$clientId", clientOrderId);
            command.Parameters.AddWithValue("$state", order.Success ? "accepted" : "failed");
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(order));
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Records fills, skipping any already stored. The fill id is derived from the order number, the
    /// timestamp and the quantity, which is what makes a re-read of the same activity log a no-op:
    /// reconciliation sees today's whole log every minute, so an append-only insert would multiply every
    /// fill by the number of passes remaining in the day.
    ///
    /// <para>
    /// A fill whose order this system never placed — a manual order in the portal — is recorded too, and
    /// that needs a parent row because <c>fills.broker_order_id</c> is a foreign key and
    /// <c>PRAGMA foreign_keys</c> is ON. It gets an <c>external:</c> execution id, so a position that
    /// moved for reasons outside this system is visible rather than silently dropped by a constraint.
    /// </para>
    /// </summary>
    public async Task<int> RecordFillsAsync(
        IReadOnlyList<TradingAgent.Reconciliation.BrokerFill> fills,
        CancellationToken ct = default)
    {
        if (fills.Count == 0) return 0;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var inserted = 0;
        var now = DateTime.UtcNow.ToString("O");

        foreach (var fill in fills)
        {
            var orderNo = fill.OrderNo.Trim();
            if (orderNo.Length == 0) continue;

            // Parent row for an order we did not place, so the foreign key holds. INSERT OR IGNORE, so an
            // order this system DID place keeps the row (and the state) it already has.
            var parent = connection.CreateCommand();
            parent.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            parent.CommandText = """
                INSERT OR IGNORE INTO trading_executions
                    (execution_id, idempotency_key, state, request_json, policy_version, created_utc, updated_utc)
                VALUES ($externalId, $externalId, 'external', '{}', 'external', $now, $now);

                INSERT OR IGNORE INTO broker_orders
                    (broker_order_id, execution_id, client_order_id, state, order_json, created_utc, updated_utc)
                VALUES ($orderNo, $externalId, $clientId, 'external', $json, $now, $now);
                """;
            parent.Parameters.AddWithValue("$externalId", $"external:{orderNo}");
            parent.Parameters.AddWithValue("$orderNo", orderNo);
            parent.Parameters.AddWithValue("$clientId", $"external:{orderNo}");
            parent.Parameters.AddWithValue("$json", JsonSerializer.Serialize(fill));
            parent.Parameters.AddWithValue("$now", now);
            await parent.ExecuteNonQueryAsync(ct);

            var command = connection.CreateCommand();
            command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO fills (fill_id, broker_order_id, quantity, price, filled_utc)
                VALUES ($fillId, $orderNo, $quantity, $price, $filledUtc)
                """;
            command.Parameters.AddWithValue("$fillId",
                $"{orderNo}:{fill.FilledUtc:yyyyMMddTHHmmss}:{fill.Quantity}");
            command.Parameters.AddWithValue("$orderNo", orderNo);
            command.Parameters.AddWithValue("$quantity", fill.Quantity);
            command.Parameters.AddWithValue("$price", fill.Price.ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$filledUtc", fill.FilledUtc.ToString("O"));
            inserted += await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return inserted;
    }

    public async Task<IReadOnlyList<RecordedFill>> GetFillsForSymbolAsync(
        string symbol,
        DateTime sinceUtc,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();

        // Symbol and side live in the parent row's JSON, in one of two shapes — an OrderResult for an
        // order this system placed, or a BrokerFill for one reconciliation observed. Both carry
        // Symbol; the side is Action on the first and Side on the second.
        command.CommandText = """
            SELECT
                json_extract(o.order_json, '$.Symbol') AS symbol,
                COALESCE(json_extract(o.order_json, '$.Side'),
                         json_extract(o.order_json, '$.Action')) AS side,
                f.quantity, f.price, f.filled_utc
            FROM fills f
            JOIN broker_orders o ON o.broker_order_id = f.broker_order_id
            WHERE UPPER(json_extract(o.order_json, '$.Symbol')) = $symbol
              AND f.filled_utc >= $since
            ORDER BY f.filled_utc
            """;
        command.Parameters.AddWithValue("$symbol", symbol.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue(
            "$since", sinceUtc.ToString("O", CultureInfo.InvariantCulture));

        var rows = new List<RecordedFill>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0)) continue;
            rows.Add(new RecordedFill(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1).Trim().ToUpperInvariant(),
                reader.GetInt32(2),
                ParseDecimal(reader, 3) ?? 0m,
                ParseUtc(reader.GetString(4))));
        }
        return rows;
    }

    // ── Persistent DAY orders ────────────────────────────────────────────────

    public async Task<string> SavePersistentOrderAsync(
        PersistentOrderIntent intent, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO persistent_order_intents
                (intent_id, symbol, action, quantity, order_type, price, limit_price, expires_utc,
                 state, filled_qty, last_attempt_date, attempt_count, last_order_no,
                 source_armed_id, state_reason, note, created_utc, updated_utc, terminal_utc,
                 operator_originated)
            VALUES
                ($id, $symbol, $action, $qty, $type, $price, $limit, $expires,
                 $state, $filled, $lastDate, $attempts, $orderNo,
                 $source, $reason, $note, $created, $updated, $terminal, $operator)
            """;
        command.Parameters.AddWithValue("$id", intent.IntentId);
        command.Parameters.AddWithValue("$symbol", intent.Symbol);
        command.Parameters.AddWithValue("$action", intent.Action);
        command.Parameters.AddWithValue("$qty", intent.Quantity);
        command.Parameters.AddWithValue("$type", intent.OrderType);
        command.Parameters.AddWithValue("$price", Money(intent.Price));
        command.Parameters.AddWithValue("$limit", Money(intent.LimitPrice));
        command.Parameters.AddWithValue("$expires", intent.ExpiresUtc.ToString("O"));
        command.Parameters.AddWithValue("$state", intent.State);
        command.Parameters.AddWithValue("$filled", intent.FilledQuantity);
        command.Parameters.AddWithValue("$lastDate",
            intent.LastAttemptSessionDate?.ToString("yyyy-MM-dd") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$attempts", intent.AttemptCount);
        command.Parameters.AddWithValue("$orderNo", intent.LastOrderNo ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$source", intent.SourceArmedId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$reason", intent.StateReason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$note", intent.Note ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$created", intent.CreatedUtc.ToString("O"));
        command.Parameters.AddWithValue("$updated", intent.UpdatedUtc.ToString("O"));
        command.Parameters.AddWithValue("$terminal", intent.TerminalUtc?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$operator", intent.OperatorOriginated ? 1 : 0);
        await command.ExecuteNonQueryAsync(ct);
        return intent.IntentId;
    }

    public async Task<PersistentOrderIntent?> GetPersistentOrderAsync(
        string intentId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = PersistentOrderSelect + " WHERE i.intent_id = $id";
        command.Parameters.AddWithValue("$id", intentId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadPersistentOrder(reader) : null;
    }

    public async Task<IReadOnlyList<PersistentOrderIntent>> GetPersistentOrdersAsync(
        bool openOnly = true, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = PersistentOrderSelect
            + (openOnly ? " WHERE i.state NOT IN ('fulfilled','expired','cancelled')" : "")
            + " ORDER BY i.created_utc DESC";
        var result = new List<PersistentOrderIntent>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(ReadPersistentOrder(reader));
        return result;
    }

    public async Task<IReadOnlyList<PersistentOrderPlacement>> GetPersistentOrderPlacementsAsync(
        string intentId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT placement_id, intent_id, session_date, attempt, quantity, broker_order_no,
                   execution_id, state, requested_price, submitted_price, message, created_utc
              FROM persistent_order_placements
             WHERE intent_id = $id
             ORDER BY session_date, attempt
            """;
        command.Parameters.AddWithValue("$id", intentId);
        var result = new List<PersistentOrderPlacement>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(ReadPersistentOrderPlacement(reader));
        return result;
    }

    public async Task<PersistentOrderAttemptClaim> TryClaimPersistentOrderAttemptAsync(
        string intentId, DateOnly sessionDate, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE persistent_order_intents
               SET state = 'placing',
                   attempt_count = attempt_count + 1,
                   last_attempt_date = $date,
                   state_reason = 'Placement claimed for ' || $date || '.',
                   updated_utc = $now
             WHERE intent_id = $id
               AND state IN ('active','resting','partial')
               AND expires_utc > $now
               AND (last_attempt_date IS NULL OR last_attempt_date <> $date)
            RETURNING attempt_count
            """;
        command.Parameters.AddWithValue("$id", intentId);
        command.Parameters.AddWithValue("$date", sessionDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var value = await command.ExecuteScalarAsync(ct);
        return value is null
            ? new PersistentOrderAttemptClaim(false, 0)
            : new PersistentOrderAttemptClaim(true, Convert.ToInt32(value, CultureInfo.InvariantCulture));
    }

    public async Task<PersistentOrderAttemptClaim> TryClaimPersistentOrderRetryAsync(
        string intentId, DateOnly sessionDate, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE persistent_order_intents
               SET state = 'placing',
                   attempt_count = attempt_count + 1,
                   state_reason = 'Operator retry claimed for ' || $date || '.',
                   updated_utc = $now
             WHERE intent_id = $id
               AND state IN ('active','partial')
               AND expires_utc > $now
               AND last_attempt_date = $date
               AND EXISTS (
                    SELECT 1
                      FROM persistent_order_placements p
                     WHERE p.intent_id = persistent_order_intents.intent_id
                       AND p.session_date = $date
                       AND p.state = 'failed'
                       AND p.attempt = (
                            SELECT MAX(latest.attempt)
                              FROM persistent_order_placements latest
                             WHERE latest.intent_id = persistent_order_intents.intent_id
                               AND latest.session_date = $date))
            RETURNING attempt_count
            """;
        command.Parameters.AddWithValue("$id", intentId);
        command.Parameters.AddWithValue("$date", sessionDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var value = await command.ExecuteScalarAsync(ct);
        return value is null
            ? new PersistentOrderAttemptClaim(false, 0)
            : new PersistentOrderAttemptClaim(true, Convert.ToInt32(value, CultureInfo.InvariantCulture));
    }

    public async Task<PersistentOrderAttemptClaim> TryClaimPersistentOrderAfterBreakAsync(
        string intentId, DateOnly sessionDate, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE persistent_order_intents
               SET state = 'placing',
                   attempt_count = attempt_count + 1,
                   state_reason = 'Placement after the break claimed for ' || $date || '.',
                   updated_utc = $now
             WHERE intent_id = $id
               AND state IN ('active','partial')
               AND expires_utc > $now
               AND last_attempt_date = $date
               AND EXISTS (
                    SELECT 1
                      FROM persistent_order_placements p
                     WHERE p.intent_id = persistent_order_intents.intent_id
                       AND p.session_date = $date
                       AND p.state = 'lapsed'
                       AND p.attempt = (
                            SELECT MAX(latest.attempt)
                              FROM persistent_order_placements latest
                             WHERE latest.intent_id = persistent_order_intents.intent_id
                               AND latest.session_date = $date))
            RETURNING attempt_count
            """;
        command.Parameters.AddWithValue("$id", intentId);
        command.Parameters.AddWithValue("$date", sessionDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var value = await command.ExecuteScalarAsync(ct);
        return value is null
            ? new PersistentOrderAttemptClaim(false, 0)
            : new PersistentOrderAttemptClaim(true, Convert.ToInt32(value, CultureInfo.InvariantCulture));
    }

    public async Task RecordPersistentOrderPlacementAsync(
        PersistentOrderPlacement placement,
        string intentState,
        string? stateReason,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var insert = connection.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = """
            INSERT INTO persistent_order_placements
                (placement_id, intent_id, session_date, attempt, quantity, broker_order_no,
                 execution_id, state, requested_price, submitted_price, message, created_utc)
            VALUES
                ($placement, $intent, $date, $attempt, $qty, $orderNo,
                 $execution, $state, $requested, $submitted, $message, $created)
            """;
        insert.Parameters.AddWithValue("$placement", placement.PlacementId);
        insert.Parameters.AddWithValue("$intent", placement.IntentId);
        insert.Parameters.AddWithValue("$date", placement.SessionDate.ToString("yyyy-MM-dd"));
        insert.Parameters.AddWithValue("$attempt", placement.Attempt);
        insert.Parameters.AddWithValue("$qty", placement.Quantity);
        insert.Parameters.AddWithValue("$orderNo", placement.BrokerOrderNo ?? (object)DBNull.Value);
        insert.Parameters.AddWithValue("$execution", placement.ExecutionId ?? (object)DBNull.Value);
        insert.Parameters.AddWithValue("$state", placement.State);
        insert.Parameters.AddWithValue("$requested", Money(placement.RequestedPrice));
        insert.Parameters.AddWithValue("$submitted", Money(placement.SubmittedPrice));
        insert.Parameters.AddWithValue("$message", placement.Message ?? (object)DBNull.Value);
        insert.Parameters.AddWithValue("$created", placement.CreatedUtc.ToString("O"));
        await insert.ExecuteNonQueryAsync(ct);

        var update = connection.CreateCommand();
        update.Transaction = (SqliteTransaction)transaction;
        update.CommandText = """
            UPDATE persistent_order_intents
               SET state = $state,
                   last_order_no = COALESCE($orderNo, last_order_no),
                   state_reason = $reason,
                   updated_utc = $now
             WHERE intent_id = $id AND state = 'placing'
            """;
        update.Parameters.AddWithValue("$id", placement.IntentId);
        update.Parameters.AddWithValue("$state", intentState);
        update.Parameters.AddWithValue("$orderNo", placement.BrokerOrderNo ?? (object)DBNull.Value);
        update.Parameters.AddWithValue("$reason", stateReason ?? (object)DBNull.Value);
        update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        if (await update.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException(
                $"Persistent order {placement.IntentId} was not in placing state when its result arrived.");

        await transaction.CommitAsync(ct);
    }

    public async Task<bool> SetPersistentOrderPlacementStateAsync(
        string placementId, string state, string? message = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE persistent_order_placements
               SET state = $state,
                   message = COALESCE($message, message)
             WHERE placement_id = $id
            """;
        command.Parameters.AddWithValue("$id", placementId);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$message", message ?? (object)DBNull.Value);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> SetPersistentOrderProgressAsync(
        string intentId, int filledQuantity, string state, string? reason,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE persistent_order_intents
               SET filled_qty = MAX(filled_qty, $filled),
                   state = $state,
                   state_reason = $reason,
                   updated_utc = $now,
                   terminal_utc = CASE WHEN $terminal = 1 THEN COALESCE(terminal_utc, $now)
                                       ELSE terminal_utc END
             WHERE intent_id = $id
               AND state NOT IN ('fulfilled','expired','cancelled')
            """;
        command.Parameters.AddWithValue("$id", intentId);
        command.Parameters.AddWithValue("$filled", Math.Max(0, filledQuantity));
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$reason", reason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$terminal", state is "fulfilled" or "expired" or "cancelled" ? 1 : 0);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> RenumberPersistentOrderPlacementAsync(
        string placementId, string from, string to, CancellationToken ct = default)
    {
        from = from.Trim();
        to = to.Trim();
        if (from.Length == 0 || to.Length == 0
            || string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            return false;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var tx = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
        var now = DateTime.UtcNow.ToString("O");

        var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = """
            SELECT intent_id, execution_id FROM persistent_order_placements
             WHERE placement_id = $id AND broker_order_no = $from
            """;
        read.Parameters.AddWithValue("$id", placementId);
        read.Parameters.AddWithValue("$from", from);
        string intentId;
        string? executionId;
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            intentId = reader.GetString(0);
            executionId = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        var move = connection.CreateCommand();
        move.Transaction = tx;
        move.CommandText = """
            UPDATE persistent_order_placements SET broker_order_no = $to
             WHERE placement_id = $id AND broker_order_no = $from;
            UPDATE persistent_order_intents SET last_order_no = $to, updated_utc = $now
             WHERE intent_id = $intent AND last_order_no = $from;
            """;
        move.Parameters.AddWithValue("$id", placementId);
        move.Parameters.AddWithValue("$from", from);
        move.Parameters.AddWithValue("$to", to);
        move.Parameters.AddWithValue("$intent", intentId);
        move.Parameters.AddWithValue("$now", now);
        await move.ExecuteNonQueryAsync(ct);

        if (!string.IsNullOrWhiteSpace(executionId))
        {
            // The new number's broker-order row belongs to the placement's execution. A fill recorded
            // before this ran filed it as `external:` (RecordFillsAsync); one recorded after finds this
            // row and keeps it, because that insert is OR IGNORE. The row under the OLD number stays: it
            // is the record of what the broker acknowledged at placement.
            var claim = connection.CreateCommand();
            claim.Transaction = tx;
            claim.CommandText = """
                UPDATE broker_orders SET execution_id = $exec, updated_utc = $now
                 WHERE broker_order_id = $to AND execution_id = 'external:' || $to;
                INSERT OR IGNORE INTO broker_orders
                    (broker_order_id, execution_id, client_order_id, state, order_json, created_utc, updated_utc)
                SELECT $to, execution_id, 'renumbered:' || $to, state, order_json, $now, $now
                  FROM broker_orders
                 WHERE execution_id = $exec
                   AND (broker_order_id = $from OR broker_order_id LIKE $fromQualified)
                 LIMIT 1;
                """;
            claim.Parameters.AddWithValue("$exec", executionId);
            claim.Parameters.AddWithValue("$from", from);
            claim.Parameters.AddWithValue("$fromQualified", from + "#%");
            claim.Parameters.AddWithValue("$to", to);
            claim.Parameters.AddWithValue("$now", now);
            await claim.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlySet<string>> FindOwnBrokerOrderNumbersAsync(
        IReadOnlyCollection<string> orderNumbers, CancellationToken ct = default)
    {
        var wanted = orderNumbers
            .Select(n => n?.Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return own;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        foreach (var number in wanted)
        {
            var command = connection.CreateCommand();
            command.CommandText = """
                SELECT 1 FROM broker_orders
                 WHERE (broker_order_id = $no OR broker_order_id LIKE $qualified)
                   AND execution_id NOT LIKE 'external:%'
                 LIMIT 1
                """;
            command.Parameters.AddWithValue("$no", number);
            command.Parameters.AddWithValue("$qualified", number + "#%");
            if (await command.ExecuteScalarAsync(ct) is not null) own.Add(number);
        }
        return own;
    }

    public async Task<bool> TrySetPersistentOrderStateAsync(
        string intentId, IReadOnlyCollection<string> expectedStates, string newState,
        string? reason = null, CancellationToken ct = default)
    {
        if (expectedStates.Count == 0) return false;
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        var names = expectedStates.Select((_, i) => $"$state{i}").ToArray();
        command.CommandText = $"""
            UPDATE persistent_order_intents
               SET state = $new,
                   state_reason = COALESCE($reason, state_reason),
                   updated_utc = $now,
                   terminal_utc = CASE WHEN $terminal = 1 THEN COALESCE(terminal_utc, $now)
                                       ELSE terminal_utc END
             WHERE intent_id = $id AND state IN ({string.Join(",", names)})
            """;
        command.Parameters.AddWithValue("$id", intentId);
        command.Parameters.AddWithValue("$new", newState);
        command.Parameters.AddWithValue("$reason", reason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$terminal", newState is "fulfilled" or "expired" or "cancelled" ? 1 : 0);
        for (var i = 0; i < expectedStates.Count; i++)
            command.Parameters.AddWithValue(names[i], expectedStates.ElementAt(i));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<decimal?> FindHoldingQuantityBeforeAsync(
        string symbol, DateTime beforeUtc, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT details_json FROM reconciliation_runs
             WHERE state = 'healthy' AND started_utc < $before
             ORDER BY started_utc DESC
             LIMIT 1
            """;
        command.Parameters.AddWithValue("$before", beforeUtc.ToString("O"));
        var raw = await command.ExecuteScalarAsync(ct) as string;
        if (raw is null) return null;

        // Written by RecordReconciliationAsync: {"supported":..,"healthy":..,"reason":..,
        // "brokerSnapshot":{...,"positions":[{"symbol":..,"quantity":..},...]}} — brokerSnapshot is an
        // already-serialized JsonElement embedded as-is, so its own keys keep ReadSnapshotAsync's literal
        // (lowercase, non-Web-cased) casing rather than the outer wrapper's.
        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("brokerSnapshot", out var brokerSnapshot)
            || !brokerSnapshot.TryGetProperty("positions", out var positions)
            || positions.ValueKind != JsonValueKind.Array)
            return 0m;

        foreach (var position in positions.EnumerateArray())
        {
            if (position.TryGetProperty("symbol", out var symbolProp)
                && string.Equals(symbolProp.GetString(), symbol, StringComparison.OrdinalIgnoreCase)
                && position.TryGetProperty("quantity", out var qtyProp)
                && qtyProp.TryGetDecimal(out var qty))
                return qty;
        }
        return 0m; // a healthy snapshot exists but did not hold this symbol at that time
    }

    private const string PersistentOrderSelect = """
        SELECT i.intent_id, i.symbol, i.action, i.quantity, i.order_type, i.price, i.limit_price,
               i.expires_utc, i.state,
               MAX(i.filled_qty, COALESCE((
                   SELECT SUM(f.quantity)
                     FROM persistent_order_placements p
                     JOIN fills f ON f.broker_order_id = p.broker_order_no
                    WHERE p.intent_id = i.intent_id
               ), 0)) AS filled_qty,
               i.last_attempt_date, i.attempt_count, i.last_order_no, i.source_armed_id,
               i.state_reason, i.note, i.created_utc, i.updated_utc, i.terminal_utc,
               i.operator_originated
          FROM persistent_order_intents i
        """;

    private static PersistentOrderIntent ReadPersistentOrder(SqliteDataReader reader) => new()
    {
        IntentId = reader.GetString(0),
        Symbol = reader.GetString(1),
        Action = reader.GetString(2),
        Quantity = reader.GetInt32(3),
        OrderType = reader.GetString(4),
        Price = ParseDecimal(reader, 5),
        LimitPrice = ParseDecimal(reader, 6),
        ExpiresUtc = ParseUtc(reader.GetString(7)),
        State = reader.GetString(8),
        FilledQuantity = reader.GetInt32(9),
        LastAttemptSessionDate = reader.IsDBNull(10)
            ? null
            : DateOnly.ParseExact(reader.GetString(10), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        AttemptCount = reader.GetInt32(11),
        LastOrderNo = reader.IsDBNull(12) ? null : reader.GetString(12),
        SourceArmedId = reader.IsDBNull(13) ? null : reader.GetString(13),
        StateReason = reader.IsDBNull(14) ? null : reader.GetString(14),
        Note = reader.IsDBNull(15) ? null : reader.GetString(15),
        CreatedUtc = ParseUtc(reader.GetString(16)),
        UpdatedUtc = ParseUtc(reader.GetString(17)),
        TerminalUtc = reader.IsDBNull(18) ? null : ParseUtc(reader.GetString(18)),
        OperatorOriginated = !reader.IsDBNull(19) && reader.GetInt64(19) != 0
    };

    private static PersistentOrderPlacement ReadPersistentOrderPlacement(SqliteDataReader reader) => new()
    {
        PlacementId = reader.GetString(0),
        IntentId = reader.GetString(1),
        SessionDate = DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        Attempt = reader.GetInt32(3),
        Quantity = reader.GetInt32(4),
        BrokerOrderNo = reader.IsDBNull(5) ? null : reader.GetString(5),
        ExecutionId = reader.IsDBNull(6) ? null : reader.GetString(6),
        State = reader.GetString(7),
        RequestedPrice = ParseDecimal(reader, 8),
        SubmittedPrice = ParseDecimal(reader, 9),
        Message = reader.IsDBNull(10) ? null : reader.GetString(10),
        CreatedUtc = ParseUtc(reader.GetString(11))
    };

    public async Task CompleteExecutionAsync(
        string executionId,
        string state,
        string resultJson,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE trading_executions
            SET state = $state, result_json = $result, updated_utc = $now
            WHERE execution_id = $id
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$result", resultJson);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", executionId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ResolveUnknownExecutionAsync(
        string executionId,
        string resolution,
        string auditPayloadJson,
        CancellationToken ct = default)
    {
        var state = resolution switch
        {
            "placed"     => "resolved_placed",
            "not_placed" => "resolved_not_placed",
            "cancelled" => "resolved_cancelled",
            "not_cancelled" => "resolved_not_cancelled",
            "filled" => "resolved_filled",
            _ => throw new ArgumentOutOfRangeException(nameof(resolution), resolution,
                "Choose a resolution matching the original order or cancellation action.")
        };

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var update = connection.CreateCommand();
        update.Transaction = (SqliteTransaction)transaction;
        update.CommandText = """
            UPDATE trading_executions
            SET state = $state, updated_utc = $now
            WHERE execution_id = $id AND state = 'unknown' AND client_operation_kind = $kind
            """;
        update.Parameters.AddWithValue("$state", state);
        update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        update.Parameters.AddWithValue("$id", executionId);
        update.Parameters.AddWithValue("$kind", resolution is "placed" or "not_placed" ? "order" : "cancel");
        if (await update.ExecuteNonQueryAsync(ct) != 1)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        var audit = connection.CreateCommand();
        audit.Transaction = (SqliteTransaction)transaction;
        audit.CommandText = """
            INSERT INTO trading_order_events
                (execution_id, event_type, payload_json, created_utc, correlation_id)
            VALUES ($id, 'unknown_resolved', $payload, $now, $correlation)
            """;
        audit.Parameters.AddWithValue("$id", executionId);
        audit.Parameters.AddWithValue("$correlation", CorrelationParameter());
        audit.Parameters.AddWithValue("$payload", auditPayloadJson);
        audit.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await audit.ExecuteNonQueryAsync(ct);

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task AppendEventAsync(
        string executionId,
        string eventType,
        string payloadJson,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO trading_order_events
                (execution_id, event_type, payload_json, created_utc, correlation_id)
            VALUES ($id, $type, $payload, $now, $correlation)
            """;
        command.Parameters.AddWithValue("$id", executionId);
        command.Parameters.AddWithValue("$correlation", CorrelationParameter());
        command.Parameters.AddWithValue("$type", eventType);
        command.Parameters.AddWithValue("$payload", payloadJson);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SaveDailySessionAsync(
        DateOnly sessionDate,
        IReadOnlyList<TradingAgent.Research.PsxCandle> bars,
        IReadOnlyCollection<string> requestedSymbols,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var session = sessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        // Symbols whose bar was rejected as unsettled must not be claimed as covered: recording them
        // would freeze the gap the guard below exists to avoid.
        var unsettled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stored = 0;

        if (bars.Count > 0)
        {
            var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO daily_bars
                    (symbol, session_date, open, high, low, close, previous_close, volume, saved_utc)
                VALUES
                    ($symbol, $session, $open, $high, $low, $close, $prev, $volume, $saved)
                ON CONFLICT (symbol, session_date) DO UPDATE SET
                    open = excluded.open, high = excluded.high, low = excluded.low,
                    close = excluded.close, previous_close = excluded.previous_close,
                    volume = excluded.volume, saved_utc = excluded.saved_utc
                """;

            var symbol = insert.Parameters.Add("$symbol", SqliteType.Text);
            var date = insert.Parameters.Add("$session", SqliteType.Text);
            var open = insert.Parameters.Add("$open", SqliteType.Text);
            var high = insert.Parameters.Add("$high", SqliteType.Text);
            var low = insert.Parameters.Add("$low", SqliteType.Text);
            var close = insert.Parameters.Add("$close", SqliteType.Text);
            var prev = insert.Parameters.Add("$prev", SqliteType.Text);
            var volume = insert.Parameters.Add("$volume", SqliteType.Integer);
            var saved = insert.Parameters.Add("$saved", SqliteType.Text);
            saved.Value = nowUtc;

            foreach (var bar in bars)
            {
                // A forming session is not archived: it would freeze an intraday snapshot as if it
                // were that day's settled candle.
                if (bar.IsLive || bar.IsIntraday)
                {
                    unsettled.Add(bar.Symbol);
                    continue;
                }

                symbol.Value = bar.Symbol;
                date.Value = bar.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                open.Value = bar.Open.ToString(CultureInfo.InvariantCulture);
                high.Value = bar.High.ToString(CultureInfo.InvariantCulture);
                low.Value = bar.Low.ToString(CultureInfo.InvariantCulture);
                close.Value = bar.Close.ToString(CultureInfo.InvariantCulture);
                prev.Value = bar.PreviousClose is { } p
                    ? p.ToString(CultureInfo.InvariantCulture)
                    : (object)DBNull.Value;
                volume.Value = bar.Volume;
                await insert.ExecuteNonQueryAsync(ct);
                stored++;
            }
        }

        var coverage = connection.CreateCommand();
        coverage.Transaction = (SqliteTransaction)transaction;
        // market_closed is left alone rather than forced to 0: a date already known to be a non-trading
        // day stays covered for every symbol, and re-saving it must not narrow that.
        coverage.CommandText = """
            INSERT INTO daily_bar_coverage (session_date, symbol_count, fetched_utc, market_closed)
            VALUES ($session, $count, $fetched, 0)
            ON CONFLICT (session_date) DO UPDATE SET
                symbol_count = excluded.symbol_count, fetched_utc = excluded.fetched_utc
            """;
        coverage.Parameters.AddWithValue("$session", session);
        coverage.Parameters.AddWithValue("$count", stored);
        coverage.Parameters.AddWithValue("$fetched", nowUtc);
        await coverage.ExecuteNonQueryAsync(ct);

        if (requestedSymbols.Count > 0)
        {
            var mark = connection.CreateCommand();
            mark.Transaction = (SqliteTransaction)transaction;
            mark.CommandText = """
                INSERT OR IGNORE INTO daily_bar_coverage_symbols (session_date, symbol)
                VALUES ($session, $symbol)
                """;
            mark.Parameters.AddWithValue("$session", session);
            var covered = mark.Parameters.Add("$symbol", SqliteType.Text);

            foreach (var requested in Normalize(requestedSymbols))
            {
                if (unsettled.Contains(requested)) continue;
                covered.Value = requested;
                await mark.ExecuteNonQueryAsync(ct);
            }
        }

        await transaction.CommitAsync(ct);
    }

    public async Task SaveDailyBarsAsync(
        string symbol,
        IReadOnlyList<TradingAgent.Research.PsxCandle> bars,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol) || bars.Count == 0) return;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var insert = connection.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = """
            INSERT INTO daily_bars
                (symbol, session_date, open, high, low, close, previous_close, volume, saved_utc)
            VALUES
                ($symbol, $session, $open, $high, $low, $close, $prev, $volume, $saved)
            ON CONFLICT (symbol, session_date) DO UPDATE SET
                open = excluded.open, high = excluded.high, low = excluded.low,
                close = excluded.close, previous_close = excluded.previous_close,
                volume = excluded.volume, saved_utc = excluded.saved_utc
            """;

        var barSymbol = insert.Parameters.Add("$symbol", SqliteType.Text);
        var barDate = insert.Parameters.Add("$session", SqliteType.Text);
        var open = insert.Parameters.Add("$open", SqliteType.Text);
        var high = insert.Parameters.Add("$high", SqliteType.Text);
        var low = insert.Parameters.Add("$low", SqliteType.Text);
        var close = insert.Parameters.Add("$close", SqliteType.Text);
        var prev = insert.Parameters.Add("$prev", SqliteType.Text);
        var volume = insert.Parameters.Add("$volume", SqliteType.Integer);
        var saved = insert.Parameters.Add("$saved", SqliteType.Text);
        saved.Value = nowUtc;

        // symbol_count stays MONOTONE here. It is documented as informational — how many bars a fetch
        // stored — and a per-symbol write stores exactly one per date, so assigning it would rewrite a
        // whole-market backfill's count down to 1 on every date this archive happens to touch. Taking
        // the larger of the two keeps the more informative number without pretending this call covered
        // a market it never read.
        //
        // market_closed is CLEARED: a stored bar proves the market traded that day. Until 2026-10-13 a failed
        // backfill fetch could record a trading day as closed (CandleBackfillRunner), which covers it for every
        // symbol for good; a real bar written later now re-opens it, so the whole-market pass asks again.
        var coverage = connection.CreateCommand();
        coverage.Transaction = (SqliteTransaction)transaction;
        coverage.CommandText = """
            INSERT INTO daily_bar_coverage (session_date, symbol_count, fetched_utc, market_closed)
            VALUES ($session, 1, $fetched, 0)
            ON CONFLICT (session_date) DO UPDATE SET
                symbol_count = MAX(daily_bar_coverage.symbol_count, 1),
                fetched_utc = excluded.fetched_utc,
                market_closed = 0
            """;
        var coverDate = coverage.Parameters.Add("$session", SqliteType.Text);
        coverage.Parameters.AddWithValue("$fetched", nowUtc);

        var mark = connection.CreateCommand();
        mark.Transaction = (SqliteTransaction)transaction;
        mark.CommandText = """
            INSERT OR IGNORE INTO daily_bar_coverage_symbols (session_date, symbol)
            VALUES ($session, $symbol)
            """;
        var markDate = mark.Parameters.Add("$session", SqliteType.Text);
        // Trimmed and upper-cased, matching how Normalize stores them for the session write. A raw
        // symbol here would write a coverage row GetCoveredDailyDatesAsync cannot match, so the date
        // would look uncovered for ever and the backfill would keep re-fetching it.
        mark.Parameters.AddWithValue("$symbol", symbol.Trim().ToUpperInvariant());

        foreach (var bar in bars)
        {
            ct.ThrowIfCancellationRequested();

            // A forming session is not archived: it would freeze an intraday snapshot as if it were
            // that day's settled candle, and every later read would serve that frozen price as final.
            if (bar.IsLive || bar.IsIntraday) continue;

            var session = bar.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            barSymbol.Value = bar.Symbol;
            barDate.Value = session;
            open.Value = bar.Open.ToString(CultureInfo.InvariantCulture);
            high.Value = bar.High.ToString(CultureInfo.InvariantCulture);
            low.Value = bar.Low.ToString(CultureInfo.InvariantCulture);
            close.Value = bar.Close.ToString(CultureInfo.InvariantCulture);
            prev.Value = bar.PreviousClose is { } p
                ? p.ToString(CultureInfo.InvariantCulture)
                : (object)DBNull.Value;
            volume.Value = bar.Volume;
            await insert.ExecuteNonQueryAsync(ct);

            coverDate.Value = session;
            await coverage.ExecuteNonQueryAsync(ct);

            markDate.Value = session;
            await mark.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task SaveNonTradingDayAsync(DateOnly sessionDate, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var session = sessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var coverage = connection.CreateCommand();
        coverage.Transaction = (SqliteTransaction)transaction;
        coverage.CommandText = """
            INSERT INTO daily_bar_coverage (session_date, symbol_count, fetched_utc, market_closed)
            VALUES ($session, 0, $fetched, 1)
            ON CONFLICT (session_date) DO UPDATE SET
                symbol_count = 0, fetched_utc = excluded.fetched_utc, market_closed = 1
            """;
        coverage.Parameters.AddWithValue("$session", session);
        coverage.Parameters.AddWithValue("$fetched", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await coverage.ExecuteNonQueryAsync(ct);

        // Per-symbol rows are redundant once the whole market is known to have been shut, and leaving
        // them would let the two records disagree about who is covered.
        var drop = connection.CreateCommand();
        drop.Transaction = (SqliteTransaction)transaction;
        drop.CommandText = "DELETE FROM daily_bar_coverage_symbols WHERE session_date = $session";
        drop.Parameters.AddWithValue("$session", session);
        await drop.ExecuteNonQueryAsync(ct);

        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<TradingAgent.Research.PsxCandle>> GetDailyBarsAsync(
        string symbol,
        int maxBars,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        symbol = symbol.Trim().ToUpperInvariant();
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session_date, open, high, low, close, previous_close, volume
            FROM daily_bars
            WHERE symbol = $symbol
            ORDER BY session_date DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$symbol", symbol);
        command.Parameters.AddWithValue("$limit", Math.Clamp(maxBars, 1, 5000));

        var bars = new List<TradingAgent.Research.PsxCandle>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            bars.Add(new TradingAgent.Research.PsxCandle
            {
                Symbol        = symbol,
                Date          = DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Open          = decimal.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                High          = decimal.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                Low           = decimal.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                Close         = decimal.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                PreviousClose = reader.IsDBNull(5)
                                    ? null
                                    : decimal.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                Volume        = reader.GetInt64(6)
            });
        }

        bars.Reverse();
        return bars;
    }

    public async Task<IReadOnlySet<DateOnly>> GetCoveredDailyDatesAsync(
        DateOnly fromInclusive,
        DateOnly toInclusive,
        IReadOnlyCollection<string> symbols,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var wanted = Normalize(symbols);
        var command = connection.CreateCommand();

        if (wanted.Count == 0)
        {
            // No universe to check against, so "on record at all" is the only answer available.
            command.CommandText = """
                SELECT session_date FROM daily_bar_coverage
                WHERE session_date >= $from AND session_date <= $to
                """;
        }
        else
        {
            // A date is skippable only when every requested symbol has been asked for on it. Counting
            // matched rows against the requested total is exact because (session_date, symbol) is the
            // primary key, so the count can never exceed it.
            var names = new List<string>(wanted.Count);
            for (var i = 0; i < wanted.Count; i++)
            {
                var name = $"$s{i}";
                names.Add(name);
                command.Parameters.AddWithValue(name, wanted[i]);
            }

            command.CommandText = $"""
                SELECT c.session_date
                FROM daily_bar_coverage c
                WHERE c.session_date >= $from AND c.session_date <= $to
                  AND (c.market_closed = 1
                       OR (SELECT COUNT(*)
                           FROM daily_bar_coverage_symbols s
                           WHERE s.session_date = c.session_date
                             AND s.symbol IN ({string.Join(",", names)})) = $wanted)
                """;
            command.Parameters.AddWithValue("$wanted", wanted.Count);
        }

        command.Parameters.AddWithValue("$from", fromInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", toInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var dates = new HashSet<DateOnly>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            dates.Add(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));

        return dates;
    }

    public async Task<IReadOnlyDictionary<string, int>> GetCoveredDailyDateCountsAsync(
        DateOnly fromInclusive,
        DateOnly toInclusive,
        IReadOnlyCollection<string> symbols,
        CancellationToken ct = default)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var wanted = Normalize(symbols);
        if (wanted.Count == 0) return counts;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var from = fromInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = toInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Non-trading days are covered for every symbol, so they are counted once here rather than
        // stored as a row per symbol.
        var closedCommand = connection.CreateCommand();
        closedCommand.CommandText = """
            SELECT COUNT(*) FROM daily_bar_coverage
            WHERE session_date >= $from AND session_date <= $to AND market_closed = 1
            """;
        closedCommand.Parameters.AddWithValue("$from", from);
        closedCommand.Parameters.AddWithValue("$to", to);
        var closed = Convert.ToInt32(await closedCommand.ExecuteScalarAsync(ct) ?? 0);

        var command = connection.CreateCommand();
        var names = new List<string>(wanted.Count);
        for (var i = 0; i < wanted.Count; i++)
        {
            var name = $"$s{i}";
            names.Add(name);
            command.Parameters.AddWithValue(name, wanted[i]);
        }

        // Joined so a per-symbol row left over from before a date was reclassified as non-trading is not
        // counted a second time on top of the market-wide total.
        command.CommandText = $"""
            SELECT s.symbol, COUNT(*)
            FROM daily_bar_coverage_symbols s
            JOIN daily_bar_coverage c ON c.session_date = s.session_date
            WHERE s.session_date >= $from AND s.session_date <= $to
              AND c.market_closed = 0
              AND s.symbol IN ({string.Join(",", names)})
            GROUP BY s.symbol
            """;
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$to", to);

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            counts[reader.GetString(0)] = reader.GetInt32(1) + closed;

        if (closed > 0)
            foreach (var symbol in wanted)
                if (!counts.ContainsKey(symbol)) counts[symbol] = closed;

        return counts;
    }

    public async Task<IReadOnlyDictionary<string, SymbolSessionCoverage>> GetDailySessionCoverageAsync(
        DateOnly fromInclusive,
        DateOnly toInclusive,
        IReadOnlyCollection<string> symbols,
        CancellationToken ct = default)
    {
        var coverage = new Dictionary<string, SymbolSessionCoverage>(StringComparer.OrdinalIgnoreCase);
        var wanted = Normalize(symbols);
        if (wanted.Count == 0) return coverage;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var from = fromInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = toInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var names = new List<string>(wanted.Count);
        var command = connection.CreateCommand();
        for (var i = 0; i < wanted.Count; i++)
        {
            var name = $"$s{i}";
            names.Add(name);
            command.Parameters.AddWithValue(name, wanted[i]);
        }
        var inList = string.Join(",", names);

        // LEFT JOIN, not a count difference: a session the symbol was requested for and has no bar on
        // is the only direct evidence that it did not trade that day. market_closed rows are excluded
        // because a shut exchange says nothing about any one symbol.
        command.CommandText = $"""
            SELECT s.symbol,
                   COUNT(*),
                   SUM(CASE WHEN b.symbol IS NULL THEN 1 ELSE 0 END)
            FROM daily_bar_coverage_symbols s
            JOIN daily_bar_coverage c ON c.session_date = s.session_date AND c.market_closed = 0
            LEFT JOIN daily_bars b ON b.symbol = s.symbol AND b.session_date = s.session_date
            WHERE s.session_date >= $from AND s.session_date <= $to
              AND s.symbol IN ({inList})
            GROUP BY s.symbol
            """;
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$to", to);

        var requested = new Dictionary<string, (int Requested, int Blank)>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                requested[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2));
        }

        var span = connection.CreateCommand();
        for (var i = 0; i < wanted.Count; i++)
            span.Parameters.AddWithValue($"$s{i}", wanted[i]);
        span.CommandText = $"""
            SELECT symbol, MIN(session_date), MAX(session_date)
            FROM daily_bars
            WHERE symbol IN ({inList})
            GROUP BY symbol
            """;

        var spans = new Dictionary<string, (DateOnly First, DateOnly Last)>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await span.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                spans[reader.GetString(0)] = (
                    DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        // Every requested symbol is present, including ones with nothing on record: "never asked" is a
        // distinct answer from "asked and it did not trade", and a caller must be able to tell them
        // apart to decide whether a backfill would help.
        foreach (var symbol in wanted)
        {
            var counts = requested.GetValueOrDefault(symbol);
            var found = spans.TryGetValue(symbol, out var range);
            coverage[symbol] = new SymbolSessionCoverage(
                Symbol: symbol,
                SessionsRequested: counts.Requested,
                SessionsWithoutTrade: counts.Blank,
                FirstBarDate: found ? range.First : null,
                LastBarDate: found ? range.Last : null);
        }

        return coverage;
    }

    public async Task<int> ClearDailyCoverageAfterAsync(
        DateOnly settledThrough, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var through = settledThrough.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "DELETE FROM daily_bar_coverage WHERE session_date > $through";
        command.Parameters.AddWithValue("$through", through);
        var removed = await command.ExecuteNonQueryAsync(ct);

        // Dropped with the date marker: a per-symbol row surviving on its own would leave the date
        // refetchable yet still counted as covered for the symbols recorded prematurely.
        var symbolRows = connection.CreateCommand();
        symbolRows.Transaction = (SqliteTransaction)transaction;
        symbolRows.CommandText =
            "DELETE FROM daily_bar_coverage_symbols WHERE session_date > $through";
        symbolRows.Parameters.AddWithValue("$through", through);
        await symbolRows.ExecuteNonQueryAsync(ct);

        await transaction.CommitAsync(ct);

        if (removed > 0)
            _logger.LogInformation(
                "[TradingLedger] Cleared {Count} unsettled daily-coverage marker(s) after {Through}; "
                + "those sessions will be fetched again once settled.", removed, settledThrough);
        return removed;
    }

    /// <summary>Trimmed, upper-cased, de-duplicated symbols, matching how they are stored.</summary>
    private static List<string> Normalize(IReadOnlyCollection<string> symbols) =>
        [.. symbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)];

    public async Task<DailyArchiveStatus> GetDailyArchiveStatusAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(DISTINCT symbol) FROM daily_bars),
                (SELECT COUNT(*) FROM daily_bars),
                (SELECT COUNT(*) FROM daily_bar_coverage),
                (SELECT MIN(session_date) FROM daily_bars),
                (SELECT MAX(session_date) FROM daily_bars)
            """;

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return new DailyArchiveStatus(0, 0, 0, null, null);

        return new DailyArchiveStatus(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.IsDBNull(3) ? null : DateOnly.ParseExact(reader.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.IsDBNull(4) ? null : DateOnly.ParseExact(reader.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    public async Task SaveIntradayBarsAsync(
        IReadOnlyList<TradingAgent.Research.PsxCandle> bars,
        CancellationToken ct = default)
    {
        // Only settled bars are archived. Persisting the in-progress bucket would freeze a partial
        // bar into history the moment a scan happened to run mid-bucket.
        var settled = bars.Where(b => !b.IsLive && b.IsIntraday && b.BucketStartUtc is not null).ToList();
        if (settled.Count == 0) return;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO intraday_bars
                (symbol, interval_minutes, bucket_start_utc, session_date, open, high, low, close, volume, saved_utc)
            VALUES
                ($symbol, $interval, $start, $session, $open, $high, $low, $close, $volume, $saved)
            ON CONFLICT (symbol, interval_minutes, bucket_start_utc) DO UPDATE SET
                open = excluded.open, high = excluded.high, low = excluded.low,
                close = excluded.close, volume = excluded.volume, saved_utc = excluded.saved_utc
            """;

        var symbol = command.Parameters.Add("$symbol", SqliteType.Text);
        var interval = command.Parameters.Add("$interval", SqliteType.Integer);
        var start = command.Parameters.Add("$start", SqliteType.Text);
        var session = command.Parameters.Add("$session", SqliteType.Text);
        var open = command.Parameters.Add("$open", SqliteType.Text);
        var high = command.Parameters.Add("$high", SqliteType.Text);
        var low = command.Parameters.Add("$low", SqliteType.Text);
        var close = command.Parameters.Add("$close", SqliteType.Text);
        var volume = command.Parameters.Add("$volume", SqliteType.Integer);
        var saved = command.Parameters.Add("$saved", SqliteType.Text);
        saved.Value = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        foreach (var bar in settled)
        {
            symbol.Value = bar.Symbol;
            interval.Value = bar.IntervalMinutes;
            start.Value = bar.BucketStartUtc!.Value.ToString("O", CultureInfo.InvariantCulture);
            session.Value = bar.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            open.Value = bar.Open.ToString(CultureInfo.InvariantCulture);
            high.Value = bar.High.ToString(CultureInfo.InvariantCulture);
            low.Value = bar.Low.ToString(CultureInfo.InvariantCulture);
            close.Value = bar.Close.ToString(CultureInfo.InvariantCulture);
            volume.Value = bar.Volume;
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<TradingAgent.Research.PsxCandle>> GetIntradayBarsAsync(
        string symbol,
        int intervalMinutes,
        int maxBars,
        DateTime? beforeUtc = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bucket_start_utc, session_date, open, high, low, close, volume
            FROM intraday_bars
            WHERE symbol = $symbol
              AND interval_minutes = $interval
              AND ($before IS NULL OR bucket_start_utc < $before)
            ORDER BY bucket_start_utc DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$symbol", symbol.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("$interval", intervalMinutes);
        command.Parameters.AddWithValue("$before",
            beforeUtc is null ? DBNull.Value : beforeUtc.Value.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", Math.Clamp(maxBars, 1, 5000));

        var bars = new List<TradingAgent.Research.PsxCandle>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            bars.Add(new TradingAgent.Research.PsxCandle
            {
                Symbol          = symbol.Trim().ToUpperInvariant(),
                BucketStartUtc  = DateTime.Parse(reader.GetString(0), CultureInfo.InvariantCulture,
                                      DateTimeStyles.RoundtripKind),
                Date            = DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                IntervalMinutes = intervalMinutes,
                Open            = decimal.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                High            = decimal.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                Low             = decimal.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                Close           = decimal.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                Volume          = reader.GetInt64(6)
            });
        }

        // Queried newest-first for the LIMIT; the analyzers want oldest-first.
        bars.Reverse();
        return bars;
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized) return;
        await _initializeGate.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            await using var connection = await OpenAsync(ct);
            var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA foreign_keys=ON;
                CREATE TABLE IF NOT EXISTS trading_executions (
                    execution_id TEXT PRIMARY KEY,
                    idempotency_key TEXT NOT NULL UNIQUE,
                    state TEXT NOT NULL,
                    request_json TEXT NOT NULL,
                    result_json TEXT NULL,
                    policy_version TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS inbound_messages (
                    message_id TEXT PRIMARY KEY,
                    source TEXT NOT NULL,
                    sender_id TEXT NULL,
                    received_utc TEXT NOT NULL,
                    body_hash TEXT NOT NULL,
                    authentication_state TEXT NOT NULL,
                    payload_json TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS parsed_signals (
                    signal_id TEXT PRIMARY KEY,
                    message_id TEXT NULL,
                    signal_json TEXT NOT NULL,
                    parser_model TEXT NULL,
                    parser_version TEXT NULL,
                    created_utc TEXT NOT NULL,
                    FOREIGN KEY (message_id) REFERENCES inbound_messages(message_id)
                );
                CREATE TABLE IF NOT EXISTS trade_proposals (
                    proposal_id TEXT PRIMARY KEY,
                    idempotency_key TEXT NOT NULL UNIQUE,
                    status TEXT NOT NULL,
                    proposal_json TEXT NOT NULL,
                    policy_version TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS approvals (
                    approval_id TEXT PRIMARY KEY,
                    proposal_id TEXT NOT NULL,
                    proposal_hash TEXT NOT NULL,
                    actor TEXT NOT NULL,
                    decision TEXT NOT NULL,
                    decided_utc TEXT NOT NULL,
                    FOREIGN KEY (proposal_id) REFERENCES trade_proposals(proposal_id)
                );
                CREATE TABLE IF NOT EXISTS broker_orders (
                    broker_order_id TEXT PRIMARY KEY,
                    execution_id TEXT NOT NULL,
                    client_order_id TEXT NOT NULL UNIQUE,
                    state TEXT NOT NULL,
                    order_json TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    FOREIGN KEY (execution_id) REFERENCES trading_executions(execution_id)
                );
                CREATE TABLE IF NOT EXISTS fills (
                    fill_id TEXT PRIMARY KEY,
                    broker_order_id TEXT NOT NULL,
                    quantity INTEGER NOT NULL,
                    price TEXT NOT NULL,
                    filled_utc TEXT NOT NULL,
                    FOREIGN KEY (broker_order_id) REFERENCES broker_orders(broker_order_id)
                );
                CREATE INDEX IF NOT EXISTS ix_broker_orders_execution
                    ON broker_orders(execution_id);
                CREATE INDEX IF NOT EXISTS ix_fills_order
                    ON fills(broker_order_id);
                -- Local good-until-expiry intents. PSX only accepts DAY orders, so the durable
                -- object is the instruction and each session gets one auditable child placement.
                CREATE TABLE IF NOT EXISTS persistent_order_intents (
                    intent_id          TEXT PRIMARY KEY,
                    symbol             TEXT NOT NULL,
                    action             TEXT NOT NULL,
                    quantity           INTEGER NOT NULL,
                    order_type         TEXT NOT NULL,
                    price              TEXT NULL,
                    limit_price        TEXT NULL,
                    expires_utc        TEXT NOT NULL,
                    state              TEXT NOT NULL DEFAULT 'active',
                    filled_qty         INTEGER NOT NULL DEFAULT 0,
                    last_attempt_date  TEXT NULL,
                    attempt_count      INTEGER NOT NULL DEFAULT 0,
                    last_order_no      TEXT NULL,
                    source_armed_id    TEXT NULL,
                    state_reason       TEXT NULL,
                    note               TEXT NULL,
                    created_utc        TEXT NOT NULL,
                    updated_utc        TEXT NOT NULL,
                    terminal_utc       TEXT NULL,
                    -- See armed_orders.operator_originated: same flag, same default, same reason.
                    operator_originated INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS persistent_order_placements (
                    placement_id       TEXT PRIMARY KEY,
                    intent_id          TEXT NOT NULL,
                    session_date       TEXT NOT NULL,
                    attempt            INTEGER NOT NULL,
                    quantity           INTEGER NOT NULL,
                    broker_order_no    TEXT NULL,
                    execution_id       TEXT NULL,
                    state              TEXT NOT NULL,
                    requested_price    TEXT NULL,
                    submitted_price    TEXT NULL,
                    message            TEXT NULL,
                    created_utc        TEXT NOT NULL,
                    -- One row per ATTEMPT, not per session. A same-day retry (see
                    -- PersistentOrderWorker.TryAutoRetryFailedTodayAsync) is a new attempt with its own
                    -- auditable row, and `attempt` exists to number them. This was UNIQUE(intent_id,
                    -- session_date) until 2026-09-01, which predated retries and made the retry path
                    -- throw SQLite error 19 on every pass once a placement had failed — see
                    -- WidenPlacementUniquenessAsync.
                    UNIQUE(intent_id, session_date, attempt),
                    FOREIGN KEY (intent_id) REFERENCES persistent_order_intents(intent_id)
                );
                CREATE INDEX IF NOT EXISTS ix_persistent_orders_state
                    ON persistent_order_intents(state, expires_utc);
                CREATE INDEX IF NOT EXISTS ix_persistent_placements_intent
                    ON persistent_order_placements(intent_id, session_date);
                CREATE INDEX IF NOT EXISTS ix_persistent_placements_broker
                    ON persistent_order_placements(broker_order_no);
                CREATE TABLE IF NOT EXISTS positions (
                    account_id TEXT NOT NULL,
                    symbol TEXT NOT NULL,
                    quantity INTEGER NOT NULL,
                    average_price TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (account_id, symbol)
                );
                CREATE TABLE IF NOT EXISTS reconciliation_runs (
                    reconciliation_id TEXT PRIMARY KEY,
                    state TEXT NOT NULL,
                    details_json TEXT NOT NULL,
                    started_utc TEXT NOT NULL,
                    completed_utc TEXT NULL
                );
                CREATE TABLE IF NOT EXISTS trading_order_events (
                    event_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    execution_id TEXT NOT NULL,
                    event_type TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    FOREIGN KEY (execution_id) REFERENCES trading_executions(execution_id)
                );
                CREATE TABLE IF NOT EXISTS daily_bars (
                    symbol TEXT NOT NULL,
                    session_date TEXT NOT NULL,
                    open TEXT NOT NULL,
                    high TEXT NOT NULL,
                    low TEXT NOT NULL,
                    close TEXT NOT NULL,
                    previous_close TEXT NULL,
                    volume INTEGER NOT NULL,
                    saved_utc TEXT NOT NULL,
                    PRIMARY KEY (symbol, session_date)
                );
                -- Which dates have been retrieved at all, so the backfill is resumable. market_closed
                -- marks a day the market did not trade, which is covered for every symbol forever;
                -- symbol_count is informational (how many bars that fetch stored).
                CREATE TABLE IF NOT EXISTS daily_bar_coverage (
                    session_date TEXT PRIMARY KEY,
                    symbol_count INTEGER NOT NULL,
                    fetched_utc TEXT NOT NULL,
                    market_closed INTEGER NOT NULL DEFAULT 0
                );
                -- Which symbols each trading date was actually requested for. A session fetch returns
                -- the whole market and is then filtered to the archive universe, so a date-only marker
                -- lost the one fact that matters here: WHICH symbols it covered. Without it, a symbol
                -- added to the universe after a date was fetched could never be filled in — the date
                -- counted as covered, the backfill skipped it, and the symbol stayed permanently short
                -- of the history weekly levels need. Absence of a row means "never requested", not
                -- "did not trade", which is what makes a symbol-targeted backfill possible.
                CREATE TABLE IF NOT EXISTS daily_bar_coverage_symbols (
                    session_date TEXT NOT NULL,
                    symbol       TEXT NOT NULL,
                    PRIMARY KEY (session_date, symbol)
                ) WITHOUT ROWID;
                -- NCCPL's FIPI/LIPI tables, one row per (date, table) as the source served them (the d list, gzipped)
                -- with the fingerprint the repeat check compares, and one row per date for its verdict. History from
                -- 18 Jul 2016, about 5 KB a trading day: no age limit, bounded by the calendar. A settled day (fetched
                -- InvestorFlowsSettledAfterDays or more after its date) is never replaced. docs/investor-flows.md.
                CREATE TABLE IF NOT EXISTS investor_flow_tables (
                    session_date TEXT NOT NULL,
                    endpoint     TEXT NOT NULL,
                    rows_gz      BLOB NOT NULL,
                    row_count    INTEGER NOT NULL,
                    content_hash TEXT NOT NULL,
                    net_by_type  TEXT NOT NULL,
                    fetched_utc  TEXT NOT NULL,
                    -- This table's part in the day's verdict: rows, empty, or repeat (a check fired on it). NULL until judged.
                    verdict      TEXT NULL,
                    PRIMARY KEY (session_date, endpoint)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS investor_flow_days (
                    session_date  TEXT PRIMARY KEY,
                    fetched_utc   TEXT NOT NULL,
                    settled       INTEGER NOT NULL,
                    -- valid | quarantined | absent | closed | pending; NULL until judged.
                    state         TEXT NULL,
                    repeat_of     TEXT NULL,
                    evidence      TEXT NULL,
                    checks        TEXT NULL,
                    -- What PSX's own market data said for a day the source left empty; kept across refetches.
                    psx_traded    INTEGER NULL,
                    judged_utc    TEXT NULL,
                    verdict_final INTEGER NOT NULL DEFAULT 0
                );
                -- A day the source repeated or left empty, filled from the broker's research service: its two answers as
                -- served ({"foreign":…,"local":…}, gzipped). Only gap days, a handful a year; kept with its day, like the
                -- tables above: no age limit, bounded by the calendar. The first fill kept for a day is never replaced.
                CREATE TABLE IF NOT EXISTS investor_flow_fills (
                    session_date TEXT PRIMARY KEY,
                    source       TEXT NOT NULL,
                    fetched_utc  TEXT NOT NULL,
                    rows_gz      BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS intraday_bars (
                    symbol TEXT NOT NULL,
                    interval_minutes INTEGER NOT NULL,
                    bucket_start_utc TEXT NOT NULL,
                    session_date TEXT NOT NULL,
                    open TEXT NOT NULL,
                    high TEXT NOT NULL,
                    low TEXT NOT NULL,
                    close TEXT NOT NULL,
                    volume INTEGER NOT NULL,
                    saved_utc TEXT NOT NULL,
                    PRIMARY KEY (symbol, interval_minutes, bucket_start_utc)
                );
                -- The user's monitoring universe: seeded from AllowedSymbols but independent of it
                -- afterwards. It is also the execution universe when that source is selected.
                CREATE TABLE IF NOT EXISTS watchlist (
                    symbol         TEXT PRIMARY KEY,
                    added_utc      TEXT NOT NULL,
                    source         TEXT NOT NULL,   -- 'seed' | 'user'
                    sort_order     INTEGER NOT NULL DEFAULT 0,
                    pinned         INTEGER NOT NULL DEFAULT 0,
                    alerts_enabled INTEGER NOT NULL DEFAULT 1,
                    notes          TEXT NULL,
                    -- 0 = manual-only: no strategy or plan may originate an order for this symbol,
                    -- the operator still may — including the orders they arm in advance. It narrows
                    -- automation only. Defaults to 1 so nothing changes until asked.
                    auto_trade_enabled INTEGER NOT NULL DEFAULT 1
                );
                -- Single row. seed_hash records the AllowedSymbols the watchlist was seeded from, so
                -- the UI can report that the configured universe has changed since — without ever
                -- re-seeding on its own, which would silently discard the user's edits.
                CREATE TABLE IF NOT EXISTS watchlist_meta (
                    id         INTEGER PRIMARY KEY CHECK (id = 1),
                    seeded_utc TEXT NULL,
                    seed_hash  TEXT NULL
                );
                -- What the monitor remembers between passes. Without it there are no transitions,
                -- only conditions, and a standing situation would be re-reported forever.
                CREATE TABLE IF NOT EXISTS watchlist_state (
                    symbol           TEXT PRIMARY KEY,
                    zone             TEXT NOT NULL,
                    setup            TEXT NOT NULL,
                    support          TEXT NULL,
                    resistance       TEXT NULL,
                    sma_relation     TEXT NULL,
                    rsi_band         TEXT NULL,
                    weekly_breakdown INTEGER NOT NULL DEFAULT 0,
                    streaks_json     TEXT NOT NULL DEFAULT '{}',
                    updated_utc      TEXT NOT NULL
                );
                -- Append-only record of what the monitor raised. evidence_json is snapshotted at raise
                -- time so an alert stays explicable after the market has moved on.
                CREATE TABLE IF NOT EXISTS price_alerts (
                    id TEXT PRIMARY KEY,
                    data_json TEXT NOT NULL,
                    changed_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS watchlist_alerts (
                    alert_id        TEXT PRIMARY KEY,
                    symbol          TEXT NOT NULL,
                    kind            TEXT NOT NULL,
                    severity        TEXT NOT NULL,
                    level_price     TEXT NULL,
                    price           TEXT NOT NULL,
                    interval        TEXT NOT NULL,
                    summary         TEXT NOT NULL,
                    evidence_json   TEXT NOT NULL,
                    weekly_confirmed INTEGER NOT NULL DEFAULT 0,
                    from_live_bar   INTEGER NOT NULL DEFAULT 0,
                    state           TEXT NOT NULL DEFAULT 'new',
                    raised_utc      TEXT NOT NULL,
                    session_date    TEXT NOT NULL
                );
                -- Orders waiting on a condition. Durable so an armed trigger survives a restart, which
                -- is the whole point: a stop that forgets itself when the process bounces is not a stop.
                CREATE TABLE IF NOT EXISTS armed_orders (
                    armed_id      TEXT PRIMARY KEY,
                    symbol        TEXT NOT NULL,
                    trigger_kind  TEXT NOT NULL,
                    trigger_price TEXT NULL,
                    trigger_alert TEXT NULL,
                    action        TEXT NOT NULL,
                    quantity      INTEGER NOT NULL,
                    order_type    TEXT NOT NULL,
                    price         TEXT NULL,
                    limit_price   TEXT NULL,
                    state         TEXT NOT NULL DEFAULT 'armed',
                    armed_utc     TEXT NOT NULL,
                    expires_utc   TEXT NULL,
                    fired_utc     TEXT NULL,
                    execution_id  TEXT NULL,
                    state_reason  TEXT NULL,
                    note          TEXT NULL,
                    source_alert  TEXT NULL,
                    protective_stop_id TEXT NULL,
                    -- Percent triggers ("fire if it drops 3%"). These two are the truth and
                    -- trigger_price above is their projection; reference_price is rewritten in place
                    -- by the trail ratchet while trailing is set.
                    trigger_percent TEXT NULL,
                    reference_price TEXT NULL,
                    trailing        INTEGER NOT NULL DEFAULT 0,
                    persistent_until_filled INTEGER NOT NULL DEFAULT 0,
                    -- 1 = a person armed this by hand. Defaults to 0 so anything that has not claimed
                    -- origination counts as automation and stays refused on a manual-only symbol.
                    operator_originated INTEGER NOT NULL DEFAULT 0,
                    -- Nothing fires before this instant. NULL is the original behaviour: active from
                    -- the moment it was armed. Paired with trigger_kind 'Scheduled' the date IS the
                    -- whole condition; paired with a price kind it postpones when that price starts
                    -- being watched.
                    active_from_utc TEXT NULL,
                    -- Percent triggers only: measure the move from the extreme of this many recent
                    -- TRADING minutes instead of from reference_price. NULL = fixed or trailing.
                    trigger_window_minutes INTEGER NULL,
                    -- A take-profit fired ahead of its limit is pulled back at or below this price:
                    -- the working sell is cancelled and the order re-armed. NULL = works until filled.
                    -- See ArmedOrderPullback. Retention is the table's own.
                    pullback_price TEXT NULL,
                    pullback_count INTEGER NOT NULL DEFAULT 0,
                    rearm_count    INTEGER NOT NULL DEFAULT 0,
                    pullback_requested_utc TEXT NULL,
                    -- Trailing LIMIT only: the worst price it may trade at (BUY maximum, SELL minimum),
                    -- and the tracked extreme of a move that triggered outside it. See
                    -- ArmedOrder.PriceBound / SkippedReference. Retention is the table's own.
                    price_bound TEXT NULL,
                    skipped_reference TEXT NULL,
                    -- Rule orders only: the edition's condition document (opaque here) and its one-line
                    -- summary. See ArmedOrder.ConditionSpec. Retention is the table's own.
                    condition_spec TEXT NULL,
                    condition_summary TEXT NULL,
                    -- Who armed it when not a person at the dashboard (chat, mcp:<agent>). See ArmedOrder.ArmedBy.
                    armed_by TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_armed_orders_state
                    ON armed_orders(state, symbol);
                -- A standing intent to keep a position protected, NOT a queued order. The venue clears
                -- outstanding orders at the close, so the durable thing has to be the intent and the
                -- native day order is re-derived from it each session.
                CREATE TABLE IF NOT EXISTS protective_stops (
                    stop_id           TEXT PRIMARY KEY,
                    symbol            TEXT NOT NULL,
                    parent_armed_id   TEXT NULL,
                    -- The other two entry kinds a stop can hang off; see ProtectiveStop's own doc for
                    -- why an immediate order cannot be measured by a baseline the way an armed one is.
                    parent_execution_id     TEXT NULL,
                    parent_persistent_id    TEXT NULL,
                    stop_trigger      TEXT NOT NULL,
                    stop_limit        TEXT NOT NULL,
                    desired_qty       INTEGER NOT NULL DEFAULT 0,
                    recurring         INTEGER NOT NULL DEFAULT 1,
                    state             TEXT NOT NULL DEFAULT 'pending_fill',
                    -- NULL means "never captured", which is not zero: a stop with no baseline cannot
                    -- measure a fill and refuses to activate rather than sizing a sell off a guess.
                    baseline_qty      INTEGER NULL,
                    placed_qty        INTEGER NOT NULL DEFAULT 0,
                    last_placed_date  TEXT NULL,
                    last_order_no     TEXT NULL,
                    backstop_armed_id TEXT NULL,
                    take_profit_price TEXT NULL,
                    take_profit_armed_id TEXT NULL,
                    created_utc       TEXT NOT NULL,
                    fill_confirmed_utc TEXT NULL,
                    closed_utc        TEXT NULL,
                    state_reason      TEXT NULL,
                    note              TEXT NULL,
                    supersedes_stop_id TEXT NULL,
                    -- See armed_orders.operator_originated: same flag, same default, same reason.
                    operator_originated INTEGER NOT NULL DEFAULT 0,
                    -- 1 = when the stop triggers but its limit is never reached, cancel it and sell at
                    -- market. Opt-in per stop; defaults to 0 so no existing stop changes behaviour.
                    sell_at_market_if_missed INTEGER NOT NULL DEFAULT 0,
                    -- NULL = stays where it was set; N = an edition raises it after each close to close − N × ATR14.
                    trail_atr_multiple TEXT NULL,
                    -- Who authorised this stop to sit below the one it replaces; NULL for every raise (the audit row).
                    lowering_authorized_by TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_protective_stops_state
                    ON protective_stops(state, symbol);
                CREATE INDEX IF NOT EXISTS ix_protective_stops_parent
                    ON protective_stops(parent_armed_id);
                -- One row per native order a protective stop placed (IProtectiveStopOrderLedger), so coverage is
                -- judged order by order against the book rather than from placed_qty, which cannot tell
                -- "placed today" from "still resting" once a halt or a manual cancel takes the order away.
                CREATE TABLE IF NOT EXISTS protective_stop_orders (
                    id                INTEGER PRIMARY KEY AUTOINCREMENT,
                    stop_id           TEXT NOT NULL,
                    session_date      TEXT NOT NULL,
                    -- NULL when the broker gave no number: such an order is never assumed gone.
                    order_no          TEXT NULL,
                    qty               INTEGER NOT NULL,
                    placed_utc        TEXT NOT NULL,
                    state             TEXT NOT NULL DEFAULT 'resting',
                    first_absent_utc  TEXT NULL,
                    last_seen_utc     TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_protective_stop_orders_session
                    ON protective_stop_orders(session_date, stop_id);
                -- The owner's protection plan per held position (IPositionPlanStore, plan step 9). The plan is JSON so the
                -- step-10 rules can add fields without a migration; the version is optimistic concurrency.
                CREATE TABLE IF NOT EXISTS position_plans (
                    symbol      TEXT PRIMARY KEY,
                    plan_json   TEXT NOT NULL,
                    version     INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL,
                    updated_by  TEXT NULL
                );
                -- The decision log for rules running in Shadow (IRuleShadowLog): one row per pass where the shadow
                -- rule would have decided differently from the acting one.
                CREATE TABLE IF NOT EXISTS rule_shadow_decisions (
                    id                INTEGER PRIMARY KEY AUTOINCREMENT,
                    recorded_utc      TEXT NOT NULL,
                    rule              TEXT NOT NULL,
                    symbol            TEXT NULL,
                    subject_id        TEXT NULL,
                    current_decision  TEXT NOT NULL,
                    shadow_decision   TEXT NOT NULL,
                    detail            TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_rule_shadow_decisions_time
                    ON rule_shadow_decisions(recorded_utc, rule);
                -- Edition-neutral strategy lifecycle state. Profile JSON is opaque to core: a plugin
                -- owns its rules while core supplies one durable, auditable storage seam.
                CREATE TABLE IF NOT EXISTS automation_strategy_assignments (
                    symbol         TEXT PRIMARY KEY,
                    profile_id     TEXT NOT NULL,
                    overrides_json TEXT NULL,
                    updated_utc    TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS automation_campaigns (
                    campaign_id       TEXT PRIMARY KEY,
                    symbol            TEXT NOT NULL,
                    profile_id        TEXT NOT NULL,
                    profile_json      TEXT NOT NULL,
                    state             TEXT NOT NULL,
                    origin            TEXT NOT NULL,
                    planned_budget_pkr TEXT NULL,
                    deployed_pkr      TEXT NOT NULL,
                    max_legs          INTEGER NOT NULL,
                    completed_legs    INTEGER NOT NULL,
                    quantity          INTEGER NOT NULL,
                    average_price     TEXT NULL,
                    last_fill_price   TEXT NULL,
                    current_stop      TEXT NULL,
                    high_water_price  TEXT NULL,
                    next_add_price    TEXT NULL,
                    status_message    TEXT NULL,
                    started_utc       TEXT NOT NULL,
                    updated_utc       TEXT NOT NULL,
                    closed_utc        TEXT NULL,
                    version           INTEGER NOT NULL DEFAULT 1
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_automation_campaigns_open_symbol
                    ON automation_campaigns(symbol) WHERE closed_utc IS NULL;
                -- Opaque plugin-owned blobs. Core never parses value_json; see
                -- IAutomationCampaignRepository.GetAutomationStateAsync for the reasoning.
                CREATE TABLE IF NOT EXISTS automation_runtime_state (
                    key         TEXT PRIMARY KEY,
                    value_json  TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS automation_campaign_events (
                    sequence    INTEGER PRIMARY KEY AUTOINCREMENT,
                    campaign_id TEXT NOT NULL,
                    symbol      TEXT NOT NULL,
                    kind        TEXT NOT NULL,
                    message     TEXT NOT NULL,
                    detail_json TEXT NULL,
                    utc         TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_automation_campaign_events_campaign
                    ON automation_campaign_events(campaign_id, sequence DESC);
                CREATE INDEX IF NOT EXISTS ix_automation_campaign_events_symbol
                    ON automation_campaign_events(symbol, sequence DESC);
                -- How finished campaigns actually turned out. Pruned by age AND row count; the two
                -- aggregates below are written as each outcome lands so that pruning these rows
                -- never destroys the longer-run record. See SqliteTradingRepository.Outcomes.cs.
                CREATE TABLE IF NOT EXISTS automation_outcomes (
                    campaign_id            TEXT PRIMARY KEY,
                    symbol                 TEXT NOT NULL,
                    profile_id             TEXT NOT NULL,
                    entry_strategy_id      TEXT NULL,
                    exit_plan_id           TEXT NULL,
                    mode                   TEXT NOT NULL,
                    simulated              INTEGER NOT NULL,
                    opened_utc             TEXT NOT NULL,
                    closed_utc             TEXT NOT NULL,
                    sessions_held          INTEGER NOT NULL,
                    planned_entry          TEXT NULL,
                    planned_stop           TEXT NULL,
                    planned_target         TEXT NULL,
                    initial_risk_per_share TEXT NULL,
                    quantity               INTEGER NOT NULL,
                    deployed_pkr           TEXT NOT NULL,
                    average_cost           TEXT NULL,
                    realised_net_pkr       TEXT NULL,
                    realised_r             TEXT NULL,
                    close_reason           TEXT NOT NULL,
                    regime_at_entry        TEXT NULL,
                    recorded_utc           TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_automation_outcomes_closed
                    ON automation_outcomes(closed_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_automation_outcomes_symbol
                    ON automation_outcomes(symbol, closed_utc DESC);
                -- Small by construction: a few rows per trading day, so it is kept far longer than
                -- the outcomes it summarises. `measured` is the honest denominator for an average —
                -- `trades` counts campaigns that closed, and some close with no computable result.
                CREATE TABLE IF NOT EXISTS automation_outcome_daily (
                    day         TEXT NOT NULL,
                    profile_id  TEXT NOT NULL,
                    mode        TEXT NOT NULL,
                    trades      INTEGER NOT NULL,
                    wins        INTEGER NOT NULL,
                    losses      INTEGER NOT NULL,
                    measured    INTEGER NOT NULL,
                    sum_r       TEXT NOT NULL,
                    sum_net_pkr TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (day, profile_id, mode)
                );
                -- Counted per gate CODE, never per message: a message carries the candidate's own
                -- numbers and so never repeats, which would report every rejection as unique.
                CREATE TABLE IF NOT EXISTS automation_gate_rejections (
                    day         TEXT NOT NULL,
                    strategy_id TEXT NOT NULL,
                    gate_code   TEXT NOT NULL,
                    count       INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (day, strategy_id, gate_code)
                );
                CREATE INDEX IF NOT EXISTS ix_watchlist_alerts_raised
                    ON watchlist_alerts(raised_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_watchlist_alerts_dedupe
                    ON watchlist_alerts(symbol, kind, raised_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_trading_order_events_execution
                    ON trading_order_events(execution_id, event_id);
                CREATE INDEX IF NOT EXISTS ix_intraday_bars_series
                    ON intraday_bars(symbol, interval_minutes, bucket_start_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_daily_bars_series
                    ON daily_bars(symbol, session_date DESC);
                -- The primary key already orders by date; this serves the other direction, counting one
                -- symbol's covered dates across a range.
                CREATE INDEX IF NOT EXISTS ix_daily_bar_coverage_symbols_symbol
                    ON daily_bar_coverage_symbols(symbol, session_date);
                CREATE INDEX IF NOT EXISTS ix_trade_proposals_status_created
                    ON trade_proposals(status, created_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_trading_executions_state_created
                    ON trading_executions(state, created_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_reconciliation_runs_started
                    ON reconciliation_runs(started_utc DESC);
                """;
            await command.ExecuteNonQueryAsync(ct);

            // ── Additive migrations ───────────────────────────────────────────
            // CREATE TABLE IF NOT EXISTS never alters an existing table, so columns added after a
            // database was first created have to be applied separately. Each is attempted
            // independently and a "duplicate column" failure is the expected no-op on an
            // already-migrated database — cheaper and clearer than maintaining a version table for
            // what are purely additive, nullable columns.
            // Correlation id — additive and nullable on purpose. Rows written before this shipped
            // have no id and must read as "unknown", never as a wrong one; and a write path that
            // runs outside any correlation (a manual repair, a test) still succeeds. Invariant:
            // unknown is not zero, and here it is simply NULL.
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "parent_execution_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "parent_persistent_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "take_profit_price", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "take_profit_armed_id", "TEXT NULL", ct);

            await AddColumnIfMissingAsync(connection, "trade_proposals", "correlation_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trading_executions", "correlation_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trading_executions", "client_operation_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trading_executions", "client_request_hash", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trading_executions", "client_operation_expires_utc", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trading_executions", "client_operation_kind", "TEXT NOT NULL DEFAULT 'order'", ct);
            var operationIndex = connection.CreateCommand();
            operationIndex.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ix_execution_client_operation ON trading_executions(client_operation_id) WHERE client_operation_id IS NOT NULL";
            await operationIndex.ExecuteNonQueryAsync(ct);
            await AddColumnIfMissingAsync(connection, "trading_order_events", "correlation_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "reconciliation_runs", "correlation_id", "TEXT NULL", ct);

            await AddColumnIfMissingAsync(connection, "trade_proposals", "execution_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trade_proposals", "state_reason", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(connection, "trade_proposals", "terminal_utc", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "daily_bar_coverage", "market_closed", "INTEGER NOT NULL DEFAULT 0", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "protective_stop_id", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "watchlist", "pinned", "INTEGER NOT NULL DEFAULT 0", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "trigger_percent", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "reference_price", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "trailing", "INTEGER NOT NULL DEFAULT 0", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "persistent_until_filled", "INTEGER NOT NULL DEFAULT 0", ct);
            // Defaults to 1 (automation allowed) so an existing watchlist keeps behaving exactly as it
            // did: this is an opt-in restriction, and a migration that silently froze automation for
            // every watched symbol would be the same bug in the other direction.
            await AddColumnIfMissingAsync(
                connection, "watchlist", "auto_trade_enabled", "INTEGER NOT NULL DEFAULT 1", ct);
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "supersedes_stop_id", "TEXT NULL", ct);
            // Who originated the instruction: 1 = a person, 0 = automation. Defaults to 0 for every
            // existing row, which keeps the manual-only rule exactly as strict as it was for orders
            // written before the column existed. Nothing is silently promoted to "the operator asked
            // for this" by a migration.
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "operator_originated", "INTEGER NOT NULL DEFAULT 0", ct);
            // The lower time bound: nothing fires before it. NULL for every existing row, which is
            // "active from the moment it was armed" — exactly how they already behave, so no order
            // written before this column existed is postponed by the migration.
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "active_from_utc", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "trigger_window_minutes", "INTEGER NULL", ct);
            // NULL / 0 for every existing row: an order armed before pull-backs existed works until
            // filled, exactly as it did.
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "pullback_price", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "pullback_count", "INTEGER NOT NULL DEFAULT 0", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "rearm_count", "INTEGER NOT NULL DEFAULT 0", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "pullback_requested_utc", "TEXT NULL", ct);
            // NULL for every existing row: an order armed before price bounds existed is the ordinary
            // one-way trail, unbounded and never skipped.
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "price_bound", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "skipped_reference", "TEXT NULL", ct);
            // NULL for every existing row: only a Rule order carries a condition document.
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "condition_spec", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "condition_summary", "TEXT NULL", ct);
            // NULL for every existing row: each was armed by a person at the dashboard or by core's own workers.
            await AddColumnIfMissingAsync(
                connection, "armed_orders", "armed_by", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "operator_originated", "INTEGER NOT NULL DEFAULT 0", ct);
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "sell_at_market_if_missed", "INTEGER NOT NULL DEFAULT 0", ct);
            // NULL for every existing row: none of them trails.
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "trail_atr_multiple", "TEXT NULL", ct);
            // NULL for every existing row: none was a lowering anybody authorised.
            await AddColumnIfMissingAsync(
                connection, "protective_stops", "lowering_authorized_by", "TEXT NULL", ct);
            await AddColumnIfMissingAsync(
                connection, "persistent_order_intents", "operator_originated",
                "INTEGER NOT NULL DEFAULT 0", ct);
            // Time-based alert confirmation needs to remember WHEN each condition started holding.
            await AddColumnIfMissingAsync(
                connection, "watchlist_state", "held_since_json", "TEXT NULL", ct);
            await WidenPlacementUniquenessAsync(connection, ct);
            await SeedPerSymbolCoverageAsync(connection, ct);

            _initialized = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TradingLedger] Database initialization failed.");
            throw;
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    // ── Watchlist ─────────────────────────────────────────────────────────────

    public async Task<WatchlistSnapshot> GetWatchlistAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var entries = new List<WatchlistEntry>();
        var read = connection.CreateCommand();
        read.CommandText = """
            SELECT symbol, added_utc, source, sort_order, pinned, alerts_enabled, notes,
                   auto_trade_enabled
            FROM watchlist
            ORDER BY pinned DESC, sort_order, symbol
            """;
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                entries.Add(new WatchlistEntry(
                    reader.GetString(0),
                    ParseUtc(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetInt64(4) != 0,
                    reader.GetInt64(5) != 0,
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetInt64(7) != 0));
            }
        }

        var meta = connection.CreateCommand();
        meta.CommandText = "SELECT seeded_utc, seed_hash FROM watchlist_meta WHERE id = 1";
        await using var metaReader = await meta.ExecuteReaderAsync(ct);
        DateTime? seededUtc = null;
        string? seedHash = null;
        if (await metaReader.ReadAsync(ct))
        {
            seededUtc = metaReader.IsDBNull(0) ? null : ParseUtc(metaReader.GetString(0));
            seedHash = metaReader.IsDBNull(1) ? null : metaReader.GetString(1);
        }

        return new WatchlistSnapshot(entries, seededUtc, seedHash);
    }

    public async Task<bool> EnsureWatchlistSeededAsync(
        IReadOnlyList<string> seed, string seedHash, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Claim the seeding right by inserting the single meta row. INSERT OR IGNORE means the second
        // caller (another process, or a concurrent first request) inserts nothing and stops here, so
        // the seed cannot be applied twice.
        var claim = connection.CreateCommand();
        claim.Transaction = (SqliteTransaction)transaction;
        claim.CommandText = """
            INSERT OR IGNORE INTO watchlist_meta (id, seeded_utc, seed_hash)
            VALUES (1, $now, $hash)
            """;
        claim.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        claim.Parameters.AddWithValue("$hash", seedHash);
        if (await claim.ExecuteNonQueryAsync(ct) != 1)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        await InsertWatchlistSymbolsAsync(connection, (SqliteTransaction)transaction, seed, "seed", ct);
        await transaction.CommitAsync(ct);

        _logger.LogInformation(
            "[Watchlist] Seeded {Count} symbol(s) from AllowedSymbols. Edits from here on are the "
            + "user's; the configured list is no longer followed automatically.", seed.Count);
        return true;
    }

    public async Task<bool> AddWatchlistSymbolAsync(
        string symbol, string source, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // Appended at the end of the display order rather than inserted alphabetically: a symbol the
        // user just added should be where they can see it.
        //
        // auto_trade_enabled starts at 0 (manual-only) regardless of the master automation switch.
        // A symbol just added has no stop, no target and no plan behind it yet, and the master switch
        // is an account-wide decision the operator already made for symbols they'd reviewed — it was
        // never a statement about a stock that didn't exist on the list a moment ago. The operator
        // opts a symbol into automation explicitly, the same way they'd confirm a stop and a target.
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO watchlist
                (symbol, added_utc, source, sort_order, alerts_enabled, auto_trade_enabled)
            VALUES ($symbol, $now, $source,
                    COALESCE((SELECT MAX(sort_order) + 1 FROM watchlist), 0), 1, 0)
            """;
        command.Parameters.AddWithValue("$symbol", symbol);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$source", source);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<WatchlistBulkApplyResult> ApplyWatchlistSymbolsAsync(
        IReadOnlyList<string> symbols, bool replace, string source, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var target = symbols
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(symbol => symbol, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var targetSet = target.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var existing = new List<string>();
        var read = connection.CreateCommand();
        read.Transaction = (SqliteTransaction)transaction;
        read.CommandText = "SELECT symbol FROM watchlist ORDER BY pinned DESC, sort_order, symbol";
        await using (var reader = await read.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(0));

        var existingSet = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var preserved = existing.Count(targetSet.Contains);
        var removed = replace ? existing.Count(symbol => !targetSet.Contains(symbol)) : 0;

        if (replace && removed > 0)
        {
            foreach (var symbol in existing.Where(symbol => !targetSet.Contains(symbol)))
            {
                var delete = connection.CreateCommand();
                delete.Transaction = (SqliteTransaction)transaction;
                delete.CommandText = "DELETE FROM watchlist WHERE symbol = $symbol";
                delete.Parameters.AddWithValue("$symbol", symbol);
                await delete.ExecuteNonQueryAsync(ct);
            }
        }

        var added = 0;
        var nextOrder = existing.Count == 0 ? 0 : existing.Count;
        foreach (var symbol in target.Where(symbol => !existingSet.Contains(symbol)))
        {
            var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            // See AddWatchlistSymbolAsync: auto_trade_enabled starts at 0 here too. A preset (e.g. a
            // whole index) can add many symbols at once, none of which have been reviewed individually
            // — the master automation switch is not consent for stocks that weren't on the list yet.
            insert.CommandText = """
                INSERT INTO watchlist
                    (symbol, added_utc, source, sort_order, alerts_enabled, auto_trade_enabled)
                VALUES ($symbol, $now, $source, $order, 1, 0)
                """;
            insert.Parameters.AddWithValue("$symbol", symbol);
            insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            insert.Parameters.AddWithValue("$source", source);
            insert.Parameters.AddWithValue("$order", nextOrder++);
            added += await insert.ExecuteNonQueryAsync(ct);
        }

        // Close order gaps after replacement while retaining the user's relative order for rows that
        // survived. New index members follow alphabetically, making the result stable and predictable.
        var finalOrder = existing.Where(symbol => !replace || targetSet.Contains(symbol))
            .Concat(target.Where(symbol => !existingSet.Contains(symbol)))
            .ToList();
        for (var i = 0; i < finalOrder.Count; i++)
        {
            var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE watchlist SET sort_order = $order WHERE symbol = $symbol";
            update.Parameters.AddWithValue("$order", i);
            update.Parameters.AddWithValue("$symbol", finalOrder[i]);
            await update.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return new WatchlistBulkApplyResult(finalOrder.Count, added, removed, preserved);
    }

    public async Task<bool> RemoveWatchlistSymbolAsync(string symbol, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM watchlist WHERE symbol = $symbol";
        command.Parameters.AddWithValue("$symbol", symbol);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> UpdateWatchlistSymbolAsync(
        string symbol, bool? alertsEnabled, string? notes, bool? pinned = null,
        bool? autoTradeEnabled = null, CancellationToken ct = default)
    {
        if (alertsEnabled is null && notes is null && pinned is null && autoTradeEnabled is null)
            return true;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        // COALESCE against the parameter keeps an unspecified field untouched, so a PATCH of one
        // field cannot blank the other.
        command.CommandText = """
            UPDATE watchlist
               SET alerts_enabled     = COALESCE($alerts, alerts_enabled),
                   notes              = COALESCE($notes, notes),
                   pinned             = COALESCE($pinned, pinned),
                   auto_trade_enabled = COALESCE($autoTrade, auto_trade_enabled)
             WHERE symbol = $symbol
            """;
        command.Parameters.AddWithValue("$symbol", symbol);
        command.Parameters.AddWithValue("$alerts",
            alertsEnabled is null ? DBNull.Value : alertsEnabled.Value ? 1 : 0);
        command.Parameters.AddWithValue("$notes", notes ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$pinned",
            pinned is null ? DBNull.Value : pinned.Value ? 1 : 0);
        command.Parameters.AddWithValue("$autoTrade",
            autoTradeEnabled is null ? DBNull.Value : autoTradeEnabled.Value ? 1 : 0);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<int> SetWatchlistAutoTradeEnabledAsync(
        bool autoTradeEnabled, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE watchlist SET auto_trade_enabled = $enabled";
        command.Parameters.AddWithValue("$enabled", autoTradeEnabled ? 1 : 0);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ReorderWatchlistAsync(
        IReadOnlyList<string> symbols, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var read = connection.CreateCommand();
        read.Transaction = (SqliteTransaction)transaction;
        read.CommandText = "SELECT symbol FROM watchlist";
        await using (var reader = await read.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(0));

        var requested = symbols
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => s.Length > 0)
            .ToList();
        if (requested.Count != existing.Count
            || requested.Distinct(StringComparer.OrdinalIgnoreCase).Count() != requested.Count
            || requested.Any(s => !existing.Contains(s)))
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        for (var i = 0; i < requested.Count; i++)
        {
            var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE watchlist SET sort_order = $order WHERE symbol = $symbol";
            update.Parameters.AddWithValue("$order", i);
            update.Parameters.AddWithValue("$symbol", requested[i]);
            await update.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<int> ResetWatchlistAsync(
        IReadOnlyList<string> seed, string seedHash, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var clear = connection.CreateCommand();
        clear.Transaction = (SqliteTransaction)transaction;
        clear.CommandText = "DELETE FROM watchlist";
        await clear.ExecuteNonQueryAsync(ct);

        await InsertWatchlistSymbolsAsync(connection, (SqliteTransaction)transaction, seed, "seed", ct);

        var stamp = connection.CreateCommand();
        stamp.Transaction = (SqliteTransaction)transaction;
        stamp.CommandText = """
            INSERT INTO watchlist_meta (id, seeded_utc, seed_hash) VALUES (1, $now, $hash)
            ON CONFLICT(id) DO UPDATE SET seeded_utc = $now, seed_hash = $hash
            """;
        stamp.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        stamp.Parameters.AddWithValue("$hash", seedHash);
        await stamp.ExecuteNonQueryAsync(ct);

        await transaction.CommitAsync(ct);
        _logger.LogInformation("[Watchlist] Reset to the configured allowed list ({Count} symbols).",
            seed.Count);
        return seed.Count;
    }

    public async Task<IReadOnlyDictionary<string, int>> GetDailyBarCountsAsync(
        IReadOnlyList<string> symbols, CancellationToken ct = default)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (symbols.Count == 0) return counts;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // One grouped scan over the requested symbols rather than a query each: the watchlist can hold
        // a hundred symbols and this feeds a page load.
        var command = connection.CreateCommand();
        var names = new List<string>(symbols.Count);
        for (var i = 0; i < symbols.Count; i++)
        {
            var name = $"$s{i}";
            names.Add(name);
            command.Parameters.AddWithValue(name, symbols[i]);
        }
        command.CommandText =
            $"SELECT symbol, COUNT(*) FROM daily_bars WHERE symbol IN ({string.Join(",", names)}) "
            + "GROUP BY symbol";

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    // ── Monitor state and alerts ──────────────────────────────────────────────

    public async Task<IReadOnlyDictionary<string, SymbolMonitorState>> GetMonitorStatesAsync(
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT symbol, zone, setup, support, resistance, sma_relation, rsi_band,
                   weekly_breakdown, streaks_json, updated_utc, held_since_json
            FROM watchlist_state
            """;

        var states = new Dictionary<string, SymbolMonitorState>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var symbol = reader.GetString(0);
            states[symbol] = new SymbolMonitorState
            {
                Symbol          = symbol,
                Zone            = Enum.TryParse<PriceZone>(reader.GetString(1), out var zone)
                                      ? zone : PriceZone.Unknown,
                Setup           = Enum.TryParse<TradeSetup>(reader.GetString(2), out var setup)
                                      ? setup : TradeSetup.InsufficientData,
                Support         = ParseDecimal(reader, 3),
                Resistance      = ParseDecimal(reader, 4),
                SmaRelation     = reader.IsDBNull(5) ? null : reader.GetString(5),
                RsiBand         = reader.IsDBNull(6) ? null : reader.GetString(6),
                WeeklyBreakdown = reader.GetInt64(7) != 0,
                Streaks         = ParseStreaks(reader.GetString(8)),
                UpdatedUtc      = ParseUtc(reader.GetString(9)),
                // Absent on a row written before confirmation became time-based. An empty map simply
                // restarts every hold clock at the next pass, which delays an alert by the confirm
                // window once and never fires one early.
                HeldSince       = reader.IsDBNull(10)
                                      ? new Dictionary<AlertKind, DateTime>()
                                      : ParseHeldSince(reader.GetString(10)),
                IsNew           = false
            };
        }
        return states;
    }

    public async Task SaveMonitorStateAsync(SymbolMonitorState state, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO watchlist_state
                (symbol, zone, setup, support, resistance, sma_relation, rsi_band,
                 weekly_breakdown, streaks_json, updated_utc, held_since_json)
            VALUES ($symbol, $zone, $setup, $support, $resistance, $sma, $rsi,
                    $breakdown, $streaks, $now, $held)
            ON CONFLICT(symbol) DO UPDATE SET
                zone = $zone, setup = $setup, support = $support, resistance = $resistance,
                sma_relation = $sma, rsi_band = $rsi, weekly_breakdown = $breakdown,
                streaks_json = $streaks, updated_utc = $now, held_since_json = $held
            """;
        command.Parameters.AddWithValue("$symbol", state.Symbol);
        command.Parameters.AddWithValue("$zone", state.Zone.ToString());
        command.Parameters.AddWithValue("$setup", state.Setup.ToString());
        command.Parameters.AddWithValue("$support", Money(state.Support));
        command.Parameters.AddWithValue("$resistance", Money(state.Resistance));
        command.Parameters.AddWithValue("$sma", state.SmaRelation ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$rsi", state.RsiBand ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$breakdown", state.WeeklyBreakdown ? 1 : 0);
        command.Parameters.AddWithValue("$streaks", JsonSerializer.Serialize(
            state.Streaks.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value)));
        command.Parameters.AddWithValue("$now", state.UpdatedUtc.ToString("O"));
        command.Parameters.AddWithValue("$held", JsonSerializer.Serialize(
            state.HeldSince.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value.ToString("O"))));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<string> SaveAlertAsync(
        DetectedAlert alert, DateOnly sessionDate, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var id = Guid.NewGuid().ToString("N");
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO watchlist_alerts
                (alert_id, symbol, kind, severity, level_price, price, interval, summary,
                 evidence_json, weekly_confirmed, from_live_bar, state, raised_utc, session_date)
            VALUES ($id, $symbol, $kind, $severity, $level, $price, $interval, $summary,
                    $evidence, $confirmed, $live, 'new', $now, $session)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$symbol", alert.Symbol);
        command.Parameters.AddWithValue("$kind", alert.Kind.ToString());
        command.Parameters.AddWithValue("$severity", alert.Severity.ToString());
        command.Parameters.AddWithValue("$level", Money(alert.LevelPrice));
        command.Parameters.AddWithValue("$price", alert.Price.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$interval", alert.Interval);
        command.Parameters.AddWithValue("$summary", alert.Summary);
        command.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(alert.Reasons));
        command.Parameters.AddWithValue("$confirmed", alert.WeeklyConfirmed ? 1 : 0);
        command.Parameters.AddWithValue("$live", alert.FromLiveBar ? 1 : 0);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue(
            "$session", sessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<bool> HasRecentAlertAsync(
        string symbol, AlertKind kind, decimal? levelPrice, DateTime since, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        // Levels are compared as rounded text: the same structural level re-derived on the next pass
        // can differ in the last paisa, and treating that as a new level would defeat the cooldown.
        command.CommandText = """
            SELECT 1 FROM watchlist_alerts
            WHERE symbol = $symbol AND kind = $kind AND raised_utc >= $since
              AND ($level IS NULL OR level_price IS NULL OR level_price = $level)
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$symbol", symbol);
        command.Parameters.AddWithValue("$kind", kind.ToString());
        command.Parameters.AddWithValue("$since", since.ToString("O"));
        command.Parameters.AddWithValue("$level", Money(levelPrice));
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<IReadOnlyList<AlertRecord>> GetAlertsAsync(
        string? symbol = null, string? state = null, int limit = 100, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT alert_id, symbol, kind, severity, level_price, price, interval, summary,
                   evidence_json, weekly_confirmed, from_live_bar, state, raised_utc, session_date
            FROM watchlist_alerts
            WHERE ($symbol IS NULL OR symbol = $symbol)
              AND ($state IS NULL OR state = $state)
            ORDER BY raised_utc DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$symbol", (object?)symbol?.ToUpperInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", (object?)state ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        var alerts = new List<AlertRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            alerts.Add(ReadAlert(reader));
        return alerts;
    }

    /// <summary>Shared projection so the by-id and list queries cannot drift apart.</summary>
    private static AlertRecord ReadAlert(Microsoft.Data.Sqlite.SqliteDataReader reader) => new()
    {
        AlertId         = reader.GetString(0),
        Symbol          = reader.GetString(1),
        Kind            = reader.GetString(2),
        Severity        = reader.GetString(3),
        LevelPrice      = ParseDecimal(reader, 4),
        Price           = decimal.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
        Interval        = reader.GetString(6),
        Summary         = reader.GetString(7),
        Reasons         = JsonSerializer.Deserialize<List<string>>(reader.GetString(8)) ?? [],
        WeeklyConfirmed = reader.GetInt64(9) != 0,
        FromLiveBar     = reader.GetInt64(10) != 0,
        State           = reader.GetString(11),
        RaisedUtc       = ParseUtc(reader.GetString(12)),
        SessionDate     = reader.GetString(13)
    };

    public async Task<AlertRecord?> GetAlertAsync(string alertId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT alert_id, symbol, kind, severity, level_price, price, interval, summary,
                   evidence_json, weekly_confirmed, from_live_bar, state, raised_utc, session_date
            FROM watchlist_alerts
            WHERE alert_id = $id
            """;
        command.Parameters.AddWithValue("$id", alertId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAlert(reader) : null;
    }

    public async Task<bool> SetAlertStateAsync(string alertId, string state, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE watchlist_alerts SET state = $state WHERE alert_id = $id";
        command.Parameters.AddWithValue("$id", alertId);
        command.Parameters.AddWithValue("$state", state);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<int> SetAlertsStateAsync(
        IReadOnlyCollection<string>? alertIds,
        string state,
        string? fromState = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        var where = new List<string>();

        if (alertIds is not null)
        {
            var ids = alertIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (ids.Count == 0) return 0;

            var parameters = new List<string>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                var name = $"$id{i}";
                parameters.Add(name);
                command.Parameters.AddWithValue(name, ids[i]);
            }
            where.Add($"alert_id IN ({string.Join(",", parameters)})");
        }

        if (!string.IsNullOrWhiteSpace(fromState))
        {
            where.Add("state = $from_state");
            command.Parameters.AddWithValue("$from_state", fromState.Trim());
        }

        command.CommandText = "UPDATE watchlist_alerts SET state = $state"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "");
        command.Parameters.AddWithValue("$state", state);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, int>> GetOpenAlertCountsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT symbol, COUNT(*) FROM watchlist_alerts WHERE state = 'new' GROUP BY symbol";

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    public async Task<int> PruneAlertsAsync(DateTime before, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM watchlist_alerts WHERE raised_utc < $before";
        command.Parameters.AddWithValue("$before", before.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct);
    }

    // ── Armed orders ──────────────────────────────────────────────────────────

    public async Task<string> SaveArmedOrderAsync(ArmedOrder order, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO armed_orders
                (armed_id, symbol, trigger_kind, trigger_price, trigger_alert, action, quantity,
                 order_type, price, limit_price, state, armed_utc, expires_utc, note, source_alert,
                 protective_stop_id, trigger_percent, reference_price, trailing,
                 persistent_until_filled, operator_originated, active_from_utc, trigger_window_minutes,
                 pullback_price, pullback_count, rearm_count, price_bound, skipped_reference,
                 condition_spec, condition_summary, armed_by)
            VALUES ($id, $symbol, $kind, $tprice, $talert, $action, $qty,
                    $otype, $price, $limit, $state, $armed, $expires, $note, $alert, $stop,
                    $tpercent, $reference, $trailing, $persistent, $operator, $activeFrom, $window,
                    $pullback, $pullbacks, $rearms, $bound, $skipped, $conditionSpec, $conditionSummary, $armedBy)
            """;
        command.Parameters.AddWithValue("$id", order.ArmedId);
        command.Parameters.AddWithValue("$symbol", order.Symbol);
        command.Parameters.AddWithValue("$kind", order.TriggerKind.ToString());
        command.Parameters.AddWithValue("$tprice", Money(order.TriggerPrice));
        command.Parameters.AddWithValue("$talert",
            order.TriggerAlertKind?.ToString() ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$action", order.Action);
        command.Parameters.AddWithValue("$qty", order.Quantity);
        command.Parameters.AddWithValue("$otype", order.OrderType);
        command.Parameters.AddWithValue("$price", Money(order.Price));
        command.Parameters.AddWithValue("$limit", Money(order.LimitPrice));
        command.Parameters.AddWithValue("$state", order.State);
        command.Parameters.AddWithValue("$armed", order.ArmedUtc.ToString("O"));
        command.Parameters.AddWithValue("$expires",
            order.ExpiresUtc?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$note", order.Note ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$alert", order.SourceAlertId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$stop", order.ProtectiveStopId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$tpercent", Money(order.TriggerPercent));
        command.Parameters.AddWithValue("$reference", Money(order.ReferencePrice));
        command.Parameters.AddWithValue("$trailing", order.Trailing ? 1 : 0);
        command.Parameters.AddWithValue("$persistent", order.PersistentUntilFilled ? 1 : 0);
        command.Parameters.AddWithValue("$operator", order.OperatorOriginated ? 1 : 0);
        command.Parameters.AddWithValue("$activeFrom",
            order.ActiveFromUtc?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$window",
            order.TriggerWindowMinutes ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$pullback", Money(order.PullbackPrice));
        command.Parameters.AddWithValue("$pullbacks", order.PullbackCount);
        command.Parameters.AddWithValue("$rearms", order.RearmCount);
        command.Parameters.AddWithValue("$bound", Money(order.PriceBound));
        command.Parameters.AddWithValue("$skipped", Money(order.SkippedReference));
        command.Parameters.AddWithValue("$conditionSpec", order.ConditionSpec ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$conditionSummary", order.ConditionSummary ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$armedBy", order.ArmedBy ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
        return order.ArmedId;
    }

    public async Task<IReadOnlyList<ArmedOrder>> GetArmedOrdersAsync(
        bool armedOnly = true, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT armed_id, symbol, trigger_kind, trigger_price, trigger_alert, action, quantity,
                   order_type, price, limit_price, state, armed_utc, expires_utc, fired_utc,
                   execution_id, state_reason, note, source_alert, protective_stop_id,
                   trigger_percent, reference_price, trailing, persistent_until_filled,
                   operator_originated, active_from_utc, trigger_window_minutes,
                   pullback_price, pullback_count, rearm_count, pullback_requested_utc,
                   price_bound, skipped_reference, condition_spec, condition_summary, armed_by
            FROM armed_orders
            {(armedOnly ? "WHERE state = 'armed'" : "")}
            ORDER BY armed_utc DESC
            """;

        var orders = new List<ArmedOrder>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) orders.Add(ReadArmedOrder(reader));
        return orders;
    }

    public async Task<bool> TrySetArmedOrderStateAsync(
        string armedId,
        string expectedState,
        string newState,
        string? reason = null,
        string? executionId = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // Compare-and-set, so a trigger evaluated by two overlapping passes cannot fire twice.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET state = $new,
                   state_reason = COALESCE($reason, state_reason),
                   execution_id = COALESCE($execution, execution_id),
                   fired_utc = CASE WHEN $new = 'fired' THEN $now ELSE fired_utc END
             WHERE armed_id = $id AND state = $expected
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$expected", expectedState);
        command.Parameters.AddWithValue("$new", newState);
        command.Parameters.AddWithValue("$reason", reason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$execution", executionId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TrySetArmedOrderTrailAsync(
        string armedId,
        decimal reference,
        decimal triggerPrice,
        bool ratchetUp,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // The one-way guard is IN the statement, not in the caller. Two overlapping passes can read
        // different prices and write them in either order, and without the comparison here the later
        // write simply wins — which would move a trailing stop's level back down and quietly widen
        // the risk it was armed to cap. CAST because prices are stored as text.
        var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE armed_orders
               SET reference_price   = $reference,
                   trigger_price     = $trigger,
                   -- A strictly new extreme is exactly what releases a skipped move, so the release
                   -- rides in the same guarded write: no pass can see the new low without the lock
                   -- being gone, or the lock gone without the new low.
                   skipped_reference = NULL
             WHERE armed_id = $id
               AND state    = 'armed'
               AND trailing = 1
               AND (reference_price IS NULL
                    OR CAST(reference_price AS REAL) {(ratchetUp ? "<" : ">")} CAST($reference AS REAL))
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$reference", Money(reference));
        command.Parameters.AddWithValue("$trigger", Money(triggerPrice));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TrySetArmedOrderTrailSkipAsync(
        string armedId,
        decimal reference,
        string reason,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // Compare-and-set on the reference the skip was measured from. A pass that ratcheted to a new
        // extreme in between has already made the move this one would lock out stale, so the write
        // must miss rather than lock the order against a low (or high) it has since left behind.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET skipped_reference = reference_price,
                   state_reason      = $reason
             WHERE armed_id = $id
               AND state    = 'armed'
               AND trailing = 1
               AND skipped_reference IS NULL
               AND reference_price IS NOT NULL
               AND CAST(reference_price AS REAL) = CAST($reference AS REAL)
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$reference", Money(reference));
        command.Parameters.AddWithValue("$reason", reason);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<ArmedOrder>> GetArmedOrdersWatchedForPullbackAsync(
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT armed_id, symbol, trigger_kind, trigger_price, trigger_alert, action, quantity,
                   order_type, price, limit_price, state, armed_utc, expires_utc, fired_utc,
                   execution_id, state_reason, note, source_alert, protective_stop_id,
                   trigger_percent, reference_price, trailing, persistent_until_filled,
                   operator_originated, active_from_utc, trigger_window_minutes,
                   pullback_price, pullback_count, rearm_count, pullback_requested_utc,
                   price_bound, skipped_reference, condition_spec, condition_summary, armed_by
            FROM armed_orders
            WHERE state = 'fired' AND pullback_price IS NOT NULL
            ORDER BY armed_utc DESC
            """;

        var orders = new List<ArmedOrder>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) orders.Add(ReadArmedOrder(reader));
        return orders;
    }

    public async Task<bool> TryRequestArmedOrderPullbackAsync(
        string armedId, string reason, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        // Compare-and-set on the marker being ABSENT, so two overlapping passes cannot both start a
        // pull-back, and one already ended (pullback_price cleared) cannot be restarted.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET pullback_requested_utc = $now,
                   state_reason = $reason
             WHERE armed_id = $id AND state = 'fired'
               AND pullback_price IS NOT NULL AND pullback_requested_utc IS NULL
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TryRearmAfterPullbackAsync(
        string armedId, PullbackRearm rearm, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        // Only a row whose pull-back THIS system requested may go back to armed. A fired order whose
        // persistent order a person cancelled carries no marker, and stays fired.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET state = 'armed',
                   quantity = $qty,
                   trigger_price = $trigger,
                   pullback_price = $pullback,
                   pullback_count = $pullbacks,
                   rearm_count = $rearms,
                   pullback_requested_utc = NULL,
                   state_reason = $reason
             WHERE armed_id = $id AND state = 'fired' AND pullback_requested_utc IS NOT NULL
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$qty", rearm.Quantity);
        command.Parameters.AddWithValue("$trigger", Money(rearm.TriggerPrice));
        command.Parameters.AddWithValue("$pullback", Money(rearm.PullbackPrice));
        command.Parameters.AddWithValue("$pullbacks", rearm.PullbackCount);
        command.Parameters.AddWithValue("$rearms", rearm.RearmCount);
        command.Parameters.AddWithValue("$reason", rearm.Reason);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TryEndArmedOrderPullbackAsync(
        string armedId, string reason, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET pullback_price = NULL,
                   pullback_requested_utc = NULL,
                   state_reason = $reason
             WHERE armed_id = $id AND state = 'fired' AND pullback_price IS NOT NULL
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$reason", reason);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TryWithdrawArmedOrderPullbackRequestAsync(
        string armedId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET pullback_requested_utc = NULL
             WHERE armed_id = $id AND state = 'fired' AND pullback_requested_utc IS NOT NULL
            """;
        command.Parameters.AddWithValue("$id", armedId);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TrySetArmedOrderQuantityAsync(
        string armedId, int quantity, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE armed_orders
               SET quantity = MAX(quantity, $quantity)
             WHERE armed_id = $id AND state = 'armed'
            """;
        command.Parameters.AddWithValue("$id", armedId);
        command.Parameters.AddWithValue("$quantity", quantity);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private static ArmedOrder ReadArmedOrder(Microsoft.Data.Sqlite.SqliteDataReader reader) => new()
    {
        ArmedId          = reader.GetString(0),
        Symbol           = reader.GetString(1),
        TriggerKind      = Enum.TryParse<ArmedTriggerKind>(reader.GetString(2), out var k)
                               ? k : ArmedTriggerKind.PriceBelow,
        TriggerPrice     = ParseDecimal(reader, 3),
        TriggerAlertKind = reader.IsDBNull(4)
                               ? null
                               : Enum.TryParse<AlertKind>(reader.GetString(4), out var a) ? a : null,
        Action           = reader.GetString(5),
        Quantity         = reader.GetInt32(6),
        OrderType        = reader.GetString(7),
        Price            = ParseDecimal(reader, 8),
        LimitPrice       = ParseDecimal(reader, 9),
        State            = reader.GetString(10),
        ArmedUtc         = ParseUtc(reader.GetString(11)),
        ExpiresUtc       = reader.IsDBNull(12) ? null : ParseUtc(reader.GetString(12)),
        FiredUtc         = reader.IsDBNull(13) ? null : ParseUtc(reader.GetString(13)),
        ExecutionId      = reader.IsDBNull(14) ? null : reader.GetString(14),
        StateReason      = reader.IsDBNull(15) ? null : reader.GetString(15),
        Note             = reader.IsDBNull(16) ? null : reader.GetString(16),
        SourceAlertId    = reader.IsDBNull(17) ? null : reader.GetString(17),
        ProtectiveStopId = reader.IsDBNull(18) ? null : reader.GetString(18),
        TriggerPercent   = ParseDecimal(reader, 19),
        ReferencePrice   = ParseDecimal(reader, 20),
        Trailing         = !reader.IsDBNull(21) && reader.GetInt64(21) != 0,
        PersistentUntilFilled = !reader.IsDBNull(22) && reader.GetInt64(22) != 0,
        OperatorOriginated    = !reader.IsDBNull(23) && reader.GetInt64(23) != 0,
        ActiveFromUtc         = reader.IsDBNull(24) ? null : ParseUtc(reader.GetString(24)),
        TriggerWindowMinutes  = reader.IsDBNull(25) ? null : reader.GetInt32(25),
        PullbackPrice         = ParseDecimal(reader, 26),
        PullbackCount         = reader.IsDBNull(27) ? 0 : reader.GetInt32(27),
        RearmCount            = reader.IsDBNull(28) ? 0 : reader.GetInt32(28),
        PullbackRequestedUtc  = reader.IsDBNull(29) ? null : ParseUtc(reader.GetString(29)),
        PriceBound            = ParseDecimal(reader, 30),
        SkippedReference      = ParseDecimal(reader, 31),
        ConditionSpec         = reader.FieldCount > 32 && !reader.IsDBNull(32) ? reader.GetString(32) : null,
        ConditionSummary      = reader.FieldCount > 33 && !reader.IsDBNull(33) ? reader.GetString(33) : null,
        ArmedBy               = reader.FieldCount > 34 && !reader.IsDBNull(34) ? reader.GetString(34) : null
    };

    // ── Protective stops ──────────────────────────────────────────────────────

    public async Task<string> SaveProtectiveStopAsync(
        ProtectiveStop stop, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        // A write transaction from the first statement (Microsoft.Data.Sqlite's default is not deferred), so the
        // guard below reads the predecessor under the same lock the insert takes: two writers racing to replace one
        // stop are serialised here and the second one sees the first's successor.
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        if (stop.SupersedesStopId is { Length: > 0 } predecessorId)
            await GuardSupersedeAsync(connection, transaction, stop, predecessorId, ct);

        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO protective_stops
                (stop_id, symbol, parent_armed_id, parent_execution_id, parent_persistent_id,
                 stop_trigger, stop_limit, desired_qty, recurring,
                 state, baseline_qty, placed_qty, backstop_armed_id, created_utc, state_reason, note,
                 supersedes_stop_id, operator_originated, take_profit_price, take_profit_armed_id,
                 sell_at_market_if_missed, trail_atr_multiple, lowering_authorized_by)
            VALUES ($id, $symbol, $parent, $parentExec, $parentIntent,
                    $trigger, $limit, $desired, $recurring,
                    $state, $baseline, $placed, $backstop, $created, $reason, $note, $supersedes,
                    $operator, $targetPrice, $targetArmed, $marketIfMissed, $trailAtr, $loweredBy)
            """;
        command.Parameters.AddWithValue("$loweredBy", (object?)stop.LoweringAuthorizedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", stop.StopId);
        command.Parameters.AddWithValue("$symbol", stop.Symbol);
        command.Parameters.AddWithValue("$parent", stop.ParentArmedId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(
            "$parentExec", stop.ParentExecutionId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(
            "$parentIntent", stop.ParentPersistentIntentId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$trigger", Money(stop.StopTrigger));
        command.Parameters.AddWithValue("$limit", Money(stop.StopLimit));
        command.Parameters.AddWithValue("$desired", stop.DesiredQuantity);
        command.Parameters.AddWithValue("$recurring", stop.Recurring ? 1 : 0);
        command.Parameters.AddWithValue("$state", stop.State);
        command.Parameters.AddWithValue("$baseline",
            stop.BaselineQuantity is { } baseline ? baseline : (object)DBNull.Value);
        command.Parameters.AddWithValue("$placed", stop.PlacedQuantity);
        command.Parameters.AddWithValue("$backstop", stop.LocalBackstopArmedId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$created", stop.CreatedUtc.ToString("O"));
        command.Parameters.AddWithValue("$reason", stop.StateReason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$note", stop.Note ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$supersedes", stop.SupersedesStopId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$operator", stop.OperatorOriginated ? 1 : 0);
        command.Parameters.AddWithValue("$targetPrice", Money(stop.TakeProfitPrice));
        command.Parameters.AddWithValue(
            "$targetArmed", stop.TakeProfitArmedId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$marketIfMissed", stop.SellAtMarketIfMissed ? 1 : 0);
        command.Parameters.AddWithValue("$trailAtr", stop.TrailAtrMultiple is { } trail
            ? trail.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);

        if (stop.LoweringAuthorizedBy is { Length: > 0 } by && stop.SupersedesStopId is not null)
            _logger.LogWarning(
                "[ProtectiveStops] {StopId} ({Symbol}) saved at {Trigger}, replacing {Predecessor}; a lower trigger, if "
                + "it is one, was authorised by {By}.", stop.StopId, stop.Symbol, stop.StopTrigger, stop.SupersedesStopId, by);
        return stop.StopId;
    }

    /// <summary>
    /// The two rules every replacement stop must keep, checked inside the save's transaction: it may not sit below
    /// its open predecessor unless someone authorised that (<see cref="ProtectiveStop.LoweringAuthorizedBy"/>), and a
    /// stop may have only one open successor at a time. A closed or missing predecessor imposes neither — there is
    /// nothing left for the new stop to be lower than, or to race.
    /// </summary>
    private static async Task GuardSupersedeAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProtectiveStop successor, string predecessorId,
        CancellationToken ct)
    {
        var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT stop_trigger, state FROM protective_stops WHERE stop_id = $id";
        read.Parameters.AddWithValue("$id", predecessorId);
        decimal? predecessorTrigger = null;
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct) && reader.GetString(1) != "closed"
                && decimal.TryParse(reader.GetString(0), NumberStyles.Number, CultureInfo.InvariantCulture, out var t))
                predecessorTrigger = t;
        }
        if (predecessorTrigger is not { } floor) return;

        if (successor.StopTrigger < floor && string.IsNullOrWhiteSpace(successor.LoweringAuthorizedBy))
            throw new ProtectiveStopLoweringRefusedException(
                $"A replacement {successor.Symbol} stop at {successor.StopTrigger} would sit BELOW the {floor} stop it "
                + "replaces, and nobody authorised lowering it. Stops only move up automatically; the existing stop "
                + "stays in place.");

        var rival = connection.CreateCommand();
        rival.Transaction = transaction;
        rival.CommandText = """
            SELECT stop_id, stop_trigger FROM protective_stops
             WHERE supersedes_stop_id = $id AND state <> 'closed' AND stop_id <> $self
             LIMIT 1
            """;
        rival.Parameters.AddWithValue("$id", predecessorId);
        rival.Parameters.AddWithValue("$self", successor.StopId);
        await using var rivals = await rival.ExecuteReaderAsync(ct);
        if (await rivals.ReadAsync(ct))
            throw new ProtectiveStopSupersedeConflictException(
                $"The {successor.Symbol} stop {predecessorId} is already being replaced, by stop {rivals.GetString(0)} at "
                + $"{rivals.GetString(1)}. Only one replacement may be open at a time; that one stands.");
    }

    /// <summary>
    /// Executed quantity for one of OUR executions, on one symbol, summed from the recorded fills.
    ///
    /// <para>
    /// Joined through <c>broker_orders.execution_id</c> rather than matched on a broker order number,
    /// because a broker order number is not an identity - see
    /// <see cref="ProtectiveStop.ParentExecutionId"/> for what summing by number gets wrong in each
    /// direction. The symbol filter is belt and braces: an execution can in principle carry a group of
    /// orders, and a stop protects one symbol.
    /// </para>
    /// </summary>
    public async Task<int> GetFilledQuantityForExecutionAsync(
        string executionId, string symbol, CancellationToken ct = default)
    {
        var execution = executionId?.Trim() ?? "";
        if (execution.Length == 0) return 0;

        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(f.quantity), 0)
              FROM fills f
              JOIN broker_orders o ON o.broker_order_id = f.broker_order_id
             WHERE o.execution_id = $exec
               AND UPPER(json_extract(o.order_json, '$.Symbol')) = $symbol
            """;
        command.Parameters.AddWithValue("$exec", execution);
        command.Parameters.AddWithValue("$symbol", (symbol ?? "").Trim().ToUpperInvariant());
        var total = await command.ExecuteScalarAsync(ct);
        return total is null or DBNull ? 0 : (int)Convert.ToInt64(total);
    }

    public async Task<IReadOnlyList<ProtectiveStop>> GetProtectiveStopsAsync(
        bool openOnly = true, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT stop_id, symbol, parent_armed_id, stop_trigger, stop_limit, desired_qty, recurring,
                   state, baseline_qty, placed_qty, last_placed_date, last_order_no, backstop_armed_id,
                   created_utc, fill_confirmed_utc, closed_utc, state_reason, note, supersedes_stop_id,
                   operator_originated, parent_execution_id, parent_persistent_id,
                   take_profit_price, take_profit_armed_id, sell_at_market_if_missed, trail_atr_multiple,
                   lowering_authorized_by
            FROM protective_stops
            {(openOnly ? "WHERE state <> 'closed'" : "")}
            ORDER BY created_utc DESC
            """;

        var stops = new List<ProtectiveStop>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) stops.Add(ReadProtectiveStop(reader));
        return stops;
    }

    public async Task<bool> SetProtectiveStopMarketIfMissedAsync(string stopId, bool enabled, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        var stop = connection.CreateCommand();
        stop.Transaction = transaction;
        stop.CommandText = """
            UPDATE protective_stops SET sell_at_market_if_missed = $on
             WHERE stop_id = $id AND state = 'active'
            RETURNING backstop_armed_id, stop_trigger, stop_limit
            """;
        stop.Parameters.AddWithValue("$id", stopId);
        stop.Parameters.AddWithValue("$on", enabled ? 1 : 0);
        string? backstop = null, trigger = null, limit = null;
        var found = false;
        await using (var reader = await stop.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                found = true;
                backstop = reader.IsDBNull(0) ? null : reader.GetString(0);
                trigger = reader.IsDBNull(1) ? null : reader.GetString(1);
                limit = reader.IsDBNull(2) ? null : reader.GetString(2);
            }
        }
        if (!found)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        // The backstop is this stop expressed locally (ArmBackstopAsync): a market sale when set, a stop-limit otherwise.
        // Only while it is still armed: one already firing goes out as it was, and the next one is armed from the row.
        if (backstop is not null)
        {
            var armed = connection.CreateCommand();
            armed.Transaction = transaction;
            armed.CommandText = """
                UPDATE armed_orders SET order_type = $type, price = $price, limit_price = $limit
                 WHERE armed_id = $id AND state = 'armed'
                """;
            armed.Parameters.AddWithValue("$id", backstop);
            armed.Parameters.AddWithValue("$type", enabled ? "MARKET" : "STOPLOSS");
            armed.Parameters.AddWithValue("$price", enabled ? DBNull.Value : (object?)trigger ?? DBNull.Value);
            armed.Parameters.AddWithValue("$limit", enabled ? DBNull.Value : (object?)limit ?? DBNull.Value);
            await armed.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> TrySetProtectiveStopStateAsync(
        string stopId,
        string expectedState,
        string newState,
        string? reason = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // Compare-and-set for the same reason the armed orders use one: two passes overlapping must
        // not both conclude they are the one promoting this stop.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE protective_stops
               SET state = $new,
                   state_reason = COALESCE($reason, state_reason),
                   closed_utc = CASE WHEN $new = 'closed' THEN $now ELSE closed_utc END
             WHERE stop_id = $id AND state = $expected
            """;
        command.Parameters.AddWithValue("$id", stopId);
        command.Parameters.AddWithValue("$expected", expectedState);
        command.Parameters.AddWithValue("$new", newState);
        command.Parameters.AddWithValue("$reason", reason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Promotes a stop on confirmed shares. The quantity is RAISED, never lowered: a later pass
    /// seeing a smaller delta must not shrink protection that a bigger fill already established.
    /// </summary>
    public async Task<bool> RecordProtectiveStopFillAsync(
        string stopId, int confirmedQuantity, string reason, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE protective_stops
               SET state = 'active',
                   desired_qty = MAX(desired_qty, $qty),
                   state_reason = $reason,
                   fill_confirmed_utc = COALESCE(fill_confirmed_utc, $now)
             WHERE stop_id = $id AND state IN ('pending_fill', 'active')
            """;
        command.Parameters.AddWithValue("$id", stopId);
        command.Parameters.AddWithValue("$qty", confirmedQuantity);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Records a native placement. Coverage ACCUMULATES within a session and resets when the session
    /// rolls, mirroring the venue: yesterday's resting order was cleared at the close and protects
    /// nothing today, so carrying its quantity forward would report protection that does not exist.
    /// </summary>
    public async Task<bool> ClearProtectiveStopPlacementAsync(
        string stopId,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        // The order number goes too: keeping it would leave later passes trying to cancel an order
        // that is already gone, and FindOwnResting matching a row that no longer exists.
        command.CommandText = """
            UPDATE protective_stops
               SET placed_qty = 0,
                   last_placed_date = NULL,
                   last_order_no = NULL
             WHERE stop_id = $id AND state = 'active'
            """;
        command.Parameters.AddWithValue("$id", stopId);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> RecordProtectiveStopPlacementAsync(
        string stopId,
        DateOnly sessionDate,
        int placedQuantity,
        string? orderNo,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        var date = sessionDate.ToString("yyyy-MM-dd");
        command.CommandText = """
            UPDATE protective_stops
               SET placed_qty = CASE WHEN last_placed_date = $date
                                     THEN placed_qty + $qty
                                     ELSE $qty END,
                   last_placed_date = $date,
                   last_order_no = COALESCE($orderNo, last_order_no)
             WHERE stop_id = $id AND state = 'active'
            """;
        command.Parameters.AddWithValue("$id", stopId);
        command.Parameters.AddWithValue("$date", date);
        command.Parameters.AddWithValue("$qty", placedQuantity);
        command.Parameters.AddWithValue("$orderNo", orderNo ?? (object)DBNull.Value);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Refreshes the pre-entry holding a fill will later be measured against. Only meaningful while
    /// the entry has not gone in yet, which is why it is confined to <c>pending_fill</c>: overwriting
    /// it afterwards would erase the very number that proves a fill happened.
    /// </summary>
    public async Task<bool> RecordProtectiveStopBaselineAsync(
        string stopId, int baselineQuantity, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE protective_stops
               SET baseline_qty = $qty
             WHERE stop_id = $id AND state = 'pending_fill'
            """;
        command.Parameters.AddWithValue("$id", stopId);
        command.Parameters.AddWithValue("$qty", baselineQuantity);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> SetProtectiveStopBackstopAsync(
        string stopId, string? backstopArmedId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE protective_stops SET backstop_armed_id = $backstop WHERE stop_id = $id";
        command.Parameters.AddWithValue("$id", stopId);
        command.Parameters.AddWithValue("$backstop", backstopArmedId ?? (object)DBNull.Value);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> SetProtectiveStopTakeProfitAsync(
        string stopId, string takeProfitArmedId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE protective_stops
               SET take_profit_armed_id = $target
             WHERE stop_id = $id
               AND state IN ('pending_fill', 'active')
               AND take_profit_armed_id IS NULL
            """;
        command.Parameters.AddWithValue("$id", stopId);
        command.Parameters.AddWithValue("$target", takeProfitArmedId);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private static ProtectiveStop ReadProtectiveStop(Microsoft.Data.Sqlite.SqliteDataReader reader) => new()
    {
        StopId               = reader.GetString(0),
        Symbol               = reader.GetString(1),
        ParentArmedId        = reader.IsDBNull(2) ? null : reader.GetString(2),
        StopTrigger          = ParseDecimal(reader, 3) ?? 0m,
        StopLimit            = ParseDecimal(reader, 4) ?? 0m,
        DesiredQuantity      = reader.GetInt32(5),
        Recurring            = reader.GetInt32(6) != 0,
        State                = reader.GetString(7),
        BaselineQuantity     = reader.IsDBNull(8) ? null : reader.GetInt32(8),
        PlacedQuantity       = reader.GetInt32(9),
        LastPlacedSessionDate = reader.IsDBNull(10)
                                   ? null
                                   : DateOnly.ParseExact(reader.GetString(10), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        LastOrderNo          = reader.IsDBNull(11) ? null : reader.GetString(11),
        LocalBackstopArmedId = reader.IsDBNull(12) ? null : reader.GetString(12),
        CreatedUtc           = ParseUtc(reader.GetString(13)),
        FillConfirmedUtc     = reader.IsDBNull(14) ? null : ParseUtc(reader.GetString(14)),
        ClosedUtc            = reader.IsDBNull(15) ? null : ParseUtc(reader.GetString(15)),
        StateReason          = reader.IsDBNull(16) ? null : reader.GetString(16),
        Note                 = reader.IsDBNull(17) ? null : reader.GetString(17),
        SupersedesStopId     = reader.IsDBNull(18) ? null : reader.GetString(18),
        OperatorOriginated   = !reader.IsDBNull(19) && reader.GetInt64(19) != 0,
        ParentExecutionId    = reader.IsDBNull(20) ? null : reader.GetString(20),
        ParentPersistentIntentId = reader.IsDBNull(21) ? null : reader.GetString(21),
        TakeProfitPrice      = ParseDecimal(reader, 22),
        TakeProfitArmedId    = reader.IsDBNull(23) ? null : reader.GetString(23),
        SellAtMarketIfMissed = !reader.IsDBNull(24) && reader.GetInt64(24) != 0,
        TrailAtrMultiple     = reader.FieldCount > 25 ? ParseDecimal(reader, 25) : null,
        LoweringAuthorizedBy = reader.FieldCount > 26 && !reader.IsDBNull(26) ? reader.GetString(26) : null
    };

    private static object Money(decimal? value) => value is null
        ? DBNull.Value
        : Math.Round(value.Value, 2, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);

    private static decimal? ParseDecimal(Microsoft.Data.Sqlite.SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : decimal.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture);

    /// <summary>
    /// When each holding condition started. A corrupt or unreadable value costs at most one delayed
    /// alert — the clock restarts — and never an early one, which is the safe direction.
    /// </summary>
    private static IReadOnlyDictionary<AlertKind, DateTime> ParseHeldSince(string json)
    {
        var held = new Dictionary<AlertKind, DateTime>();
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (raw is null) return held;
            foreach (var (key, value) in raw)
            {
                if (Enum.TryParse<AlertKind>(key, out var kind)
                    && DateTime.TryParse(value, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var since))
                    held[kind] = since;
            }
        }
        catch (JsonException)
        {
        }
        return held;
    }

    private static IReadOnlyDictionary<AlertKind, int> ParseStreaks(string json)
    {
        var streaks = new Dictionary<AlertKind, int>();
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
            if (raw is null) return streaks;
            foreach (var (key, value) in raw)
            {
                if (Enum.TryParse<AlertKind>(key, out var kind)) streaks[kind] = value;
            }
        }
        catch (JsonException)
        {
            // Corrupt state costs at most one delayed alert; losing the monitor to it would be worse.
        }
        return streaks;
    }

    private static async Task InsertWatchlistSymbolsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> symbols,
        string source,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow.ToString("O");
        var order = 0;
        foreach (var symbol in symbols)
        {
            var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            // Seeded (first run) and reset stocks start MANUAL-ONLY, like an added stock or a preset (owner,
            // 2026-11-24): a new user has no automation on any stock until they switch it on per stock.
            // Explicit rather than the column's DEFAULT 1, which exists for rows migrated from before the column.
            insert.CommandText = """
                INSERT OR IGNORE INTO watchlist
                    (symbol, added_utc, source, sort_order, alerts_enabled, auto_trade_enabled)
                VALUES ($symbol, $now, $source, $order, 1, 0)
                """;
            insert.Parameters.AddWithValue("$symbol", symbol);
            insert.Parameters.AddWithValue("$now", now);
            insert.Parameters.AddWithValue("$source", source);
            insert.Parameters.AddWithValue("$order", order++);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// Adds a column when it is absent, using the table's own metadata rather than catching an error —
    /// so a genuine failure (locked database, bad type) still surfaces instead of being swallowed as
    /// "already migrated".
    /// </summary>
    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection, string table, string column, string definition, CancellationToken ct)
    {
        var probe = connection.CreateCommand();
        probe.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = $name";
        probe.Parameters.AddWithValue("$name", column);
        if (await probe.ExecuteScalarAsync(ct) is not null) return;

        var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        await alter.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Reconstructs per-symbol coverage for a database written before coverage was symbol-aware.
    ///
    /// <para>
    /// The old schema recorded only that a date had been fetched, not which symbols it was filtered to.
    /// Read literally after the upgrade, every date would look unrequested for every symbol and the
    /// first pass would ask the portal for two years of history the archive already holds. The bars
    /// themselves carry the missing fact: a symbol with a bar on a date was plainly requested for it.
    /// A date recorded with no bars at all was a market-wide non-trading day, so it stays covered for
    /// everyone via <c>market_closed</c> rather than needing a row per symbol.
    /// </para>
    ///
    /// <para>
    /// Runs once — the pair table being non-empty means an earlier start already did this. The one
    /// inaccuracy is a trading date on which an established symbol genuinely did not trade: it has no
    /// bar to derive from, so it reads as unrequested and gets refetched once, after which the real
    /// coverage row is written. That self-heals in a single request and cannot lose data.
    /// </para>
    /// </summary>
    /// <summary>
    /// Rebuilds <c>persistent_order_placements</c> so its uniqueness includes <c>attempt</c>.
    ///
    /// <para>
    /// <b>The bug this fixes, observed live 2026-09-01.</b> The table was created with
    /// <c>UNIQUE(intent_id, session_date)</c> — one placement per session, which was true before
    /// same-day retries existed. <c>PersistentOrderWorker.TryAutoRetryFailedTodayAsync</c> now claims a
    /// fresh attempt and records its own placement row, so the second attempt of a day hit
    /// <c>SQLite error 19</c>, the exception aborted the intent's whole lifecycle pass, and it repeated
    /// on every pass thereafter because the condition never cleared. A TISL intent on a manual-only
    /// symbol produced an ERR with a stack trace every cycle and was never maintained again.
    /// </para>
    ///
    /// <para>
    /// Widening rather than making the retry overwrite: <c>attempt</c> exists precisely so each try is
    /// separately auditable, and "what did we send, when, and what came back" is the question this table
    /// answers. Collapsing retries onto one row would answer it worse.
    /// </para>
    ///
    /// <para>
    /// A table constraint cannot be altered in SQLite, so this is the rebuild-and-rename dance. It is
    /// guarded on the stored DDL, so it runs once and is a no-op afterwards, and every existing row
    /// transfers unchanged — rows unique on the narrow key are unique on the wider one by construction,
    /// so the copy cannot fail on the new constraint.
    /// </para>
    /// </summary>
    private static async Task WidenPlacementUniquenessAsync(
        SqliteConnection connection, CancellationToken ct)
    {
        var check = connection.CreateCommand();
        check.CommandText =
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'persistent_order_placements'";
        if (await check.ExecuteScalarAsync(ct) is not string ddl
            || !ddl.Contains("UNIQUE(intent_id, session_date)", StringComparison.Ordinal))
            return;

        // Must be outside a transaction, and restored afterwards: the rebuild drops a table another
        // table's FK points into, and an enforced constraint would refuse it.
        var off = connection.CreateCommand();
        off.CommandText = "PRAGMA foreign_keys=off";
        await off.ExecuteNonQueryAsync(ct);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var rebuild = connection.CreateCommand();
            rebuild.Transaction = (SqliteTransaction)transaction;
            rebuild.CommandText = """
                CREATE TABLE persistent_order_placements_rebuilt (
                    placement_id       TEXT PRIMARY KEY,
                    intent_id          TEXT NOT NULL,
                    session_date       TEXT NOT NULL,
                    attempt            INTEGER NOT NULL,
                    quantity           INTEGER NOT NULL,
                    broker_order_no    TEXT NULL,
                    execution_id       TEXT NULL,
                    state              TEXT NOT NULL,
                    requested_price    TEXT NULL,
                    submitted_price    TEXT NULL,
                    message            TEXT NULL,
                    created_utc        TEXT NOT NULL,
                    UNIQUE(intent_id, session_date, attempt),
                    FOREIGN KEY (intent_id) REFERENCES persistent_order_intents(intent_id)
                );
                INSERT INTO persistent_order_placements_rebuilt
                    (placement_id, intent_id, session_date, attempt, quantity, broker_order_no,
                     execution_id, state, requested_price, submitted_price, message, created_utc)
                SELECT placement_id, intent_id, session_date, attempt, quantity, broker_order_no,
                       execution_id, state, requested_price, submitted_price, message, created_utc
                  FROM persistent_order_placements;
                DROP TABLE persistent_order_placements;
                ALTER TABLE persistent_order_placements_rebuilt
                    RENAME TO persistent_order_placements;
                CREATE INDEX IF NOT EXISTS ix_persistent_placements_intent
                    ON persistent_order_placements(intent_id, session_date);
                CREATE INDEX IF NOT EXISTS ix_persistent_placements_broker
                    ON persistent_order_placements(broker_order_no);
                """;
            await rebuild.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        finally
        {
            var on = connection.CreateCommand();
            on.CommandText = "PRAGMA foreign_keys=ON";
            await on.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task SeedPerSymbolCoverageAsync(SqliteConnection connection, CancellationToken ct)
    {
        var probe = connection.CreateCommand();
        probe.CommandText = """
            SELECT (SELECT COUNT(*) FROM daily_bar_coverage_symbols),
                   (SELECT COUNT(*) FROM daily_bar_coverage)
            """;
        await using (var reader = await probe.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            // Already migrated, or a fresh database with nothing to reconstruct.
            if (reader.GetInt64(0) > 0 || reader.GetInt64(1) == 0) return;
        }

        await using var transaction = await connection.BeginTransactionAsync(ct);

        var closed = connection.CreateCommand();
        closed.Transaction = (SqliteTransaction)transaction;
        closed.CommandText = "UPDATE daily_bar_coverage SET market_closed = 1 WHERE symbol_count = 0";
        var closedDays = await closed.ExecuteNonQueryAsync(ct);

        var pairs = connection.CreateCommand();
        pairs.Transaction = (SqliteTransaction)transaction;
        // Joined to coverage so a bar written for a date that was never registered as fetched does not
        // invent coverage for it.
        pairs.CommandText = """
            INSERT OR IGNORE INTO daily_bar_coverage_symbols (session_date, symbol)
            SELECT b.session_date, b.symbol
            FROM daily_bars b
            JOIN daily_bar_coverage c ON c.session_date = b.session_date
            WHERE c.market_closed = 0
            """;
        var seeded = await pairs.ExecuteNonQueryAsync(ct);

        await transaction.CommitAsync(ct);
        _logger.LogInformation(
            "[TradingLedger] Migrated daily coverage to per-symbol: {Pairs} (date, symbol) pairs "
            + "derived from archived bars, {Closed} non-trading day(s) marked covered for all symbols.",
            seeded, closedDays);
    }

    // ── Proposal lifecycle ────────────────────────────────────────────────────

    public async Task<TradeProposalRecord?> GetProposalAsync(
        string proposalId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT proposal_id, status, proposal_json, policy_version, created_utc, updated_utc,
                   execution_id, state_reason
            FROM trade_proposals WHERE proposal_id = $id
            """;
        command.Parameters.AddWithValue("$id", proposalId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProposal(reader) : null;
    }

    public async Task<bool> TrySetProposalStateAsync(
        string proposalId,
        string expectedStatus,
        string newStatus,
        string? reason = null,
        string? executionId = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        // Compare-and-set on the CURRENT status. This is what makes a double-click safe: the second
        // request finds the row already moved on and returns false rather than executing the same
        // proposal twice. Same discipline as the execution idempotency claim.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE trade_proposals
               SET status = $new,
                   state_reason = COALESCE($reason, state_reason),
                   execution_id = COALESCE($execution, execution_id),
                   updated_utc = $now,
                   terminal_utc = CASE WHEN $new IN ('executed','rejected','expired')
                                       THEN $now ELSE terminal_utc END
             WHERE proposal_id = $id AND status = $expected
            """;
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$expected", expectedStatus);
        command.Parameters.AddWithValue("$new", newStatus);
        command.Parameters.AddWithValue("$reason", reason ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$execution", executionId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));

        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<TradeProposalRecord>> GetOpenProposalsAsync(
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT proposal_id, status, proposal_json, policy_version, created_utc, updated_utc,
                   execution_id, state_reason
            FROM trade_proposals
            WHERE status NOT IN ('executed','rejected','expired')
            ORDER BY created_utc DESC
            """;

        var proposals = new List<TradeProposalRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) proposals.Add(ReadProposal(reader));
        return proposals;
    }

    public async Task<int> PruneProposalsAsync(DateTime before, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        // Only TERMINAL rows are pruned; an open proposal is never silently discarded by retention.
        command.CommandText = """
            DELETE FROM trade_proposals
            WHERE status IN ('executed','rejected','expired')
              AND COALESCE(terminal_utc, updated_utc) < $before
            """;
        command.Parameters.AddWithValue("$before", before.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Deletes completed executions older than <paramref name="before"/>, with their order events
    /// and broker orders.
    ///
    /// <para>
    /// <b>Only TERMINAL executions are pruned.</b> A row still in <c>submitting</c> or, especially,
    /// <c>unknown</c> is kept regardless of age: <c>unknown</c> means the broker's answer was never
    /// established, and that is precisely the row a human needs to reconcile by hand. Ageing it out
    /// would delete the evidence of the one case the ledger exists for.
    /// </para>
    ///
    /// <para>
    /// <b>Order matters.</b> <c>PRAGMA foreign_keys=ON</c> is set, and both <c>trading_order_events</c>
    /// and <c>broker_orders</c> reference <c>trading_executions</c>, so children go first or the
    /// parent delete fails. <c>fills</c> in turn references <c>broker_orders</c>. All of it runs in
    /// one transaction, so a partial sweep cannot leave the ledger half-cut.
    /// </para>
    ///
    /// <para>
    /// <b>Idempotency keys go with the rows.</b> <c>TryBeginExecutionAsync</c> looks a key up with no
    /// time bound, so a replay of a request older than the retention window mints a new execution
    /// rather than returning the prior claim. Harmless at any sane retention — an order request is
    /// not replayed a fortnight later — but it is the reason not to set this to hours.
    /// </para>
    ///
    /// <para>
    /// <b>An OPEN CAMPAIGN OUTRANKS the retention window, and that is the owner's decision:
    /// functionality is not compromised to hold a retention cap.</b> A campaign's realised P&amp;L is
    /// computed at close from every fill back to its start, so pruning a fill while its campaign is
    /// still running would produce a plausible WRONG number — computed from the surviving leg alone,
    /// never an error — which is then kept in the 1095-day rollup. So the cutoff is pulled back to
    /// the oldest open campaign's start whenever that is earlier than the configured one. The
    /// consequence runs the safe way: retention takes longer to bite, never that data goes missing.
    /// </para>
    ///
    /// <para>
    /// Computed HERE rather than in the worker, because both tables live behind this one connection
    /// and a floor applied at the call site is one a future caller forgets.
    /// </para>
    /// </summary>
    public async Task<LedgerPruneResult> PruneExecutionsAsync(
        DateTime before, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var requested = before;
        before = await ApplyOpenCampaignFloorAsync(connection, before, ct);
        var heldBack = before < requested;

        await using var transaction = await connection.BeginTransactionAsync(ct);

        const string terminal = "state NOT IN ('submitting','unknown') AND updated_utc < $before AND (client_operation_expires_utc IS NULL OR client_operation_expires_utc <= $now)";

        // Children first: fills -> broker_orders -> trading_order_events -> trading_executions.
        var statements = new[]
        {
            $"""
            DELETE FROM fills WHERE broker_order_id IN (
                SELECT broker_order_id FROM broker_orders WHERE execution_id IN (
                    SELECT execution_id FROM trading_executions WHERE {terminal}))
            """,
            $"""
            DELETE FROM broker_orders WHERE execution_id IN (
                SELECT execution_id FROM trading_executions WHERE {terminal})
            """,
            $"""
            DELETE FROM trading_order_events WHERE execution_id IN (
                SELECT execution_id FROM trading_executions WHERE {terminal})
            """,
            $"DELETE FROM trading_executions WHERE {terminal}"
        };

        var removed = 0;
        var operationPruneAt = DateTime.UtcNow.ToString("O");
        foreach (var sql in statements)
        {
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$before", before.ToString("O"));
            command.Parameters.AddWithValue("$now", operationPruneAt);
            var affected = await command.ExecuteNonQueryAsync(ct);

            // Report the parent count as "executions pruned"; the children are consequences of it.
            if (ReferenceEquals(sql, statements[^1]))
                removed = affected;
        }

        await transaction.CommitAsync(ct);
        return new LedgerPruneResult(removed, before, heldBack);
    }

    /// <summary>
    /// Pulls a retention cutoff back to the earliest OPEN campaign's start, so no fill a running
    /// campaign will need at close is ever swept. Returns <paramref name="before"/> unchanged when
    /// nothing is open, or when every open campaign started after it.
    ///
    /// <para>
    /// Reconciliation snapshots deliberately do NOT get this floor: nothing reads a historical
    /// snapshot, so no campaign depends on one.
    /// </para>
    /// </summary>
    private static async Task<DateTime> ApplyOpenCampaignFloorAsync(
        SqliteConnection connection, DateTime before, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT MIN(started_utc) FROM automation_campaigns WHERE closed_utc IS NULL";

        var value = await command.ExecuteScalarAsync(ct);
        if (value is not string raw || !DateTime.TryParse(
                raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var oldestOpen))
            return before;

        return oldestOpen < before ? oldestOpen : before;
    }

    /// <summary>
    /// Deletes reconciliation snapshots older than <paramref name="before"/>.
    ///
    /// <para>
    /// The table nothing reads twice. A pass writes one row per interval — 60 seconds by default,
    /// so 1,440 a day whether or not a single order is placed — and only the most recent is ever
    /// consulted. It is the one table here that grows independently of trading activity, which is
    /// what makes it the one that actually needed a sweeper.
    /// </para>
    /// </summary>
    public async Task<int> PruneReconciliationRunsAsync(DateTime before, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM reconciliation_runs WHERE started_utc < $before";
        command.Parameters.AddWithValue("$before", before.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> PruneArmedOrdersAsync(DateTime before, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        // Terminal rows only. An 'armed' row is a live standing instruction and is never swept at any
        // age — deleting one would cancel an order the operator is relying on, silently, and an order
        // carrying an activation date can legitimately sit armed for months before it is due.
        //
        // Aged on armed_utc rather than on a terminal timestamp because this table has no column for
        // when a row went terminal. That errs toward keeping rows LONGER only in the case that matters
        // least (a long-lived order that fired near the end of its life), and it needs no migration.
        command.CommandText = """
            DELETE FROM armed_orders
            WHERE state IN ('fired', 'cancelled', 'expired', 'failed')
              AND armed_utc < $before
            """;
        command.Parameters.AddWithValue("$before", before.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static TradeProposalRecord ReadProposal(Microsoft.Data.Sqlite.SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        ParseJson(reader.GetString(2)),
        reader.GetString(3),
        ParseUtc(reader.GetString(4)),
        ParseUtc(reader.GetString(5)))
    {
        ExecutionId = reader.FieldCount > 6 && !reader.IsDBNull(6) ? reader.GetString(6) : null,
        StateReason = reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetString(7) : null
    };

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static string ResolveWorkspaceRoot(IConfiguration configuration)
    {
        var first = configuration.GetSection("Workspaces").Get<string[]>()
            ?.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w));
        return string.IsNullOrWhiteSpace(first) ? AppContext.BaseDirectory : Path.GetFullPath(first);
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static DateTime ParseUtc(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
