//! Consume only confirmed daily-v1 materializations. All uncovered intervals
//! still go through the normal minute reader in the same SQLite snapshot.
use crate::{
    Query, Scope,
    calendar::{Bucket, EPOCH, MINUTE, SECOND},
};
use anyhow::Result;
use chrono::{Datelike, Months, NaiveTime};
use num_bigint::BigUint;
use rusqlite::{Transaction, params};
use serde::{Deserialize, Deserializer};
use serde_json::value::RawValue;
use sha2::{Digest, Sha256};
use std::{cmp::Reverse, collections::HashMap, str::FromStr};

pub(crate) const DAY: i64 = 1440 * MINUTE;
const OFFSET: i64 = 480 * MINUTE;
pub(crate) fn day_start(ticks: i64) -> i64 {
    (ticks + OFFSET) / DAY * DAY - OFFSET
}

const RULE: &str = "daily-v1|Asia/Shanghai|UTC+08-after-1992|exact-display-state|nonzero-top50";
// Includes all revision triggers. A missing or changed trigger makes even
// a matching cache revision unsafe. Unknown schemas use the raw reader.
const SCHEMA: &str = "a70327c557f281dbb46898104b8fcf4a24f6436e1fc3b49c8ca6e6bb6bcdc17b";

fn supported(tx: &Transaction<'_>) -> Result<bool> {
    let mut stmt = tx.prepare(
        "SELECT sql FROM sqlite_schema WHERE name GLOB 'history_summary_*' ORDER BY name",
    )?;
    let mut rows = stmt.query([])?;
    let mut hash = Sha256::new();
    while let Some(row) = rows.next()? {
        let sql = row.get_ref(0)?.as_str()?;
        hash.update(sql.split_ascii_whitespace().collect::<Vec<_>>().join(" "));
        hash.update(b"\n");
    }
    Ok(format!("{:x}", hash.finalize()) == SCHEMA)
}

fn eligible(q: &Query) -> bool {
    if q.basis != "local_proxy"
        || q.time_zone_id != "Asia/Shanghai"
        || !q.non_zero_records
        || !(1..=50).contains(&q.page_size)
        || !(1992..9999).contains(&q.start.year())
    {
        return false;
    }
    let start = q
        .start
        .with_timezone(&chrono_tz::Asia::Shanghai)
        .naive_local();
    let months = match q.bucket {
        Bucket::Day => 1,
        Bucket::Month if start.month() == 1 => 12,
        _ => return false,
    };
    start.day() == 1
        && start.time() == NaiveTime::MIN
        && start.checked_add_months(Months::new(months))
            == Some(
                q.end
                    .with_timezone(&chrono_tz::Asia::Shanghai)
                    .naive_local(),
            )
}

