use anyhow::{Context, Result, ensure};
use monitor_history::{Query, Reader};
use serde::{Deserialize, Serialize};
use std::{
    env,
    io::{self, BufRead, Write},
    path::PathBuf,
};

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Request {
    id: u64,
    query: Query,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct Reply {
    id: u64,
    history: serde_json::Value,
}

// One client, one outstanding request. A truncated or invalid frame terminates
// this reader, so the next request cannot consume bytes from a previous one.
fn serve(mut reader: Reader, mut input: impl BufRead, mut output: impl Write) -> Result<()> {
    while !input.fill_buf()?.is_empty() {
        let mut header = [0; 4];
        input.read_exact(&mut header)?;
        let len = u32::from_le_bytes(header) as usize;
        ensure!((1..=1024 * 1024).contains(&len), "invalid request length");
        let mut bytes = vec![0; len];
        input.read_exact(&mut bytes)?;
        let Request { id, query } = serde_json::from_slice(&bytes)?;
        let reply = serde_json::to_vec(&Reply {
            id,
            history: reader.query(&query)?,
        })?;
        ensure!(reply.len() <= 16 * 1024 * 1024, "response too large");
        output.write_all(&(reply.len() as u32).to_le_bytes())?;
        output.write_all(&reply)?;
        output.flush()?;
    }
    Ok(())
}

fn main() -> Result<()> {
    let mut args = env::args_os().skip(1);
    let path = PathBuf::from(
        args.next()
            .context("usage: monitor-history <history.db> [--hits|--server-v1]")?,
    );
    let flag = args.next();
    ensure!(args.next().is_none(), "unexpected argument");
    if flag.as_ref().is_some_and(|v| v == "--server-v1") {
        return Reader::open(&path)
            .and_then(|reader| serve(reader, io::stdin().lock(), io::stdout().lock()))
            .map_err(|_| anyhow::anyhow!("history reader failed"));
    }
    ensure!(
        flag.as_ref().is_none_or(|v| v == "--hits"),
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
