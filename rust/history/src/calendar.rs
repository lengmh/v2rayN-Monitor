use anyhow::{Context, Result, ensure};
use chrono::{DateTime, Datelike, Days, Utc};
use chrono_tz::Tz;
use serde::Deserialize;

pub(crate) const EPOCH: i64 = 621_355_968_000_000_000;
pub(crate) const SECOND: i64 = 10_000_000;
pub const MINUTE: i64 = SECOND * 60;
pub const MAX_TICKS: i64 = 3_155_378_975_999_999_999;

pub fn ticks(at: DateTime<Utc>) -> Result<i64> {
    ensure!(
        (1..=9999).contains(&at.year())
            && at.timestamp_subsec_nanos() < 1_000_000_000
            && at.timestamp_subsec_nanos().is_multiple_of(100),
        "invalid .NET timestamp"
    );
    Ok(EPOCH + at.timestamp() * SECOND + i64::from(at.timestamp_subsec_nanos() / 100))
}

fn instant(ticks: i64) -> Result<DateTime<Utc>> {
    ensure!((0..=MAX_TICKS).contains(&ticks), "invalid ledger timestamp");
    DateTime::from_timestamp(
        (ticks - EPOCH).div_euclid(SECOND),
        (ticks % SECOND) as u32 * 100,
    )
    .context("invalid timestamp")
}

pub fn iso(ticks: i64) -> Result<String> {
    Ok(format!(
        "{}.{:07}+00:00",
        instant(ticks)?.format("%Y-%m-%dT%H:%M:%S"),
        ticks % SECOND
    ))
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Bucket {
    Hour,
    Day,
    Week,
    Month,
    Year,
}

impl Bucket {
    pub fn label(self, zone: Tz, at: i64) -> Result<String> {
        let local = instant(at)?.with_timezone(&zone);
        Ok(match self {
            Self::Hour => local.format("%Y-%m-%dT%H:00%:z").to_string(),
            Self::Day => local.date_naive().to_string(),
            Self::Week => (local.date_naive()
                - Days::new(local.weekday().num_days_from_monday().into()))
            .to_string(),
            Self::Month => format!("{:04}-{:02}", local.year(), local.month()),
            Self::Year => format!("{:04}", local.year()),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn preserves_utc_ticks_and_repeated_dst_hour() {
        assert_eq!(iso(EPOCH - 1).unwrap(), "1969-12-31T23:59:59.9999999+00:00");
        let zone = chrono_tz::America::New_York;
        let at = ticks("2026-11-01T05:30:00Z".parse().unwrap()).unwrap();
        assert_eq!(
            Bucket::Hour.label(zone, at).unwrap(),
            "2026-11-01T01:00-04:00"
        );
        assert_eq!(
            Bucket::Hour.label(zone, at + 60 * MINUTE).unwrap(),
            "2026-11-01T01:00-05:00"
        );
        assert_eq!(Bucket::Week.label(zone, at).unwrap(), "2026-10-26");
    }
}