fn number<'de, T: FromStr, D: Deserializer<'de>>(d: D) -> Result<T, D::Error> {
    let digits = <&str>::deserialize(d)?;
    digits
        .parse()
        .map_err(|_| serde::de::Error::custom("invalid summary amount"))
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct State {
    #[serde(deserialize_with = "number")]
    pub covered: u128,
    #[serde(deserialize_with = "number")]
    pub unknown: u128,
    #[serde(deserialize_with = "number")]
    pub units: BigUint,
    pub seen: bool,
    pub has_estimate: bool,
    pub mixed_name: bool,
    pub mixed_rate: bool,
    pub name: Option<String>,
    pub rate: Option<String>,
    pub groups: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Amount {
    #[serde(deserialize_with = "number")]
    pub up: u128,
    #[serde(deserialize_with = "number")]
    pub down: u128,
    pub display: State,
}

impl Amount {
    fn covered(&self) -> bool {
        self.up.checked_add(self.down).is_some_and(|total| {
            self.display.covered.checked_add(self.display.unknown) == Some(total)
        })
    }
}

// Identical to ScopeLedger.HistoricalSummaries.Rank. Ties must not depend
// on which day was available in the cache.
#[derive(Deserialize, Copy, Clone, PartialEq, Eq, PartialOrd, Ord)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Rank {
    pub start: Reverse<i64>,
    pub id: i64,
    pub kind: u8,
    pub row: i64,
    pub part: usize,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Part {
    pub id: Option<i64>,
    pub count: Option<u64>,
    pub name: String,
    pub first: Rank,
    pub merge: Option<String>,
    #[serde(flatten)]
    pub amount: Amount,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Detail {
    pub rank: Rank,
    pub row: Box<RawValue>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Piece {
    pub day: i64,
    pub at: i64,
    pub count: u64,
    pub scopes: Vec<Part>,
    pub names: Vec<Part>,
    pub details: Vec<Detail>,
    #[serde(flatten)]
    pub amount: Amount,
}

impl Piece {
    fn selectable(&self, selected: &HashMap<i64, Scope>) -> bool {
        // Older writers had only a global count. A scope that changed names
        // within one day needs the original capture fragments as well.
        self.scopes.iter().try_fold(0u64, |sum, part| {
            if part.amount.display.mixed_name && selected.contains_key(&part.first.id) {
                return None;
            }
            sum.checked_add(part.count?)
        }) == Some(self.count)
    }

    fn valid(&self, day: i64, scopes: &HashMap<i64, Scope>) -> bool {
        // A valid digest only guarantees the payload was stored intact.
        // Each independent breakdown must also account for the day's bytes.
        let reconciles = |parts: &[Part]| {
            parts.iter().try_fold((0u128, 0u128), |(up, down), p| {
                if !p.amount.covered() {
                    return None;
                }
                Some((
                    up.checked_add(p.amount.up)?,
                    down.checked_add(p.amount.down)?,
                ))
            }) == Some((self.amount.up, self.amount.down))
        };
        let ranks_here = |rank: Rank| {
            rank.kind == 0
                && rank.row == 0
                && (day..day + DAY).contains(&rank.start.0)
                && scopes.contains_key(&rank.id)
        };
        self.day == day
            && self.amount.covered()
            && reconciles(&self.scopes)
            && reconciles(&self.names)
            && (day..day + DAY).contains(&self.at)
            && self.details.len() as u64 == self.count.min(50)
            && self.details.iter().all(|d| ranks_here(d.rank))
            && self
                .details
                .windows(2)
                .all(|pair| pair[0].rank < pair[1].rank)
            && self.scopes.iter().all(|p| {
                ranks_here(p.first)
                    && p.id == Some(p.first.id)
                    && p.merge == scopes[&p.first.id].merge
            })
            && self.names.iter().all(|p| ranks_here(p.first))
    }
}

#[derive(Default)]
pub(crate) struct Plan {
    pub pieces: Vec<Piece>,
    pub windows: Option<String>,
}

impl Plan {
    pub fn load(
        tx: &Transaction<'_>,
        q: &Query,
        start: i64,
        end: i64,
        scopes: &HashMap<i64, Scope>,
    ) -> Result<Self> {
        if !eligible(q) || !supported(tx)? {
            return Ok(Self::default());
        }
        // The digest covers all scopes, including ones outside this filter.
        let full = if q.scope_id.is_some() || q.scope_ids.is_some() {
            Some(super::directory(tx, q, false)?)
        } else {
            None
        };
        let now: i64 = tx.query_row("SELECT unixepoch()", [], |r| r.get(0))?;
        let today = day_start(EPOCH + now * SECOND);
        let mut stmt = tx.prepare(
            "SELECT d.day,c.payload,c.sha256 FROM history_summary_days d
             JOIN history_summary_cache c ON c.day=d.day AND c.revision=d.revision
             WHERE d.day>=?1 AND d.day<?2 AND d.revision>0 AND c.rule=?3
             AND EXISTS(SELECT 1 FROM scope_minutes m
                        WHERE m.start_ticks>=d.day AND m.start_ticks<d.day+?4)
             ORDER BY d.day DESC",
        )?;
        let mut rows = stmt.query(params![start, end.min(today), RULE, DAY])?;
        let mut pieces = vec![];
        let mut windows = vec![];
        let mut until = end;
        let mut needed = if q.page == 0 && !q.filtered() {
            q.page_size as usize
        } else {
            0
        };
        while let Some(row) = rows.next()? {
            let day: i64 = row.get(0)?;
            let payload = row.get_ref(1)?.as_str()?;
            if (day + OFFSET) % DAY != 0
                || day + DAY > until
                || format!("{:X}", Sha256::digest(payload.as_bytes()))
                    != row.get_ref(2)?.as_str()?
            {
                continue;
            }
            let Ok(mut piece) = serde_json::from_str::<Piece>(payload) else {
                continue;
            };
            if !piece.valid(day, full.as_ref().unwrap_or(scopes))
                || (q.filtered() && !piece.selectable(scopes))
            {
                continue;
            }
            // Only the first page can always use the cached prefix. Later
            // pages use the exact counts and read the selected detail days.
            piece.details.truncate(needed);
            needed -= piece.details.len();
            if day + DAY < until {
                windows.push([day + DAY, until]);
            }
            until = day;
            pieces.push(piece);
        }
        if pieces.is_empty() {
            return Ok(Self::default());
        }
        // Take the complement, including days absent from the revision table.
        if until > start {
            windows.push([start, until]);
        }
        Ok(Self {
            pieces,
            windows: Some(serde_json::to_string(&windows)?),
        })
    }
}
