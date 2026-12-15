//! Read-only reference implementation of the v2/v3 ScopeLedger history projection.
//! This crate is not linked into the Windows host.
mod aggregate;
mod calendar;
mod display;
mod summary;

use aggregate::{Aggregate, Bytes, Record};
use anyhow::{Context, Result, ensure};
use calendar::iso;
use chrono::{DateTime, Utc};
use display::Snapshot;
use rusqlite::{Connection, OpenFlags, Transaction, params};
use serde::Deserialize;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{collections::HashMap, path::Path};

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub struct Query {
    basis: String,
    start: DateTime<Utc>,
    end: DateTime<Utc>,
    time_zone_id: String,
    bucket: calendar::Bucket,
    scope_id: Option<i64>,
    scope_ids: Option<Vec<i64>>,
    scope_name: Option<String>,
    page: u32,
    page_size: u32,
    non_zero_records: bool,
}

impl Query {
    fn filtered(&self) -> bool {
        self.scope_id.is_some() || self.scope_ids.is_some() || self.scope_name.is_some()
    }
}

struct Scope {
    id: i64,
    basis: String,
    name: String,
    merge: Option<String>,
    fallback: Snapshot,
}

#[derive(Clone, Copy)]
enum Layout {
    None,
    Inline,
    Dictionary,
}

pub struct Reader(Connection);

impl Reader {
    pub fn open(path: &Path) -> Result<Self> {
        ensure!(path.is_file(), "expected an existing database");
        let db = Connection::open_with_flags(
            path,
            OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NO_MUTEX,
        )?;
        db.execute_batch(
            "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA busy_timeout=1000;",
        )?;
        Ok(Self(db))
    }

    pub fn query(&mut self, q: &Query) -> Result<Value> {
        Ok(self.query_with_hits(q)?.0)
    }

    pub fn query_with_hits(&mut self, q: &Query) -> Result<(Value, usize)> {
        let tx = self.0.transaction()?;
        let version: i32 = tx.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        ensure!(matches!(version, 2 | 3), "expected a v2 or v3 scope ledger");
        let probe = matches!(
            q.basis.as_str(),
            "probe_urltest_member"
                | "probe_urltest_business"
                | "probe_urltest_excluded"
                | "probe_urltest_unknown"
        );
        ensure!(
            matches!(
                q.basis.as_str(),
                "local_proxy"
                    | "actual_member"
                    | "legacy_proxy"
                    | "routed_outbound"
                    | "business"
                    | "excluded"
                    | "unknown"
            ) || (probe && version == 3),
            "unsupported basis"
        );
        let tables: i32 = tx.query_row(
            "SELECT count(*) FROM sqlite_schema WHERE type='table'
                AND name IN ('ui_display_cursors','ui_display_records')",
            [],
            |r| r.get(0),
        )?;
        ensure!(tables == 0 || tables == 2, "incomplete display extension");
        let pool: bool = tx.query_row(
            "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type='table' AND name='ui_snapshot_pool')",
            [], |r| r.get(0))?;
        let layout = match (tables, pool, version) {
            (0, false, _) => Layout::None,
            (2, false, _) => Layout::Inline,
            (2, true, 3) => Layout::Dictionary,
            _ => anyhow::bail!("unsupported snapshot dictionary"),
        };
        let scopes = directory(&tx, q, true)?;
        let ids = serde_json::to_string(&scopes.keys().collect::<Vec<_>>())?;
        let mut agg = Aggregate::new(q)?;
        if let Some(name) = &q.scope_name {
            agg.matched
                .extend(scopes.values().filter(|s| &s.name == name).map(|s| s.id));
        }
        // The summary extension is optional. A failure reading it never
        // suppresses raw ledger rows or hides errors from the raw query.
        let plan = if version == 3 && tables == 2 {
            summary::Plan::load(&tx, q, agg.start, agg.end, &scopes).unwrap_or_default()
        } else {
            summary::Plan::default()
        };
        let hits = plan.pieces.len();
        if hits > 0 && (q.page > 0 || q.filtered()) {
            agg.count_days();
        }
        project(
            &tx,
            &scopes,
            &ids,
            layout,
            &mut agg,
            plan.windows.as_deref().map_or(Scan::Full, Scan::Uncovered),
        )?;
        for piece in plan.pieces {
            agg.merge(piece, &scopes)?;
        }
        for day in agg.detail_days() {
            project(&tx, &scopes, &ids, layout, &mut agg, Scan::Detail(day))?;
        }
        let gaps = read_gaps(&tx, &ids, &agg, q.scope_name.is_some())?;
        let earliest = if agg.named_probe() {
            agg.earliest.map(iso).transpose()?
        } else if probe {
            let at: Option<i64> = tx.query_row(
                "SELECT min(at) FROM (
                SELECT min(start_ticks) at FROM scope_minutes WHERE scope_id IN (SELECT value FROM json_each(?1))
                UNION ALL SELECT min(start_ticks) FROM scope_unallocated WHERE scope_id IN (SELECT value FROM json_each(?1)))",
                [&ids],
                |r| r.get(0),
            )?;
            at.map(iso).transpose()?
        } else {
            None
        };
        tx.commit()?;
        Ok((agg.finish(gaps, tables == 2, earliest), hits))
    }
}

