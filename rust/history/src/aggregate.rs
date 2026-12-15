use crate::{
    Query, Scope,
    calendar::{iso, ticks},
    display::{Display, Snapshot},
};
use anyhow::{Result, ensure};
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
    pub quality: String,
    pub partial_coverage: bool,
}

struct ValueSlice<'a> {
    bytes: Bytes,
    snapshot: &'a Snapshot,
    estimate: Option<BigUint>,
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
    scopes: BTreeMap<i64, (&'a Scope, String, Stats)>,
    // The .NET result enumerates comparison names in first-observed order.
    by_name: HashMap<String, usize>,
    comparisons: Vec<(String, Stats)>,
    pub matched: HashSet<i64>,
    pub earliest: Option<i64>,
    last_label: Option<(i64, String)>,
    count: u64,
    records: Vec<Value>,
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
            by_name: HashMap::new(),
            comparisons: Vec::new(),
            matched: HashSet::new(),
            earliest: None,
            last_label: None,
            count: 0,
            records: Vec::new(),
        })
    }

    pub fn named_probe(&self) -> bool {
        self.query.scope_name.is_some() && self.query.basis.starts_with("probe_urltest_")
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
        let value = ValueSlice {
            bytes,
            snapshot,
            estimate: snapshot.estimate(bytes.size()),
        };
        if !q.non_zero_records || bytes.size() != 0 {
            if self.count >= u64::from(q.page) * u64::from(q.page_size)
                && self.records.len() < q.page_size as usize
            {
                let mut display = Display::default();
                display.add(snapshot, bytes.size(), value.estimate.as_ref());
                self.records.push(json!({"Basis":r.scope.basis,"ScopeId":r.scope.id,"Name":name,
                    "Start":iso(r.start)?, "End":iso(r.end)?, "Upload":bytes.up.to_string(),"Download":bytes.down.to_string(),
                    "Quality":r.quality,"PartialCoverage":r.partial_coverage,"Display":display.output(r.scope.merge.as_deref())}));
            }
            self.count += 1;
        }
        if r.recovery && (r.start < self.start || r.end > self.end) {
            self.partial.add(bytes);
            return Ok(());
        }
        self.overall.add(&value, r.recovery);
        self.scopes
            .entry(r.scope.id)
            .or_insert_with(|| (r.scope, name.into(), Stats::default()))
            .2
            .add(&value, r.recovery);
        let index = if let Some(index) = self.by_name.get(name) {
            *index
        } else {
            let i = self.comparisons.len();
            self.comparisons.push((name.into(), Stats::default()));
            self.by_name.insert(name.into(), i);
            i
        };
        self.comparisons[index].1.add(&value, false);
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

    pub fn finish(self, gaps: Vec<Value>, display: bool, earliest: Option<String>) -> Value {
        let mut out = self.overall.output(None);
        out["Basis"] = json!(self.query.basis);
        out["PartialUpload"] = json!(self.partial.up.to_string());
        out["PartialDownload"] = json!(self.partial.down.to_string());
        out["UnbucketedUpload"] = json!(self.unbucketed.up.to_string());
        out["UnbucketedDownload"] = json!(self.unbucketed.down.to_string());
        out["RecordCount"] = json!(self.count);
        out["Records"] = Value::Array(self.records);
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
                .map(|(id, (scope, name, stats))| {
                    let mut row = stats.output(scope.merge.as_deref());
                    row["Name"] = json!(name);
                    row["ScopeId"] = json!(id);
                    row
                })
                .collect(),
        );
        out["ComparisonNodes"] = Value::Array(
            self.comparisons
                .into_iter()
                .map(|(name, stats)| {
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
