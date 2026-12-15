use crate::{
    Query, Scope,
    calendar::{iso, ticks},
    display::{Display, Snapshot},
    summary::{Amount, Piece, Rank, day_start},
};
use anyhow::{Context, Result, ensure};
use chrono_tz::Tz;
use num_bigint::BigUint;
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap, HashSet};

#[derive(Default, Copy, Clone)]
pub(crate) struct Bytes {
    pub up: u64,
    pub down: u64,
}

impl Bytes {
    pub fn subtract(&mut self, part: Self) -> Result<()> {
        ensure!(
            self.up >= part.up && self.down >= part.down,
            "display evidence exceeds traffic"
        );
        self.up -= part.up;
        self.down -= part.down;
        Ok(())
    }
    fn size(self) -> u128 {
        self.up as u128 + self.down as u128
    }
}

// A SQLite amount is a nonnegative i64 and the number of rows is bounded
// by i64. Widen before any addition, including up + down for one row.
#[derive(Default)]
struct Total {
    up: u128,
    down: u128,
}

impl Total {
    fn add(&mut self, bytes: Bytes) {
        self.up += bytes.up as u128;
        self.down += bytes.down as u128;
    }
}

#[derive(Default)]
struct Stats {
    total: Total,
    recovered: Total,
    display: Display,
}
impl Stats {
    fn merge(&mut self, amount: &Amount) {
        self.total.up += amount.up;
        self.total.down += amount.down;
        self.display.merge(&amount.display);
    }
    fn add(&mut self, value: &ValueSlice, recovery: bool) {
        self.total.add(value.bytes);
        if recovery {
            self.recovered.add(value.bytes);
        }
        self.display
            .add(value.snapshot, value.bytes.size(), value.estimate.as_ref());
    }
    fn output(&self, merge: Option<&str>) -> Value {
        json!({"Upload":self.total.up.to_string(),"Download":self.total.down.to_string(),
            "RecoveredUpload":self.recovered.up.to_string(),"RecoveredDownload":self.recovered.down.to_string(),
            "Display":self.display.output(merge)})
    }
}

pub(crate) struct Record<'a> {
    pub scope: &'a Scope,
    pub start: i64,
    pub end: i64,
    pub recovery: bool,
    pub row: i64,
    pub part: usize,
    pub quality: String,
    pub partial_coverage: bool,
}

struct ValueSlice<'a> {
    bytes: Bytes,
    snapshot: &'a Snapshot,
    estimate: Option<BigUint>,
}

enum Details {
    Raw,
    Count(BTreeMap<i64, u64>),
    Page { skip: u64 },
}

pub(crate) struct Aggregate<'a> {
    query: &'a Query,
    pub start: i64,
    pub end: i64,
    zone: Tz,
    overall: Stats,
    partial: Total,
    unbucketed: Total,
    buckets: HashMap<String, (i64, Stats)>,
    scopes: BTreeMap<i64, (&'a Scope, String, Rank, Stats)>,
    comparisons: HashMap<String, (Rank, Stats)>,
    pub matched: HashSet<i64>,
    pub earliest: Option<i64>,
    last_label: Option<(i64, String)>,
    count: u64,
    details: Details,
    records: Vec<(Rank, Value)>,
}

impl<'a> Aggregate<'a> {
    pub fn new(q: &'a Query) -> Result<Self> {
        ensure!(
            q.end > q.start && (1..=1000).contains(&q.page_size) && q.page <= i32::MAX as u32,
            "invalid range or page"
        );
        ensure!(q.scope_id.is_none_or(|id| id > 0), "invalid scope");
        Ok(Self {
            query: q,
            start: ticks(q.start)?,
            end: ticks(q.end)?,
            zone: q.time_zone_id.parse()?,
            overall: Stats::default(),
            partial: Total::default(),
            unbucketed: Total::default(),
            buckets: HashMap::new(),
            scopes: BTreeMap::new(),
            comparisons: HashMap::new(),
            matched: HashSet::new(),
            earliest: None,
            last_label: None,
            count: 0,
            details: Details::Raw,
            records: Vec::new(),
        })
    }

    pub fn count_days(&mut self) {
        self.details = Details::Count(BTreeMap::new());
    }

