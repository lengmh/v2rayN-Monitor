using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace V2rayNMonitor.Core;

public sealed partial class ScopeLedger
{
    // Optional derived state. Normal opening never creates it; raw minutes remain authoritative.
    internal sealed class HistoricalSummaries(string path, TimeProvider time, bool persisted) : IDisposable
    {
        private const long Day = TimeSpan.TicksPerDay, Offset = 8 * TimeSpan.TicksPerHour;
        private const string Rule = "daily-v1|Asia/Shanghai|UTC+08-after-1992|exact-display-state|nonzero-top50";
        private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        private readonly CancellationTokenSource stopping = new();
        private readonly object workGate = new();
        private Task worker = Task.CompletedTask;
        // One recent month, capped by the size of the serialized source.
        // A hit still requires a current revision and a newly verified digest.
        private sealed record Decoded(string Hash, Piece Value);
        private volatile Dictionary<long, Decoded>? recent;
        private BuildRequest? pending;
        private bool running, disposed;
        internal sealed class BuildRequest
        {
            internal readonly Dictionary<long, (long Revision, string Payload, string Hash)> Days = [];
        }
        private readonly record struct Rank(long Start, long Id, int Kind, long Row, int Part) : IComparable<Rank>
        {
            public int CompareTo(Rank other)
            {
                var c = other.Start.CompareTo(Start); if (c != 0) return c;
                c = Id.CompareTo(other.Id); if (c != 0) return c;
                c = Kind.CompareTo(other.Kind); if (c != 0) return c;
                c = Row.CompareTo(other.Row); return c != 0 ? c : Part.CompareTo(other.Part);
            }
        }
        private sealed record Detail(Rank Rank, ScopeTrafficRow Row);
        private sealed record ScopePart(long Id, string Name, string Up, string Down,
            TrafficDisplayStore.Summary.State Display, string? Merge, Rank First, Rank Last, long? Count = null);
        private sealed record NamedPart(string Name, string Up, string Down,
            TrafficDisplayStore.Summary.State Display, Rank First);
        private sealed record Piece(long Day, long At, string Up, string Down, long Count,
            TrafficDisplayStore.Summary.State Display, ScopePart[] Scopes, NamedPart[] Names, Detail[] Details);
        private readonly record struct Raw(StoredTraffic Traffic, long Row);
        private sealed record Chunk(List<Raw> Rows, Dictionary<long, StoredScope> Directory,
            List<TrafficDisplayStore.StoredPart> Metadata);
        private sealed record Entry(long Day, long Revision, long? StoredRevision, string? Rule, string? Payload, string? Hash);
        private sealed class Amount
        {
            public BigInteger Up, Down;
            public void Add(long up, long down) { Up += up; Down += down; }
            public void Add(string up, string down) { Up += BigInteger.Parse(up, CultureInfo.InvariantCulture); Down += BigInteger.Parse(down, CultureInfo.InvariantCulture); }
            public string U => Up.ToString(CultureInfo.InvariantCulture);
            public string D => Down.ToString(CultureInfo.InvariantCulture);
        }
        private sealed class ScopeSum(string name, Rank rank, string? merge)
        {
            public readonly Amount Total = new(), Recovered = new();
            public readonly TrafficDisplayStore.Summary Display = new();
            public string Name = name;
            public Rank First = rank, Last = rank;
            public string? Merge = merge;
            public long Count;
            public void Order(string value, Rank first, Rank last, string? key)
            {
                if (first.CompareTo(First) < 0) { First = first; Name = value; }
                if (last.CompareTo(Last) > 0) { Last = last; Merge = key; }
            }
        }
        private sealed class NamedSum(Rank first)
        {
            public Rank First = first;
            public readonly Amount Total = new();
            public readonly TrafficDisplayStore.Summary Display = new();
        }
        private sealed class BucketSum(long at)
        {
            public long At = at;
            public readonly Amount Total = new(), Recovered = new();
            public readonly TrafficDisplayStore.Summary Display = new();
        }
        private sealed class Aggregate(ScopeQuery query, Dictionary<long, long>? counts = null, bool minutesOnly = false)
        {
            public readonly Amount Total = new(), Recovered = new(), Partial = new(), Unbucketed = new();
            public readonly TrafficDisplayStore.Summary Display = new();
            public readonly Dictionary<long, ScopeSum> Scopes = [];
            public readonly Dictionary<string, NamedSum> Names = new(StringComparer.Ordinal);
            public readonly Dictionary<string, BucketSum> Series = new(StringComparer.Ordinal);
            public readonly List<Detail> Details = [];
            public long Count;
            public readonly HashSet<long> Matched = [];
            private long earliest = long.MaxValue;
            private string Label(long ticks) => Ledger.BucketLabel(new(ticks, TimeSpan.Zero), Zone, query.Bucket);
            public ScopeSum Scope(long id, string name, Rank first, Rank last, string? merge)
            {
                if (!Scopes.TryGetValue(id, out var sum)) Scopes.Add(id, sum = new(name, first, merge));
                sum.Order(name, first, last, merge); return sum;
            }
            public NamedSum Name(string name, Rank first)
            {
                if (!Names.TryGetValue(name, out var sum)) Names.Add(name, sum = new(first));
                if (first.CompareTo(sum.First) < 0) sum.First = first;
                return sum;
            }
            private BucketSum Bucket(long at)
            {
                var label = Label(at);
                if (!Series.TryGetValue(label, out var sum)) Series.Add(label, sum = new(at));
                sum.At = Math.Min(sum.At, at); return sum;
            }
            // A uniform captured name allows the per-scope breakdown to supply
            // both the scope and comparison totals. Mixed days use raw facts.
            public void AddSelected(Piece piece, HashSet<long>? ids)
            {
                foreach (var p in piece.Scopes)
                {
                    if (ids is not null && !ids.Contains(p.Id) || query.ScopeName is not null && query.ScopeName != p.Name) continue;
                    var count = p.Count!.Value;
                    Matched.Add(p.Id);
                    Total.Add(p.Up, p.Down); Display.Merge(p.Display); Count += count;
                    var sum = Scope(p.Id, p.Name, p.First, p.Last, p.Merge);
                    sum.Total.Add(p.Up, p.Down); sum.Display.Merge(p.Display);
                    var named = Name(p.Name, p.First);
                    named.Total.Add(p.Up, p.Down); named.Display.Merge(p.Display);
                    var bucket = Bucket(piece.At);
                    bucket.Total.Add(p.Up, p.Down); bucket.Display.Merge(p.Display);
                    counts![piece.Day] = counts.GetValueOrDefault(piece.Day) + count;
                }
            }
            public void Add(Piece piece)
            {
                Total.Add(piece.Up, piece.Down); Display.Merge(piece.Display); Count += piece.Count;
                foreach (var p in piece.Scopes)
                {
                    var sum = Scope(p.Id, p.Name, p.First, p.Last, p.Merge);
                    sum.Total.Add(p.Up, p.Down); sum.Display.Merge(p.Display);
                }
                foreach (var p in piece.Names)
                {
                    var sum = Name(p.Name, p.First); sum.Total.Add(p.Up, p.Down); sum.Display.Merge(p.Display);
                }
                if (piece.Scopes.Length != 0)
                {
                    var bucket = Bucket(piece.At); bucket.Total.Add(piece.Up, piece.Down); bucket.Display.Merge(piece.Display);
                }
                if (counts is null)
                {
                    Details.AddRange(piece.Details);
                    if (Details.Count > query.PageSize)
                    {
                        Details.Sort((a, b) => a.Rank.CompareTo(b.Rank));
                        Details.RemoveRange(query.PageSize, Details.Count - query.PageSize);
                    }
                }
                else counts[piece.Day] = counts.GetValueOrDefault(piece.Day) + piece.Count;
            }
            public void Add(Raw raw, ScopeProjection projection, TrafficDisplayStore.ValueSlice value, int part)
            {
                var r = raw.Traffic;
                var rank = new Rank(r.Start, r.ScopeId, r.Kind, raw.Row, part);
                var name = value.Display.OriginalName ?? projection.Name;
                if (query.ScopeName is not null)
                {
                    if (query.ScopeName != name) return;
                    Matched.Add(r.ScopeId);
                }
                var up = value.Upload; var down = value.Download;
                if (up != 0 || down != 0)
                {
                    Count++;
                    if (counts is not null)
                    {
                        // Partial recoveries sort by actual start, even before the query.
                        var day = DayStart(r.Start);
                        counts[day] = counts.GetValueOrDefault(day) + 1;
                    }
                    else if (Details.Count < 50 || rank.CompareTo(Details[^1].Rank) < 0)
                    {
                        // The index visits tied scopes in descending order. Keep
                        // just the first page in the public order, including ties.
                        var pos = Details.Count;
                        while (pos > 0 && rank.CompareTo(Details[pos - 1].Rank) < 0) pos--;
                        Details.Insert(pos, ToDetail(rank, r, projection, value));
                        if (Details.Count > 50) Details.RemoveAt(50);
                    }
                }
                var recovery = r.Kind == 1;
                if (recovery && (r.Start < query.Start.UtcTicks || r.End > query.End.UtcTicks)) { Partial.Add(up, down); return; }
                Total.Add(up, down); Display.Add(value.Display);
                var scope = Scope(r.ScopeId, name, rank, rank, value.Display.MergeKey);
                scope.Total.Add(up, down); scope.Display.Add(value.Display);
                if (up != 0 || down != 0) scope.Count++;
                var named = Name(name, rank); named.Total.Add(up, down); named.Display.Add(value.Display);
                if (minutesOnly) { earliest = Math.Min(earliest, r.Start); return; }
                if (recovery) { Recovered.Add(up, down); scope.Recovered.Add(up, down); }
                if (recovery && Label(r.Start) != Label(r.End - 1)) { Unbucketed.Add(up, down); return; }
                var bucket = Bucket(r.Start); bucket.Total.Add(up, down); bucket.Display.Add(value.Display);
                if (recovery) bucket.Recovered.Add(up, down);
            }
            public Piece Save(long day)
            {
                return new(day, earliest == long.MaxValue ? day : earliest, Total.U, Total.D, Count,
                    Display.Save(), Scopes.Select(x => new ScopePart(x.Key, x.Value.Name, x.Value.Total.U, x.Value.Total.D,
                        x.Value.Display.Save(), x.Value.Merge, x.Value.First, x.Value.Last, x.Value.Count)).ToArray(),
                    Names.Select(x => new NamedPart(x.Key, x.Value.Total.U, x.Value.Total.D, x.Value.Display.Save(), x.Value.First)).ToArray(),
                    Details.OrderBy(x => x.Rank).Take(50).ToArray());
            }
            // Callers can own mutable group arrays. Never expose one backed
            // by a decoded day that another request might still use.
            private static ScopeTrafficRow CopyDetail(ScopeTrafficRow row) =>
                row.Display is { Groups.Count: > 0 } display
                    ? row with { Display = display with { Groups = display.Groups.ToArray() } } : row;
            public ScopeHistory Finish(List<ScopeGap> gaps, bool metadata)
            {
                return new(query.Basis, Total.U, Total.D, Recovered.U, Recovered.D, Partial.U, Partial.D, Unbucketed.U, Unbucketed.D,
                    Series.OrderBy(x => x.Value.At).Select(x => new SeriesPoint(x.Key, x.Value.Total.U, x.Value.Total.D,
                        x.Value.Recovered.U, x.Value.Recovered.D) { Display = x.Value.Display.Result() }).ToArray(),
                    Scopes.OrderBy(x => x.Key).Select(x => new ScopeTotal(x.Key, x.Value.Name, x.Value.Total.U, x.Value.Total.D,
                        x.Value.Recovered.U, x.Value.Recovered.D) { Display = x.Value.Display.Result(x.Value.Merge) }).ToArray(),
                    Details.OrderBy(x => x.Rank).Take(query.PageSize).Select(x => CopyDetail(x.Row)).ToArray(), Count, gaps)
                {
                    Display = Display.Result(), DisplayMetadataEnabled = metadata,
                    ComparisonNodes = Names.OrderBy(x => x.Value.First).Select(x => new NodeTotal(x.Key, x.Key,
                        x.Value.Total.U, x.Value.Total.D) { Display = x.Value.Display.Result() }).ToArray()
                };
            }
        }
        internal static readonly IReadOnlyDictionary<string, string> Definitions = CreateDefinitions();
        internal static string SchemaSql => string.Join("\n", Definitions.Values) +
            $"\nINSERT INTO history_summary_days(day,revision) SELECT DISTINCT {DayExpr("start_ticks")},1 FROM scope_minutes;";
        internal static bool IsInitialized(SqliteConnection db, SqliteTransaction? tx)
        {
            using var c = Cmd(db, tx, "SELECT name,sql FROM sqlite_schema WHERE name GLOB 'history_summary_*';");
            using var reader = c.ExecuteReader(); var actual = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read()) actual.Add(reader.GetString(0), reader.GetString(1));
            if (actual.Count == 0) return false;
            if (actual.Count != Definitions.Count || Definitions.Any(x => !actual.TryGetValue(x.Key, out var sql) || NormalizeSql(sql) != NormalizeSql(x.Value)))
                throw new InvalidOperationException("Unsupported or incomplete historical summary extension; use the offline initialization/repair procedure.");
            return true;
        }
        private static string DayExpr(string ticks) => $"(({ticks}+{Offset})/{Day})*{Day}-{Offset}";
        private static IReadOnlyDictionary<string, string> CreateDefinitions()
        {
            var sql = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["history_summary_days"] = "CREATE TABLE history_summary_days(day INTEGER PRIMARY KEY,revision INTEGER NOT NULL);",
                ["history_summary_cache"] = "CREATE TABLE history_summary_cache(day INTEGER PRIMARY KEY,revision INTEGER NOT NULL,rule TEXT NOT NULL,payload TEXT NOT NULL,sha256 TEXT NOT NULL);"
            };
            foreach (var table in new[] { "scope_minutes", "ui_display_records" })
            foreach (var op in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var body = "";
                var fields = table == "scope_minutes" ? new[] { "start_ticks", "scope_id", "upload", "download", "approximate", "synthetic" } :
                    new[] { "entity_key", "kind", "start_ticks", "end_ticks", "snapshot", "upload", "download" };
                var when = op == "UPDATE" ? " WHEN " + string.Join(" OR ", fields.Select(f => $"OLD.{f} IS NOT NEW.{f}")) : "";
                foreach (var row in op == "UPDATE" ? new[] { "OLD", "NEW" } : new[] { op == "DELETE" ? "OLD" : "NEW" })
                {
                    var conditions = table == "ui_display_records" ? row + ".kind=0" : "1";
                    if (row == "NEW" && op == "UPDATE") conditions += " AND (" +
                        (table == "ui_display_records" ? "OLD.kind!=0 OR " : "") + DayExpr("NEW.start_ticks") + "!=" + DayExpr("OLD.start_ticks") + ")";
                    body += $"INSERT INTO history_summary_days(day,revision) SELECT {DayExpr(row + ".start_ticks")},1 WHERE {conditions} ON CONFLICT(day) DO UPDATE SET revision=revision+1;";
                }
                var name = "history_summary_" + table + "_" + op.ToLowerInvariant();
                sql.Add(name, $"CREATE TRIGGER {name} AFTER {op} ON {table}{when} BEGIN {body} END;");
            }
            sql.Add("history_summary_scope_update", $"""
                CREATE TRIGGER history_summary_scope_update AFTER UPDATE OF basis,name,node_key,outbound_tag ON measurement_scopes
                WHEN OLD.basis IS NOT NEW.basis OR OLD.name IS NOT NEW.name OR OLD.node_key IS NOT NEW.node_key OR OLD.outbound_tag IS NOT NEW.outbound_tag
                BEGIN INSERT INTO history_summary_days(day,revision)
                    SELECT DISTINCT {DayExpr("start_ticks")},1 FROM scope_minutes WHERE scope_id=NEW.scope_id
                    ON CONFLICT(day) DO UPDATE SET revision=revision+1; END;
                """);
            foreach (var op in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var body = "";
                foreach (var row in op == "UPDATE" ? new[] { "OLD", "NEW" } : new[] { op == "DELETE" ? "OLD" : "NEW" })
                    body += $"INSERT INTO history_summary_days(day,revision) SELECT DISTINCT {DayExpr("m.start_ticks")},1 FROM scope_minutes m WHERE {row}.reason='uncollected_outbounds' AND m.scope_id={row}.scope_id AND m.start_ticks<{row}.end_ticks AND m.start_ticks+{Minute}>{row}.start_ticks ON CONFLICT(day) DO UPDATE SET revision=revision+1;";
                var relevant = op == "UPDATE" ? "(OLD.reason='uncollected_outbounds' OR NEW.reason='uncollected_outbounds') AND (" +
                    string.Join(" OR ", new[] { "scope_id", "start_ticks", "end_ticks", "reason" }.Select(f => $"OLD.{f} IS NOT NEW.{f}")) + ")" :
                    (op == "DELETE" ? "OLD" : "NEW") + ".reason='uncollected_outbounds'";
                var name = "history_summary_gap_" + op.ToLowerInvariant();
                sql.Add(name, $"CREATE TRIGGER {name} AFTER {op} ON scope_gaps WHEN {relevant} BEGIN {body} END;");
            }
            return sql;
        }
        private static SqliteCommand Cmd(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] args)
        {
            var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
            return cmd;
        }

        internal static bool Eligible(ScopeQuery q)
        {
            if (q.Basis != "local_proxy" || q.TimeZoneId != Zone.Id || q.ScopeId is <= 0 || !q.NonZeroRecords ||
                q.Page < 0 || q.PageSize is < 1 or > 50 || q.Start.Year is < 1992 or >= 9999 || q.End <= q.Start) return false;
            var start = TimeZoneInfo.ConvertTime(q.Start, Zone).DateTime;
            var end = TimeZoneInfo.ConvertTime(q.End, Zone).DateTime;
            if (start.TimeOfDay != TimeSpan.Zero || start.Day != 1) return false;
            return q.Bucket == "day" && end == start.AddMonths(1) ||
                q.Bucket == "month" && start.Month == 1 && end == start.AddYears(1);
        }
        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        private static Piece? Valid(Entry entry, Dictionary<long, Decoded>? previous)
        {
            if (entry.Revision <= 0 || entry.Rule != Rule || entry.StoredRevision != entry.Revision || entry.Payload is null || entry.Hash != Hash(entry.Payload)) return null;
            if (previous is not null && previous.TryGetValue(entry.Day, out var saved) && saved.Hash == entry.Hash)
                return saved.Value;
            try
            {
                var piece = JsonSerializer.Deserialize<Piece>(entry.Payload);
                return piece?.Day == entry.Day && piece.Count >= 0 && piece.Details?.LongLength == Math.Min(piece.Count, 50)
                    ? piece : null;
            }
            catch (JsonException) { return null; }
        }
        private List<Entry> Entries(SqliteConnection db, SqliteTransaction tx, long start, long end, CancellationToken cancellationToken)
        {
            // Retention keeps revision rows to fence off stale publishers. Only
            // days with source minutes may populate the cache. Recovery is read
            // separately, even on days with no minutes.
            const string calendar = """
                WITH RECURSIVE dates(day) AS (
                    SELECT $start UNION ALL SELECT day+$step FROM dates WHERE day+$step<$end
                )
                """;
            const string cached = """
                SELECT dates.day,coalesce(d.revision,0),c.revision,c.rule,c.payload,c.sha256
                FROM dates LEFT JOIN history_summary_days d ON d.day=dates.day
                LEFT JOIN history_summary_cache c ON c.day=d.day
                WHERE
                """;
            const string uncached = "SELECT day,0,NULL,NULL,NULL,NULL FROM dates WHERE";
            const string minutes = """
                EXISTS (SELECT 1 FROM scope_minutes WHERE start_ticks>=dates.day AND start_ticks<dates.day+$step)
                ORDER BY dates.day DESC;
                """;
            using var c = Cmd(db, tx, $"{calendar} {(persisted ? cached : uncached)} {minutes}",
                ("$start", start), ("$end", end), ("$step", Day));
            using var r = c.ExecuteReader(); var rows = new List<Entry>();
            while (r.Read()) { cancellationToken.ThrowIfCancellationRequested(); rows.Add(new(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5))); }
            return rows;
        }
        // Compare only while SQLite owns the current row. Never retain its buffer
        // across a column conversion or Read(). Keep at most one small key per
        // scope so a changing rate cannot fill a day-sized dictionary.
        private sealed class DaySnapshots
        {
            private readonly Dictionary<long, (byte[] Key, TrafficDisplayStore.Snapshot Value)> last = [];

            public TrafficDisplayStore.Snapshot Read(SqliteDataReader reader, long id)
            {
                const int column = 12;
                var bytes = SQLitePCL.raw.sqlite3_column_blob(reader.Handle!, column);
                var known = last.TryGetValue(id, out var entry);
                if (known && bytes.SequenceEqual(entry.Key)) return entry.Value;
                byte[]? key = null;
                if (bytes.Length is > 0 and <= 4096 && (known || last.Count < 256))
                {
                    key = known && entry.Key.Length == bytes.Length ? entry.Key : new byte[bytes.Length];
                    bytes.CopyTo(key);
                }
                var value = JsonSerializer.Deserialize<TrafficDisplayStore.Snapshot>(reader.GetString(column))
                    ?? throw new InvalidOperationException("Invalid stored display snapshot.");
                if (key is not null) last[id] = (key, value);
                return value;
            }
        }

        // Stream one source minute and its ordered evidence at a time. Only
        // the first 50 details and the daily aggregates survive the scan.
        private static Piece ScanDay(SqliteConnection db, SqliteTransaction tx, long day, ScopeQuery query,
            bool pooled, ref long traffic, ref long displayRows, CancellationToken cancellationToken)
        {
            var part = new Aggregate(query, minutesOnly: true);
            var directory = new Dictionary<long, StoredScope>();
            var projections = new Dictionary<long, ScopeProjection>();
            var snapshots = new DaySnapshots();
            var rates = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            List<(long Row, TrafficDisplayStore.Part Value)> values = [];
            List<TrafficDisplayStore.Part> ordered = [];
            using var cmd = Cmd(db, tx, $"""
                WITH coverage AS MATERIALIZED (
                    SELECT scope_id,start_ticks,end_ticks FROM scope_gaps WHERE reason='uncollected_outbounds'
                        AND start_ticks<$end AND end_ticks>$start
                )
                SELECT m.start_ticks,m.scope_id,m.upload,m.download,m.synthetic,m.approximate,
                    EXISTS(SELECT 1 FROM coverage g WHERE g.scope_id=m.scope_id
                        AND g.start_ticks<m.start_ticks+600000000 AND g.end_ticks>m.start_ticks),
                    s.basis,s.name,s.node_key,s.outbound_tag,d.rowid,
                    {(pooled ? "(SELECT value FROM ui_snapshot_pool WHERE id=d.snapshot)" : "d.snapshot")},d.upload,d.download
                FROM scope_minutes m JOIN measurement_scopes s ON s.scope_id=m.scope_id
                LEFT JOIN ui_display_records d ON d.entity_key='scope:'||m.scope_id AND d.kind=0
                    AND d.start_ticks=m.start_ticks AND d.end_ticks=m.start_ticks+600000000
                WHERE s.basis IN ('actual_member','legacy_proxy') AND m.start_ticks>=$start AND m.start_ticks<$end
                    AND ($id IS NULL OR m.scope_id=$id)
                    AND ($ids IS NULL OR m.scope_id IN (SELECT value FROM json_each($ids)))
                ORDER BY m.start_ticks DESC,m.scope_id DESC;
                """, ("$start", day), ("$end", day + Day), ("$id", query.ScopeId),
                ("$ids", query.ScopeIds is null ? null : JsonSerializer.Serialize(query.ScopeIds)));
            using var reader = cmd.ExecuteReader();
            var more = reader.Read();
            long nextAt = more ? reader.GetInt64(0) : 0, nextId = more ? reader.GetInt64(1) : 0;
            while (more)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var at = nextAt; var id = nextId;
                if (!projections.TryGetValue(id, out var scope))
                {
                    directory.Add(id, new(reader.GetString(7), reader.GetString(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10)));
                    scope = Projection(id, directory, projections);
                }
                var row = new StoredTraffic(at, at + Minute, id, reader.GetInt64(2), reader.GetInt64(3),
                    reader.GetBoolean(4) ? "synthetic" : reader.GetBoolean(5) ? "approximate" : "measured",
                    0, reader.GetBoolean(6));
                traffic++;
                values.Clear();
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!reader.IsDBNull(11))
                    {
                        var snapshot = snapshots.Read(reader, id);
                        values.Add((reader.GetInt64(11), new(snapshot, reader.GetInt64(13), reader.GetInt64(14))));
                        displayRows++;
                    }
                    more = reader.Read();
                    if (more)
                    {
                        nextAt = reader.GetInt64(0);
                        nextId = reader.GetInt64(1);
                    }
                } while (more && nextAt == at && nextId == id);
                // A complete single snapshot is the common case. Avoid allocating
                // two iterator state machines and boxing list enumerators per minute.
                if (values.Count == 1 && values[0].Value.Upload == row.Upload && values[0].Value.Download == row.Download)
                {
                    var value = TrafficDisplayStore.Captured(values[0].Value, scope.MergeKey, rates);
                    part.Add(new(row, 0), scope, WithHistoricalName(value, scope), 0);
                    continue;
                }
                // Only split minutes need the insertion order of display records.
                if (values.Count > 1) values.Sort(static (a, b) => a.Row.CompareTo(b.Row));
                ordered.Clear();
                foreach (var entry in values) ordered.Add(entry.Value);
                var index = 0;
                foreach (var value in ProjectParts(row, scope, ordered, rates))
                    part.Add(new(row, 0), scope, value, index++);
            }
            return part.Save(day);
        }

        private static Chunk Read(SqliteConnection db, SqliteTransaction tx, ScopeQuery query, int? kind,
            ref long traffic, ref long displayRows, CancellationToken cancellationToken, long? detailDay = null)
        {
            var directory = new Dictionary<long, StoredScope>(); var rows = new List<Raw>();
            // Keep the original query endpoints for recovered-contained vs recovered-partial.
            // Only the row ordering key is restricted to a detail day.
            var filter = detailDay.HasValue ? "start_ticks>=$lo AND start_ticks<$hi" : "kind=$kind";
            using (var cmd = Cmd(db, tx, "SELECT * FROM (" + RecordsSql + ") WHERE " + filter + " ORDER BY start_ticks DESC,scope_id,kind,row_id;",
                ("$basis", "local_proxy"), ("$id", query.ScopeId), ("$ids", query.ScopeIds is null ? null : JsonSerializer.Serialize(query.ScopeIds)), ("$name", null),
                ("$start", query.Start.UtcTicks), ("$end", query.End.UtcTicks), ("$kind", kind), ("$lo", detailDay), ("$hi", detailDay + Day)))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) { cancellationToken.ThrowIfCancellationRequested(); rows.Add(new(ReadStoredTraffic(reader, directory), reader.GetInt64(8))); traffic++; }
            var metadata = new List<TrafficDisplayStore.StoredPart>();
            if (directory.Count != 0)
            {
                var entities = JsonSerializer.Serialize(directory.Keys.Select(x => "scope:" + x.ToString(CultureInfo.InvariantCulture)).ToArray());
                // Kind 0 joins minute rows by exact start. A recovered interval, however,
                // can begin before the window. Keep those overlaps and the original part order.
                using var cmd = Cmd(db, tx, $"""
                    SELECT entity_key,kind,start_ticks,end_ticks,{TrafficDisplayStore.SnapshotSql(TrafficDisplayStore.HasPool(db, tx))},upload,download FROM ui_display_records
                    WHERE entity_key IN (SELECT value FROM json_each($entities)) AND kind IN ($kind,$other)
                        AND start_ticks>=$lower AND start_ticks<$end AND end_ticks>$start ORDER BY rowid;
                    """, ("$entities", entities), ("$kind", kind ?? 0), ("$other", kind ?? 1),
                    ("$lower", detailDay ?? (kind == 0 ? query.Start.UtcTicks : long.MinValue)),
                    ("$start", query.Start.UtcTicks), ("$end", detailDay + Day ?? query.End.UtcTicks));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    metadata.Add(new(new(reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3)),
                        reader.GetString(4), reader.GetInt64(5), reader.GetInt64(6))); displayRows++;
                }
            }
            return new(rows, directory, metadata);
        }
        private static Detail ToDetail(Rank rank, StoredTraffic r, ScopeProjection scope, TrafficDisplayStore.ValueSlice value) =>
            new(rank, new(scope.Basis, r.ScopeId, value.Display.OriginalName ?? scope.Name, Iso(r.Start), Iso(r.End),
                Text(value.Upload), Text(value.Download), r.Quality, r.PartialCoverage) { Display = value.Display.Result() });

        private static void ProjectInto(Aggregate aggregate, Chunk chunk, CancellationToken cancellationToken, long? skip = null, int take = 0, string? name = null)
        {
            var metadata = TrafficDisplayStore.Parse(chunk.Metadata, cancellationToken);
            var projections = new Dictionary<long, ScopeProjection>(); var rates = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            foreach (var row in chunk.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var scope = Projection(row.Traffic.ScopeId, chunk.Directory, projections); var part = 0;
                foreach (var value in Project(row.Traffic, scope, metadata, rates))
                {
                    var index = part++;
                    if (skip is null) { aggregate.Add(row, scope, value, index); continue; }
                    if (value.Upload == 0 && value.Download == 0) continue;
                    if (name is not null && (value.Display.OriginalName ?? scope.Name) != name) continue;
                    if (skip > 0) { skip--; continue; }
                    var r = row.Traffic;
                    aggregate.Details.Add(ToDetail(new(r.Start, r.ScopeId, r.Kind, row.Row, index), r, scope, value));
                    if (--take == 0) return;
                }
            }
        }
        private static List<ScopeGap> ReadGaps(SqliteConnection db, SqliteTransaction tx, ScopeQuery query, HashSet<long> matched, CancellationToken cancellationToken)
        {
            using var cmd = Cmd(db, tx, """
                SELECT g.scope_id,g.origin,g.start_ticks,g.end_ticks,g.reason,g.is_open
                FROM scope_gaps g LEFT JOIN measurement_scopes s ON s.scope_id=g.scope_id
                WHERE (g.scope_id IS NULL OR (s.basis IN ('actual_member','legacy_proxy')
                    AND ($id IS NULL OR g.scope_id=$id)
                    AND ($ids IS NULL OR g.scope_id IN (SELECT value FROM json_each($ids)))
                    AND ($name IS NULL OR s.name=$name OR g.scope_id IN (SELECT value FROM json_each($matched)))))
                    AND ((g.start_ticks<$end AND (g.end_ticks>$start OR g.is_open=1))
                        OR (g.start_ticks=g.end_ticks AND g.start_ticks >= $start AND g.start_ticks<$end))
                ORDER BY g.start_ticks,g.id;
                """, ("$start", query.Start.UtcTicks), ("$end", query.End.UtcTicks), ("$id", query.ScopeId),
                ("$ids", query.ScopeIds is null ? null : JsonSerializer.Serialize(query.ScopeIds)),
                ("$name", query.ScopeName), ("$matched", query.ScopeName is null ? null : JsonSerializer.Serialize(matched)));
            using var r = cmd.ExecuteReader(); var gaps = new List<ScopeGap>();
            while (r.Read()) { cancellationToken.ThrowIfCancellationRequested(); gaps.Add(new(r.IsDBNull(0) ? null : r.GetInt64(0), r.GetString(1), Iso(r.GetInt64(2)), Iso(r.GetInt64(3)), r.GetString(4), r.GetInt64(5) != 0)); }
            return gaps;
        }
        internal ScopeHistory? TryQuery(ScopeQuery query, CancellationToken cancellationToken,
            Action<ScopeQueryMetrics>? observer, out BuildRequest? request)
        {
            request = null;
            if (!Eligible(query)) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var clock = Stopwatch.StartNew();
            long traffic = 0, displayRows = 0; var hits = 0; var rawDays = 0;
            List<ScopeGap> gaps;
            var today = DayStart(time.GetUtcNow().UtcTicks);
            var selected = query.ScopeId is not null || query.ScopeIds is not null || query.ScopeName is not null;
            var ids = query.ScopeIds?.ToHashSet();
            if (query.ScopeId is long id)
                ids = ids is null || ids.Contains(id) ? [id] : [];
            Dictionary<long, long>? counts = query.Page == 0 && !selected ? null : [];
            var aggregate = new Aggregate(query, counts);
            var previous = recent;
            Dictionary<long, Decoded>? decoded = persisted && query.Bucket == "day" ? [] : null;
            var budget = 1_048_576; // UTF-16 code units, at most 31 days
            void Remember(long day, string payload, string hash, Piece piece)
            {
                if (decoded is null || payload.Length > budget) return;
                budget -= payload.Length;
                decoded[day] = new(hash, piece);
            }
            var snapshot = TimeSpan.Zero;
            try
            {
                using var db = LedgerGate.OpenConnection(path, false); using var tx = db.BeginTransaction(deferred: true);
                var entries = Entries(db, tx, query.Start.UtcTicks, query.End.UtcTicks, cancellationToken);
                var recovery = Read(db, tx, query, 1, ref traffic, ref displayRows, cancellationToken);
                snapshot = clock.Elapsed;
                // Recovery classification and ordering always use the original interval.
                ProjectInto(aggregate, recovery, cancellationToken);
                var pieces = new Dictionary<long, Piece>();
                bool? pooled = null;
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var piece = entry.Day < today ? Valid(entry, previous) : null;
                    if (piece is not null) Remember(entry.Day, entry.Payload!, entry.Hash!, piece);
                    if (piece is not null && selected && !CanSelect(piece, ids)) piece = null;
                    if (piece is not null)
                    {
                        hits++;
                        if (selected) { aggregate.AddSelected(piece, ids); continue; }
                    }
                    else
                    {
                        var started = clock.Elapsed;
                        piece = ScanDay(db, tx, entry.Day, query, pooled ??= TrafficDisplayStore.HasPool(db, tx),
                            ref traffic, ref displayRows, cancellationToken);
                        snapshot += clock.Elapsed - started;
                        if (query.ScopeName is not null) aggregate.Matched.UnionWith(piece.Scopes.Select(p => p.Id));
                        rawDays++;
                        // Only a full unfiltered projection may populate the shared cache.
                        if (persisted && !selected && query.Page == 0 && entry.Day < today && entry.Revision > 0)
                        {
                            request ??= new();
                            var payload = JsonSerializer.Serialize(piece);
                            var hash = Hash(payload);
                            request.Days.Add(entry.Day, (entry.Revision, payload, hash));
                            Remember(entry.Day, payload, hash, piece);
                        }
                    }
                    aggregate.Add(piece);
                    if (counts is not null && piece.Count > 0) pieces.Add(entry.Day, piece);
                }
                if (counts is not null)
                {
                    var skip = (long)query.Page * query.PageSize;
                    foreach (var (day, count) in counts.OrderByDescending(x => x.Key))
                    {
                        if (skip >= count) { skip -= count; continue; }
                        var take = (int)Math.Min(count - skip, query.PageSize - aggregate.Details.Count);
                        if (pieces.TryGetValue(day, out var piece) && piece.Count == count && skip + take <= piece.Details.Length)
                            aggregate.Details.AddRange(piece.Details.Skip((int)skip).Take(take));
                        else
                        {
                            var started = clock.Elapsed;
                            var detail = Read(db, tx, query, null, ref traffic, ref displayRows, cancellationToken, day);
                            snapshot += clock.Elapsed - started;
                            ProjectInto(aggregate, detail, cancellationToken, skip, take, query.ScopeName);
                        }
                        if (aggregate.Details.Count == query.PageSize) break;
                        skip = 0;
                    }
                }
                var gapStart = clock.Elapsed;
                gaps = ReadGaps(db, tx, query, aggregate.Matched, cancellationToken);
                tx.Commit();
                snapshot += clock.Elapsed - gapStart;
            }
            catch (SqliteException)
            {
                request = null; return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var response = aggregate.Finish(gaps, true);
            if (decoded is not null) recent = decoded;
            observer?.Invoke(new(TimeSpan.Zero, TimeSpan.Zero, clock.Elapsed - snapshot, clock.Elapsed, traffic, displayRows)
            { HistoricalSummaryDays = hits, RawSummaryDays = rawDays, SnapshotRead = snapshot });
            return response;
        }

        private static bool CanSelect(Piece piece, HashSet<long>? ids)
        {
            long remaining = piece.Count;
            foreach (var p in piece.Scopes)
            {
                if (p.Count is not long count || count < 0 || count > remaining) return false;
                if (p.Display.MixedName && (ids is null || ids.Contains(p.Id))) return false;
                remaining -= count;
            }
            return remaining == 0;
        }

        private static long DayStart(long ticks) => ((ticks + Offset) / Day) * Day - Offset;
        internal void Request(BuildRequest? request)
        {
            if (!persisted || request is null) return;
            lock (workGate)
            {
                if (disposed) return;
                // Keep at most the latest request pending. Dropped derived days
                // can always be regenerated from the next foreground read.
                pending = request;
                if (!running) { running = true; worker = Task.Run(PublishPending); }
            }
        }
        private void PublishPending()
        {
            var cancellationToken = stopping.Token;
            try
            {
                while (true)
                {
                    BuildRequest request;
                    lock (workGate)
                    {
                        if (pending is null) { running = false; return; }
                        request = pending; pending = null;
                    }
                    using var db = LedgerGate.OpenConnection(path, true);
                    foreach (var (day, (revision, payload, hash)) in request.Days)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (day >= DayStart(time.GetUtcNow().UtcTicks)) continue;
                        using var tx = db.BeginTransaction();
                        cancellationToken.ThrowIfCancellationRequested();
                        // A concurrent write or retention pass invalidates the prepared
                        // result. Never publish a stale payload against a later revision.
                        using var c = Cmd(db, tx, """
                            INSERT INTO history_summary_cache(day,revision,rule,payload,sha256)
                            SELECT day,revision,$rule,$payload,$hash FROM history_summary_days
                            WHERE day=$day AND revision=$rev
                            ON CONFLICT(day) DO UPDATE SET revision=excluded.revision,rule=excluded.rule,
                                payload=excluded.payload,sha256=excluded.sha256;
                            """, ("$day", day), ("$rev", revision), ("$rule", Rule), ("$payload", payload), ("$hash", hash));
                        c.ExecuteNonQuery();
                        tx.Commit();
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SqliteException or InvalidOperationException)
            {
                // A later eligible request can retry. Never spin on a failure.
                lock (workGate) { running = false; pending = null; }
            }
        }
        public void Dispose()
        {
            Task active;
            lock (workGate)
            {
                if (disposed) return;
                disposed = true; pending = null; recent = null; stopping.Cancel(); active = worker;
            }
            active.GetAwaiter().GetResult();
            stopping.Dispose();
        }
    }
}
