using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TradingAgent.Config;

namespace TradingAgent.Observability;

/// <summary>One time the hosting operator read this account's data, and why.</summary>
public sealed record OperatorRead(DateTime Utc, string Operator, string From, string What, string Reason);

/// <summary>
/// The operator-access record (owner, 2026-11-28: "log operator reads of tenant data"). On a hosted agent the operator
/// reads an account only through the VM's <c>stockji-read.sh</c>, which writes a line to
/// <c>trading/operator-reads.jsonl</c> on this account's own volume BEFORE reading; this shows those lines to the user.
/// The file belongs to the hosting machine: the agent only reads it. Absent (a desktop agent) means no operator access.
/// </summary>
public static class OperatorReads
{
    public const string FileName = "operator-reads.jsonl";

    /// <summary>The file beside the trading database, resolved the way the repository resolves the database.</summary>
    public static string PathFor(IOptions<TradingAgentOptions> options, IConfiguration configuration)
    {
        var configured = options.Value.DatabasePath;
        var root = configuration.GetSection("Workspaces").Get<string[]>()?.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w));
        var db = Path.IsPathRooted(configured) ? configured
            : Path.Combine(string.IsNullOrWhiteSpace(root) ? AppContext.BaseDirectory : Path.GetFullPath(root), configured);
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(db))!, FileName);
    }

    /// <summary>The newest <paramref name="limit"/> records, newest first; unreadable lines are skipped, never guessed.</summary>
    public static IReadOnlyList<OperatorRead> Parse(IEnumerable<string> lines, int limit = 100)
    {
        var reads = new List<OperatorRead>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length > 2_000) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                string S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                if (!DateTime.TryParse(S("utc"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var utc))
                    continue;
                reads.Add(new OperatorRead(utc, S("operator"), S("from"), S("what"), S("reason")));
            }
            catch (JsonException) { }
        }
        return reads.OrderByDescending(r => r.Utc).Take(limit).ToList();
    }

    public static IReadOnlyList<OperatorRead> Read(string path, int limit = 100)
    {
        try { return File.Exists(path) ? Parse(File.ReadLines(path), limit) : []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