    // Days are ordered by the start of a record (including partial recoveries).
    // Resolve the offset before reading any minute rows from summarized days.
    pub fn detail_days(&mut self) -> Vec<i64> {
        let mut skip = u64::from(self.query.page) * u64::from(self.query.page_size);
        let mut needed = u64::from(self.query.page_size);
        let mut days = Vec::new();
        let mut within_first = 0;
        if let Details::Count(counts) = &self.details {
            for (&day, &count) in counts.iter().rev() {
                if skip >= count {
                    skip -= count;
                    continue;
                }
                if days.is_empty() {
                    within_first = skip;
                }
                days.push(day);
                needed = needed.saturating_sub(count - skip);
                skip = 0;
                if needed == 0 {
                    break;
                }
            }
            self.details = Details::Page { skip: within_first };
        }
        days
    }

    pub fn page_complete(&self) -> bool {
        matches!(self.details, Details::Page { .. })
            && self.records.len() == self.query.page_size as usize
    }

    pub fn named_probe(&self) -> bool {
        self.query.scope_name.is_some() && self.query.basis.starts_with("probe_urltest_")
    }

    fn scope(&mut self, scope: &'a Scope, name: &str, rank: Rank) -> &mut Stats {
        let (_, saved, first, stats) = self
            .scopes
            .entry(scope.id)
            .or_insert_with(|| (scope, name.into(), rank, Stats::default()));
        if rank < *first {
            *first = rank;
            *saved = name.into();
        }
        stats
    }

    fn named(&mut self, name: &str, rank: Rank) -> &mut Stats {
        if !self.comparisons.contains_key(name) {
            self.comparisons
                .insert(name.into(), (rank, Stats::default()));
        }
        let (first, stats) = self.comparisons.get_mut(name).unwrap();
        *first = (*first).min(rank);
        stats
    }

    pub fn merge(&mut self, piece: Piece, scopes: &'a HashMap<i64, Scope>) -> Result<()> {
        if self.query.filtered() {
            for part in piece.scopes {
                let Some(scope) = scopes.get(&part.first.id) else {
                    continue;
                };
                if self
                    .query
                    .scope_name
                    .as_ref()
                    .is_some_and(|n| n != &part.name)
                {
                    continue;
                }
                let count = part.count.context("missing per-scope count")?;
                self.matched.insert(scope.id);
                self.overall.merge(&part.amount);
                self.count += count;
                if let Details::Count(counts) = &mut self.details {
                    *counts.entry(piece.day).or_default() += count;
                }
                self.scope(scope, &part.name, part.first)
                    .merge(&part.amount);
                self.named(&part.name, part.first).merge(&part.amount);
                let label = self.query.bucket.label(self.zone, piece.at)?;
                let (first, stats) = self
                    .buckets
                    .entry(label)
                    .or_insert_with(|| (piece.at, Stats::default()));
                *first = (*first).min(piece.at);
                stats.merge(&part.amount);
            }
            return Ok(());
        }
        self.overall.merge(&piece.amount);
        self.count += piece.count;
        if let Details::Count(counts) = &mut self.details {
            *counts.entry(piece.day).or_default() += piece.count;
        }
        if !piece.scopes.is_empty() {
            let label = self.query.bucket.label(self.zone, piece.at)?;
            let (first, stats) = self
                .buckets
                .entry(label)
                .or_insert_with(|| (piece.at, Stats::default()));
            *first = (*first).min(piece.at);
            stats.merge(&piece.amount);
        }
        for part in piece.scopes {
            self.scope(&scopes[&part.first.id], &part.name, part.first)
                .merge(&part.amount);
        }
        for part in piece.names {
            self.named(&part.name, part.first).merge(&part.amount);
        }
        for detail in piece.details {
            self.records
                .push((detail.rank, serde_json::from_str(detail.row.get())?));
        }
        Ok(())
    }

