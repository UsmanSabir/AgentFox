using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingAgent.Research;

namespace TradingAgent.Persistence;

/// <summary>
/// NCCPL's FIPI/LIPI history (<see cref="IInvestorFlowStore"/>): <c>investor_flow_tables</c> holds each (date, table) as
/// served, gzipped, with its fingerprint; <c>investor_flow_days</c> holds the date's fetch time, whether it is settled, and
/// its verdict. A settled day is never replaced and a final verdict never overwritten, enforced here in the SQL so no caller
/// can get it wrong.
/// </summary>
public sealed partial class SqliteTradingRepository : IInvestorFlowStore
{
    private static string FlowDay(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly FlowParseDay(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string FlowUtc(DateTime t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime FlowParseUtc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    public async Task<IReadOnlyDictionary<DateOnly, StoredFlowDay>> GetInvestorFlowDaysAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);

        var tables = new Dictionary<DateOnly, List<StoredFlowTable>>();
        var tableCommand = connection.CreateCommand();
        tableCommand.CommandText = """
            SELECT session_date, endpoint, rows_gz, row_count, content_hash, net_by_type
              FROM investor_flow_tables WHERE session_date >= $from AND session_date <= $to
            """;
        tableCommand.Parameters.AddWithValue("$from", FlowDay(from));
        tableCommand.Parameters.AddWithValue("$to", FlowDay(to));
        await using (var reader = await tableCommand.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var date = FlowParseDay(reader.GetString(0));
                if (!tables.TryGetValue(date, out var list)) tables[date] = list = [];
                list.Add(new StoredFlowTable(
                    reader.GetString(1),
                    Gunzip((byte[])reader.GetValue(2)),
                    reader.GetInt32(3),
                    reader.GetString(4),
                    JsonSerializer.Deserialize<Dictionary<string, decimal>>(reader.GetString(5)) ?? []));
            }
        }

        var fills = new Dictionary<DateOnly, StoredFlowFill>();
        var fillCommand = connection.CreateCommand();
        fillCommand.CommandText = """
            SELECT session_date, source, fetched_utc, rows_gz
              FROM investor_flow_fills WHERE session_date >= $from AND session_date <= $to
            """;
        fillCommand.Parameters.AddWithValue("$from", FlowDay(from));
        fillCommand.Parameters.AddWithValue("$to", FlowDay(to));
        await using (var reader = await fillCommand.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var date = FlowParseDay(reader.GetString(0));
                fills[date] = new StoredFlowFill(date, reader.GetString(1), FlowParseUtc(reader.GetString(2)), Gunzip((byte[])reader.GetValue(3)));
            }
        }

