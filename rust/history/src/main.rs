use anyhow::{Context, Result, ensure};
use monitor_history::{Query, Reader};
use std::{
    env,
    io::{self, BufRead, Write},
    path::PathBuf,
};

fn main() -> Result<()> {
    let mut args = env::args_os().skip(1);
    let path = PathBuf::from(
        args.next()
            .context("usage: monitor-history <synthetic.db> [--hits]")?,
    );
    let flag = args.next();
    ensure!(
        flag.as_ref().is_none_or(|v| v == "--hits") && args.next().is_none(),
        "unexpected argument"
    );
    let mut reader = Reader::open(&path)?;
    let mut output = io::stdout().lock();
    for line in io::stdin().lock().lines() {
        let query: Query = serde_json::from_str(&line?)?;
        let (response, hits) = reader.query_with_hits(&query)?;
        if flag.is_some() {
            eprintln!("{hits}");
        }
        serde_json::to_writer(&mut output, &response)?;
        writeln!(output)?;
        output.flush()?;
    }
    Ok(())
}
