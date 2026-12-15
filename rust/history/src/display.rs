use anyhow::{Result, ensure};
use num_bigint::BigUint;
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashSet;

// Match ProviderDecimal's 96-bit coefficient and 28 decimal places, while
// allowing the *sum* to grow beyond both that bound and u128.
fn rate_units(value: &str) -> Result<BigUint> {
    let (whole, fraction) = value.split_once('.').unwrap_or((value, ""));
    ensure!(
        !value.is_empty()
            && value != "."
            && whole
                .bytes()
                .chain(fraction.bytes())
                .all(|c| c.is_ascii_digit()),
        "invalid multiplier"
    );
    let whole = whole.trim_start_matches('0');
    let fraction = fraction.trim_end_matches('0');
    ensure!(
        fraction.len() <= 28 && whole.len() + fraction.len() <= 29,
        "invalid multiplier precision"
    );
    let coefficient: u128 = format!("0{whole}{fraction}").parse()?;
    ensure!(coefficient < 1u128 << 96, "multiplier coefficient overflow");
    Ok(BigUint::from(coefficient) * 10u128.pow(28 - fraction.len() as u32))
}

fn decimal(units: &BigUint) -> String {
    let mut digits = format!("{units:029}");
    digits.insert(digits.len() - 28, '.');
    digits
        .trim_end_matches('0')
        .trim_end_matches('.')
        .to_string()
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct Snapshot {
    pub original_name: Option<String>,
    pub group_label: Option<String>,
    rate: Option<String>,
    #[serde(skip)]
    units: Option<BigUint>,
}

impl Snapshot {
    pub fn parse(text: &str) -> Result<Self> {
        let mut value: Self = serde_json::from_str(text)?;
        value.units = value.rate.as_deref().map(rate_units).transpose()?;
        Ok(value)
    }

    pub fn historical(basis: &str, name: &str, tag: Option<&str>) -> Option<Self> {
        if !matches!(basis, "actual_member" | "probe_urltest_member") {
            return None;
        }
        let (group, saved) = name.strip_prefix('【')?.split_once("】 ")?;
        let (prefix, tagged) = tag?.split_once("-proxy-")?;
        if group.is_empty() || prefix.is_empty() || !prefix.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        let member = tagged.strip_prefix(group)?.strip_prefix('-')?;
        let (index, original) = member.split_once('-')?;
        let ordinal: i32 = index.parse().ok()?;
        if ordinal <= 0
            || ordinal.to_string() != index
            || original.is_empty()
            || (saved != member && saved != original)
        {
            return None;
        }
        Some(Self {
            original_name: Some(original.into()),
            group_label: Some(group.into()),
            ..Self::default()
        })
    }

    pub fn estimate(&self, bytes: u128) -> Option<BigUint> {
        self.units.as_ref().map(|rate| rate * bytes)
    }
}

#[derive(Default)]
pub(crate) struct Display {
    seen: bool,
    name: Option<String>,
    rate: Option<String>,
    groups: HashSet<String>,
    covered: u128,
    unknown: u128,
    units: Option<BigUint>,
}

impl Display {
    fn observe(&mut self, name: &Option<String>, rate: &Option<String>) {
        if !self.seen {
            self.name = name.clone();
            self.rate = rate.clone();
            self.seen = true;
        } else {
            if &self.name != name {
                self.name = None;
            }
            if &self.rate != rate {
                self.rate = None;
            }
        }
    }

    pub fn merge(&mut self, state: &crate::summary::State) {
        if state.seen {
            self.observe(&state.name, &state.rate);
            if state.mixed_name {
                self.name = None;
            }
            if state.mixed_rate {
                self.rate = None;
            }
        }
        self.groups.extend(state.groups.iter().cloned());
        self.covered += state.covered;
        self.unknown += state.unknown;
        if state.has_estimate {
            *self.units.get_or_insert_default() += &state.units;
        }
    }

    pub fn add(&mut self, snapshot: &Snapshot, bytes: u128, estimate: Option<&BigUint>) {
        self.observe(&snapshot.original_name, &snapshot.rate);
        if let Some(group) = &snapshot.group_label
            && !self.groups.contains(group)
        {
            self.groups.insert(group.clone());
        }
        if let Some(units) = estimate {
            *self.units.get_or_insert_default() += units;
            self.covered += bytes;
        } else {
            self.unknown += bytes;
        }
    }

    pub fn output(&self, merge: Option<&str>) -> Value {
        let mut groups: Vec<_> = self.groups.iter().collect();
        groups.sort_by(|a, b| a.encode_utf16().cmp(b.encode_utf16()));
        let status = if self.units.is_none() {
            "unknown"
        } else if self.unknown != 0 {
            "partial"
        } else if self.rate.is_some() {
            "known"
        } else {
            "mixed"
        };
        json!({"OriginalName": self.name, "Groups": groups, "MergeKey": merge,
            "Rate": if self.unknown == 0 { self.rate.as_deref() } else { None },
            "RateStatus":status, "EstimatedBilledBytes":self.units.as_ref().map(decimal),
            "EstimateCoveredBytes":self.covered.to_string(), "EstimateUnknownBytes":self.unknown.to_string()})
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decimal_round_trip_and_bounds() {
        for (input, output) in [
            ("0", "0"),
            (".5", "0.5"),
            ("001.2500", "1.25"),
            (
                "0.0000000000000000000000000001",
                "0.0000000000000000000000000001",
            ),
            (
                "79228162514264337593543950335",
                "79228162514264337593543950335",
            ),
        ] {
            assert_eq!(decimal(&rate_units(input).unwrap()), output);
        }
        for bad in [
            "",
            ".",
            "1.2.3",
            "1e-2",
            "-1",
            "79228162514264337593543950336",
            "0.00000000000000000000000000001",
        ] {
            assert!(rate_units(bad).is_err());
        }
        assert_eq!(
            decimal(&(rate_units("1.25").unwrap() * 9_007_199_254_740_997u64)),
            "11258999068426246.25"
        );
    }

    #[test]
    fn old_group_names_require_the_original_tag() {
        assert!(Snapshot::historical("actual_member", "【G】 X", Some("1-proxy-G-1-X")).is_some());
        assert!(Snapshot::historical("actual_member", "【G】 X", Some("1-proxy-H-1-X")).is_none());
        assert!(Snapshot::historical("actual_member", "【G】 X", Some("1-proxy-G-01-X")).is_none());
    }
}