fn directory(tx: &Transaction<'_>, q: &Query, filtered: bool) -> Result<HashMap<i64, Scope>> {
    let ids = q
        .scope_ids
        .as_ref()
        .map(serde_json::to_string)
        .transpose()?;
    let mut statement = tx.prepare(
        "SELECT scope_id,basis,name,node_key,outbound_tag FROM measurement_scopes
        WHERE (basis=?1 OR (?1='local_proxy' AND basis IN ('actual_member','legacy_proxy')))
          AND (?2 IS NULL OR scope_id=?2)
          AND (?3 IS NULL OR scope_id IN (SELECT value FROM json_each(?3)))",
    )?;
    let mut rows = statement.query(params![
        q.basis,
        q.scope_id.filter(|_| filtered),
        ids.filter(|_| filtered)
    ])?;
    let mut scopes = HashMap::new();
    while let Some(row) = rows.next()? {
        let id = row.get(0)?;
        let basis: String = row.get(1)?;
        let name: String = row.get(2)?;
        let key: Option<String> = row.get(3)?;
        let tag: Option<String> = row.get(4)?;
        let merge = key.map(|key| format!("{}:{:X}", basis, Sha256::digest(key.as_bytes())));
        let fallback = Snapshot::historical(&basis, &name, tag.as_deref()).unwrap_or_default();
        scopes.insert(
            id,
            Scope {
                id,
                basis,
                name,
                merge,
                fallback,
            },
        );
    }
    Ok(scopes)
}

fn read_gaps(
    tx: &Transaction<'_>,
    ids: &str,
    agg: &Aggregate<'_>,
    filter_name: bool,
) -> Result<Vec<Value>> {
    let mut statement = tx.prepare(
        "SELECT scope_id,origin,start_ticks,end_ticks,reason,is_open FROM scope_gaps
        WHERE (scope_id IS NULL OR scope_id IN (SELECT value FROM json_each(?1)))
          AND ((start_ticks<?3 AND (end_ticks>?2 OR is_open=1))
            OR (start_ticks=end_ticks AND start_ticks>=?2 AND start_ticks<?3))
        ORDER BY start_ticks,id",
    )?;
    let mut rows = statement.query(params![ids, agg.start, agg.end])?;
    let mut result = Vec::new();
    while let Some(row) = rows.next()? {
        let scope_id: Option<i64> = row.get(0)?;
        if filter_name && scope_id.is_some_and(|id| !agg.matched.contains(&id)) {
            continue;
        }
        result.push(json!({"ScopeId":scope_id,"Origin":row.get::<_,String>(1)?,
            "Start":iso(row.get(2)?)?,"End":iso(row.get(3)?)?,"Reason":row.get::<_,String>(4)?,"IsOpen":row.get::<_,bool>(5)?}));
    }
    Ok(result)
}