    pub fn add(&mut self, r: &Record<'a>, bytes: Bytes, snapshot: &Snapshot) -> Result<()> {
        let q = self.query;
        let name = snapshot.original_name.as_deref().unwrap_or(&r.scope.name);
        if q.scope_name.as_deref().is_some_and(|needle| needle != name) {
            return Ok(());
        }
        if self.named_probe() {
            self.earliest = Some(self.earliest.unwrap_or(r.start).min(r.start));
            let outside = if r.recovery {
                r.end <= self.start
            } else {
                r.start < self.start
            };
            if outside || r.start >= self.end {
                return Ok(());
            }
        }
        self.matched.insert(r.scope.id);
        let rank = Rank {
            start: std::cmp::Reverse(r.start),
            id: r.scope.id,
            kind: u8::from(r.recovery),
            row: r.row,
            part: r.part,
        };
        let value = ValueSlice {
            bytes,
            snapshot,
            estimate: snapshot.estimate(bytes.size()),
        };
        if !q.non_zero_records || bytes.size() != 0 {
            let emit = match &mut self.details {
                Details::Raw => self.count >= u64::from(q.page) * u64::from(q.page_size),
                Details::Count(counts) => {
                    *counts.entry(day_start(r.start)).or_default() += 1;
                    false
                }
                Details::Page { skip } => {
                    let emit = *skip == 0;
                    *skip = skip.saturating_sub(1);
                    emit
                }
            };
            if emit && self.records.len() < q.page_size as usize {
                let mut display = Display::default();
                display.add(snapshot, bytes.size(), value.estimate.as_ref());
                self.records.push((rank,json!({"Basis":r.scope.basis,"ScopeId":r.scope.id,"Name":name,
                    "Start":iso(r.start)?, "End":iso(r.end)?, "Upload":bytes.up.to_string(),"Download":bytes.down.to_string(),
                    "Quality":r.quality,"PartialCoverage":r.partial_coverage,"Display":display.output(r.scope.merge.as_deref())})));
            }
            if !matches!(self.details, Details::Page { .. }) {
                self.count += 1;
            }
        }
        if matches!(self.details, Details::Page { .. }) {
            return Ok(());
        }
        if r.recovery && (r.start < self.start || r.end > self.end) {
            self.partial.add(bytes);
            return Ok(());
        }
        self.overall.add(&value, r.recovery);
        self.scope(r.scope, name, rank).add(&value, r.recovery);
        self.named(name, rank).add(&value, false);
        if self
            .last_label
            .as_ref()
            .is_none_or(|(at, _)| *at != r.start)
        {
            self.last_label = Some((r.start, q.bucket.label(self.zone, r.start)?));
        }
        let label = &self.last_label.as_ref().unwrap().1;
        if r.recovery && *label != q.bucket.label(self.zone, r.end - 1)? {
            self.unbucketed.add(bytes);
            return Ok(());
        }
        let (first, stats) = self
            .buckets
            .entry(label.clone())
            .or_insert_with(|| (r.start, Stats::default()));
        *first = (*first).min(r.start);
        stats.add(&value, r.recovery);
        Ok(())
    }

    pub fn finish(mut self, gaps: Vec<Value>, display: bool, earliest: Option<String>) -> Value {
        let mut out = self.overall.output(None);
        out["Basis"] = json!(self.query.basis);
        out["PartialUpload"] = json!(self.partial.up.to_string());
        out["PartialDownload"] = json!(self.partial.down.to_string());
        out["UnbucketedUpload"] = json!(self.unbucketed.up.to_string());
        out["UnbucketedDownload"] = json!(self.unbucketed.down.to_string());
        out["RecordCount"] = json!(self.count);
        self.records.sort_unstable_by_key(|(rank, _)| *rank);
        out["Records"] = Value::Array(
            self.records
                .into_iter()
                .take(self.query.page_size as usize)
                .map(|(_, row)| row)
                .collect(),
        );
        out["Gaps"] = Value::Array(gaps);
        out["EarliestRecord"] = json!(earliest);
        out["DisplayMetadataEnabled"] = json!(display);
        let mut buckets: Vec<_> = self.buckets.into_iter().collect();
        buckets.sort_by_key(|(_, (first, _))| *first);
        out["Series"] = Value::Array(
            buckets
                .into_iter()
                .map(|(label, (_, stats))| {
                    let mut row = stats.output(None);
                    row["Label"] = json!(label);
                    row
                })
                .collect(),
        );
        out["Scopes"] = Value::Array(
            self.scopes
                .into_iter()
                .map(|(id, (scope, name, _, stats))| {
                    let mut row = stats.output(scope.merge.as_deref());
                    row["Name"] = json!(name);
                    row["ScopeId"] = json!(id);
                    row
                })
                .collect(),
        );
        let mut names: Vec<_> = self.comparisons.into_iter().collect();
        names.sort_unstable_by_key(|(_, (rank, _))| *rank);
        out["ComparisonNodes"] = Value::Array(
            names
                .into_iter()
                .map(|(name, (_, stats))| {
                    let mut row = stats.output(None);
                    row["Key"] = json!(name);
                    row["Name"] = json!(name);
                    row
                })
                .collect(),
        );
        out
    }
}
