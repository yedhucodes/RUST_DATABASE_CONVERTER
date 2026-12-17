use crate::import::create;
use anyhow::{bail, ensure, Context, Result};
use calamine::{open_workbook_auto, Data, Reader};
use rusqlite::{params_from_iter, types::Value, Connection};
use std::{
    fs::File,
    io::{BufRead, BufReader},
    path::Path,
};

// Keep COPY values in their original textual form after transport unescaping.
fn field(raw: &str) -> Result<Value> {
    if raw == r"\N" {
        return Ok(Value::Null);
    }
    let mut result = String::new();
    let mut it = raw.chars();
    while let Some(c) = it.next() {
        if c != '\\' {
            result.push(c);
            continue;
        }
        result.push(match it.next() {
            Some('n') => '\n',
            Some('r') => '\r',
            Some('t') => '\t',
            Some('\\') => '\\',
            Some('f') => '\x0c',
            Some('b') => '\x08',
            Some('v') => '\x0b',
            _ => bail!("Unsupported COPY escape"),
        });
    }
    Ok(Value::Text(result))
}
pub fn copy(db: &Connection, p: &Path) -> Result<()> {
    let mut lines = BufReader::new(File::open(p)?).lines();
    db.execute_batch("BEGIN")?;
    while let Some(line) = lines.next() {
        let line = line?;
        if line.trim().is_empty() || line.starts_with("--") {
            continue;
        }
        let (name, cols) = line
            .strip_prefix("COPY ")
            .and_then(|x| x.strip_suffix(") FROM stdin;"))
            .and_then(|x| x.split_once(" ("))
            .context("Expected COPY table (columns) FROM stdin;")?;
        let cols = cols
            .split(',')
            .map(|x| x.trim().to_string())
            .collect::<Vec<_>>();
        for id in name.split('.').chain(cols.iter().map(String::as_str)) {
            ensure!(
                !id.is_empty()
                    && id
                        .bytes()
                        .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'_'),
                "Expected lowercase bare identifiers"
            );
        }
        let mut stmt = db.prepare(&create(db, name, &cols)?)?;
        loop {
            let row = lines.next().context("COPY terminator missing")??;
            if row == r"\." {
                break;
            }
            let data = row.split('\t').map(field).collect::<Result<Vec<_>>>()?;
            stmt.execute(params_from_iter(data))?;
        }
    }
    db.execute_batch("COMMIT")?;
    Ok(())
}
pub fn workbook(db: &Connection, p: &Path) -> Result<()> {
    let mut book = open_workbook_auto(p)?;
    db.execute_batch("BEGIN")?;
    for name in book.sheet_names().to_vec() {
        crate::checkpoint()?;
        ensure!(
            book.worksheet_formula(&name)?.used_cells().next().is_none(),
            "Formula cells in {name}. Supply a values-only workbook."
        );
        let range = book.worksheet_range(&name)?;
        let mut rows = range.rows();
        let cols = rows
            .next()
            .context("Empty sheet")?
            .iter()
            .map(|d| match d {
                Data::String(s) => Ok(s.clone()),
                _ => bail!("Expected text column labels in {name}"),
            })
            .collect::<Result<Vec<_>>>()?;
        let mut stmt = db.prepare(&create(db, &name, &cols)?)?;
        for row in rows {
            let values = row
                .iter()
                .map(|cell| {
                    Ok(match cell {
                        Data::String(s) => Value::Text(s.clone()),
                        Data::Bool(b) => Value::Text(b.to_string()),
                        Data::Int(n) => Value::Integer(*n),
                        Data::Float(x) if x.is_finite() => Value::Real(*x),
                        Data::Empty => Value::Null,
                        _ => bail!("Unsupported date, error or special cell in {name}"),
                    })
                })
                .collect::<Result<Vec<_>>>()?;
            stmt.execute(params_from_iter(values))?;
        }
    }
    db.execute_batch("COMMIT")?;
    Ok(())
}