enum Scan<'a> {
    Full,
    Uncovered(&'a str),
    Detail(i64),
}

// LEFT JOIN retains minutes with no evidence. One source row may expand to
// several display parts. Keep only that row's unassigned remainder in memory.
fn project<'a>(
    tx: &Transaction<'_>,
    scopes: &'a HashMap<i64, Scope>,
    ids: &str,
    layout: Layout,
    agg: &mut Aggregate<'a>,
    scan: Scan<'_>,
) -> Result<()> {
    let (fields, join, order) = if !matches!(layout, Layout::None) {
        let snapshot = if matches!(layout, Layout::Dictionary) {
            // Missing references must fail parsing, not silently lose evidence.
            "CASE WHEN d.rowid IS NOT NULL THEN COALESCE((SELECT value FROM ui_snapshot_pool WHERE id=d.snapshot),'') END,d.upload,d.download"
        } else {
            "d.snapshot,d.upload,d.download"
        };
        (
            snapshot,
            "LEFT JOIN ui_display_records d ON d.entity_key='scope:'||t.scope_id AND d.kind=t.kind
                AND d.start_ticks=t.start_ticks AND d.end_ticks=t.end_ticks",
            ",d.rowid",
        )
    } else {
        ("NULL,NULL,NULL", "", "")
    };
    // Drive one index range seek per contiguous uncovered interval. Keep
    // recovery intervals outside this join: they may cross any number of days.
    let minutes = if matches!(scan, Scan::Uncovered(_)) {
        "json_each(?6) w CROSS JOIN scope_minutes
         WHERE start_ticks>=json_extract(w.value,'$[0]') AND start_ticks<json_extract(w.value,'$[1]')"
    } else {
        "scope_minutes WHERE start_ticks>=?4 AND start_ticks<?5"
    };
    // Keep ?1 / ?2 fixed for recovery quality. The day bound is on the
    // ordering key and must not turn a cross-day recovery into a partial one.
    let detail = if matches!(scan, Scan::Detail(_)) {
        " AND start_ticks>=?6 AND start_ticks<?7"
    } else {
        ""
    };
    let sql = format!(
        "WITH traffic AS (
        SELECT start_ticks,start_ticks+{minute} end_ticks,scope_id,upload,download,0 kind,0 row_id,
            CASE WHEN synthetic=1 THEN 'synthetic' WHEN approximate=1 THEN 'approximate' ELSE 'measured' END quality
        FROM {minutes}{detail} AND scope_id IN (SELECT value FROM json_each(?3))
        UNION ALL
        SELECT start_ticks,end_ticks,scope_id,upload,download,1,id,
            CASE WHEN start_ticks>=?1 AND end_ticks<=?2 THEN 'recovered-contained' ELSE 'recovered-partial' END
        FROM scope_unallocated WHERE start_ticks<?5 AND end_ticks>?4{detail} AND scope_id IN (SELECT value FROM json_each(?3))
    ), coverage AS MATERIALIZED (
        SELECT scope_id,start_ticks,end_ticks FROM scope_gaps WHERE reason='uncollected_outbounds'
    )
    SELECT t.start_ticks,t.end_ticks,t.scope_id,t.upload,t.download,t.kind,t.row_id,t.quality,
        EXISTS(SELECT 1 FROM coverage g WHERE g.scope_id=t.scope_id AND g.start_ticks<t.end_ticks AND g.end_ticks>t.start_ticks),
        {fields}
    FROM traffic t {join}
    ORDER BY t.start_ticks DESC,t.scope_id,t.kind,t.row_id{order}",
        minute = calendar::MINUTE
    );
    let mut statement = tx.prepare(&sql)?;
    // Named probe lookups also need the first historical occurrence of the
    // captured name. Other queries can always stay within the requested window.
    let (lo, hi) = if agg.named_probe() {
        (0, calendar::MAX_TICKS)
    } else {
        (agg.start, agg.end)
    };
    let mut rows = match scan {
        Scan::Uncovered(w) => statement.query(params![agg.start, agg.end, ids, lo, hi, w])?,
        Scan::Detail(day) => statement.query(params![
            agg.start,
            agg.end,
            ids,
            lo,
            hi,
            day,
            day + summary::DAY
        ])?,
        Scan::Full => statement.query(params![agg.start, agg.end, ids, lo, hi])?,
    };
    let mut pending: Option<Pending> = None;
    let mut snapshots = HashMap::<String, Snapshot>::new();
    while let Some(row) = rows.next()? {
        let key = (
            row.get::<_, i64>(0)?,
            row.get::<_, i64>(2)?,
            row.get::<_, bool>(5)?,
            row.get::<_, i64>(6)?,
        );
        if pending.as_ref().is_none_or(|p| p.key != key) {
            if let Some(previous) = pending.take() {
                previous.finish(agg)?;
                if agg.page_complete() {
                    return Ok(());
                }
            }
            let record = Record {
                scope: scopes.get(&key.1).context("missing scope")?,
                start: key.0,
                end: row.get(1)?,
                recovery: key.2,
                row: key.3,
                part: 0,
                quality: row.get(7)?,
                partial_coverage: row.get(8)?,
            };
            pending = Some(Pending {
                key,
                record,
                remaining: Bytes {
                    up: row.get::<_, i64>(3)?.try_into()?,
                    down: row.get::<_, i64>(4)?.try_into()?,
                },
            });
        }
        if let Some(text) = row.get_ref(9)?.as_str_or_null()? {
            let snapshot = if let Some(value) = snapshots.get(text) {
                value
            } else {
                let parsed = Snapshot::parse(text)?;
                snapshots.entry(text.to_owned()).or_insert(parsed)
            };
            let part = Bytes {
                up: row.get::<_, i64>(10)?.try_into()?,
                down: row.get::<_, i64>(11)?.try_into()?,
            };
            let current = pending.as_mut().context("missing source row")?;
            current.remaining.subtract(part)?;
            agg.add(&current.record, part, snapshot)?;
            current.record.part += 1;
        }
    }
    if let Some(previous) = pending {
        previous.finish(agg)?;
    }
    Ok(())
}