        var days = new Dictionary<DateOnly, StoredFlowDay>();
        var dayCommand = connection.CreateCommand();
        dayCommand.CommandText = $"""
            SELECT session_date, fetched_utc, settled, psx_traded, {VerdictColumns}
              FROM investor_flow_days WHERE session_date >= $from AND session_date <= $to
            """;
        dayCommand.Parameters.AddWithValue("$from", FlowDay(from));
        dayCommand.Parameters.AddWithValue("$to", FlowDay(to));
        await using (var reader = await dayCommand.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var date = FlowParseDay(reader.GetString(0));
                days[date] = new StoredFlowDay(
                    date,
                    FlowParseUtc(reader.GetString(1)),
                    reader.GetInt64(2) == 1,
                    tables.GetValueOrDefault(date) ?? [],
                    ReadVerdict(reader, 4),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3) == 1,
                    fills.GetValueOrDefault(date));
            }
        }
        return days;
    }

    public async Task<IReadOnlyDictionary<DateOnly, InvestorFlowVerdict>> GetInvestorFlowVerdictsAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT session_date, {VerdictColumns}
              FROM investor_flow_days WHERE session_date >= $from AND session_date <= $to AND state IS NOT NULL
            """;
        command.Parameters.AddWithValue("$from", FlowDay(from));
        command.Parameters.AddWithValue("$to", FlowDay(to));
        var verdicts = new Dictionary<DateOnly, InvestorFlowVerdict>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (ReadVerdict(reader, 1) is { } v) verdicts[FlowParseDay(reader.GetString(0))] = v;
        return verdicts;
    }

    public async Task<bool> SaveInvestorFlowTablesAsync(DateOnly date, DateTime fetchedUtc, bool settled, IReadOnlyList<StoredFlowTable> tables, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        var day = connection.CreateCommand();
        day.Transaction = transaction;
        // The WHERE is the immutability rule: a settled row is left untouched, and its tables with it. psx_traded is kept, since
        // a past session's trading does not change with a fresh copy of the flows.
        day.CommandText = """
            INSERT INTO investor_flow_days (session_date, fetched_utc, settled, verdict_final)
            VALUES ($d, $at, $settled, 0)
            ON CONFLICT(session_date) DO UPDATE SET
                fetched_utc = excluded.fetched_utc, settled = excluded.settled,
                state = NULL, repeat_of = NULL, evidence = NULL, checks = NULL, judged_utc = NULL, verdict_final = 0
            WHERE investor_flow_days.settled = 0
            """;
        day.Parameters.AddWithValue("$d", FlowDay(date));
        day.Parameters.AddWithValue("$at", FlowUtc(fetchedUtc));
        day.Parameters.AddWithValue("$settled", settled ? 1 : 0);
        if (await day.ExecuteNonQueryAsync(ct) == 0)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = "DELETE FROM investor_flow_tables WHERE session_date = $d";
        clear.Parameters.AddWithValue("$d", FlowDay(date));
        await clear.ExecuteNonQueryAsync(ct);

        foreach (var t in tables)
        {
            var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO investor_flow_tables (session_date, endpoint, rows_gz, row_count, content_hash, net_by_type, fetched_utc)
                VALUES ($d, $e, $rows, $n, $hash, $net, $at)
                """;
            insert.Parameters.AddWithValue("$d", FlowDay(date));
            insert.Parameters.AddWithValue("$e", t.Endpoint);
            insert.Parameters.AddWithValue("$rows", Gzip(t.RowsJson));
            insert.Parameters.AddWithValue("$n", t.Rows);
            insert.Parameters.AddWithValue("$hash", t.ContentHash);
            insert.Parameters.AddWithValue("$net", JsonSerializer.Serialize(t.NetByType));
            insert.Parameters.AddWithValue("$at", FlowUtc(fetchedUtc));
            await insert.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task SaveInvestorFlowVerdictAsync(DateOnly date, InvestorFlowVerdict verdict, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        var day = connection.CreateCommand();
        day.Transaction = transaction;
        day.CommandText = """
            UPDATE investor_flow_days SET
                state = $state, repeat_of = $repeat, evidence = $evidence, checks = $checks,
                psx_traded = COALESCE($psx, psx_traded), judged_utc = $at, verdict_final = $final
             WHERE session_date = $d AND verdict_final = 0
            """;
        day.Parameters.AddWithValue("$d", FlowDay(date));
        day.Parameters.AddWithValue("$state", verdict.State.ToString().ToLowerInvariant());
        day.Parameters.AddWithValue("$repeat", verdict.RepeatOf is { } r ? FlowDay(r) : DBNull.Value);
        day.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(verdict.Evidence));
        day.Parameters.AddWithValue("$checks", JsonSerializer.Serialize(verdict.Checks));
        day.Parameters.AddWithValue("$psx", verdict.PsxTraded is { } p ? (p ? 1 : 0) : DBNull.Value);
        day.Parameters.AddWithValue("$at", FlowUtc(verdict.JudgedUtc));
        day.Parameters.AddWithValue("$final", verdict.Final ? 1 : 0);
        if (await day.ExecuteNonQueryAsync(ct) == 0)
        {
            await transaction.RollbackAsync(ct);
            return;
        }

        // Each table's part: a table a check fired on is the repeat, otherwise it has rows or it is empty.
        var table = connection.CreateCommand();
        table.Transaction = transaction;
        table.CommandText = """
            UPDATE investor_flow_tables SET verdict = CASE
                WHEN EXISTS (SELECT 1 FROM json_each($checks) WHERE value LIKE endpoint || ':%') THEN 'repeat'
                WHEN row_count > 0 THEN 'rows' ELSE 'empty' END
             WHERE session_date = $d
            """;
        table.Parameters.AddWithValue("$d", FlowDay(date));
        table.Parameters.AddWithValue("$checks", JsonSerializer.Serialize(verdict.Checks));
        await table.ExecuteNonQueryAsync(ct);

        await transaction.CommitAsync(ct);
    }

    public async Task SaveInvestorFlowFillAsync(StoredFlowFill fill, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        // Only beside a stored day, and never over an earlier fill: the first one kept is the one the day was served with.
        command.CommandText = """
            INSERT INTO investor_flow_fills (session_date, source, fetched_utc, rows_gz)
            SELECT $d, $source, $at, $rows WHERE EXISTS (SELECT 1 FROM investor_flow_days WHERE session_date = $d)
            ON CONFLICT(session_date) DO NOTHING
            """;
        command.Parameters.AddWithValue("$d", FlowDay(fill.Date));
        command.Parameters.AddWithValue("$source", fill.Source);
        command.Parameters.AddWithValue("$at", FlowUtc(fill.FetchedUtc));
        command.Parameters.AddWithValue("$rows", Gzip(fill.RawJson));
        await command.ExecuteNonQueryAsync(ct);
    }

    private const string VerdictColumns = "state, repeat_of, evidence, checks, psx_traded, judged_utc, verdict_final";

    /// <summary>The verdict in the seven <see cref="VerdictColumns"/> from <paramref name="at"/>; null when the day is not judged.</summary>
    private static InvestorFlowVerdict? ReadVerdict(SqliteDataReader reader, int at)
    {
        if (reader.IsDBNull(at)) return null;
        if (!Enum.TryParse<InvestorFlowDayState>(reader.GetString(at), ignoreCase: true, out var state)) return null;
        return new InvestorFlowVerdict(
            state,
            reader.IsDBNull(at + 1) ? null : FlowParseDay(reader.GetString(at + 1)),
            reader.IsDBNull(at + 2) ? [] : JsonSerializer.Deserialize<List<string>>(reader.GetString(at + 2)) ?? [],
            reader.IsDBNull(at + 3) ? [] : JsonSerializer.Deserialize<List<string>>(reader.GetString(at + 3)) ?? [],
            reader.IsDBNull(at + 4) ? null : reader.GetInt64(at + 4) == 1,
            reader.IsDBNull(at + 5) ? DateTime.MinValue : FlowParseUtc(reader.GetString(at + 5)),
            reader.GetInt64(at + 6) == 1);
    }

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    private static string Gunzip(byte[] bytes)
    {
        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(input, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