struct Pending<'a> {
    key: (i64, i64, bool, i64),
    record: Record<'a>,
    remaining: Bytes,
}

impl<'a> Pending<'a> {
    fn finish(self, agg: &mut Aggregate<'a>) -> Result<()> {
        if self.record.part == 0 || self.remaining.up != 0 || self.remaining.down != 0 {
            agg.add(&self.record, self.remaining, &self.record.scope.fallback)?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reader_never_creates_a_ledger_or_opens_it_for_writing() -> Result<()> {
        let path =
            std::env::temp_dir().join(format!("monitor-synthetic-{}.db", std::process::id()));
        assert!(Reader::open(&path).is_err());
        std::fs::File::create_new(&path)?;
        {
            let writer = Connection::open(&path)?;
            writer.execute_batch("PRAGMA user_version=1;")?;
        }
        let mut reader = Reader::open(&path)?;
        assert!(reader.0.is_readonly(rusqlite::MAIN_DB)?);
        assert!(reader.0.execute_batch("CREATE TABLE forbidden(x)").is_err());
        let query: Query = serde_json::from_value(json!({
            "Basis":"local_proxy","Start":"2026-01-01T00:00:00Z","End":"2026-02-01T00:00:00Z",
            "TimeZoneId":"UTC","Bucket":"day","Page":0,"PageSize":10,"NonZeroRecords":true
        }))?;
        assert!(reader.query(&query).is_err());
        drop(reader);
        std::fs::remove_file(path)?;
        Ok(())
    }

    #[test]
    fn overclaimed_parts_are_rejected_in_each_direction() {
        for invalid in [Bytes { up: 3, down: 1 }, Bytes { up: 1, down: 3 }] {
            let mut amount = Bytes { up: 2, down: 2 };
            assert!(amount.subtract(invalid).is_err());
        }
    }
}
