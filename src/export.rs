use anyhow::{ensure, Context, Result};
use base64::{engine::general_purpose::STANDARD, Engine};
use calamine::{open_workbook, Data, Reader, Xlsx};
use rusqlite::{types::ValueRef, Connection};
use rust_xlsxwriter::Workbook;
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::{
    fs::File,
    io::{BufRead, BufReader, BufWriter, Write},
    path::Path,
};

pub fn encode(v: ValueRef) -> (char, String) {
    match v {
        ValueRef::Null => ('N', r"\N".into()),
        ValueRef::Integer(i) => ('I', i.to_string()),
        ValueRef::Real(f) => ('R', f.to_string()),
        ValueRef::Blob(b) => ('B', format!("\\B{}", STANDARD.encode(b))),
        ValueRef::Text(b) => {
            if let Ok(s) = std::str::from_utf8(b) {
                if s.is_empty() {
                    return ('T', r"\E".into());
                }
                if !s
                    .chars()
                    .any(|c| c.is_control() || matches!(c, '\u{fffe}' | '\u{ffff}'))
                {
                    return (
                        'T',
                        if s.starts_with('\\')
                            || s.trim_start()
                                .starts_with(['=', '+', '-', '@', '＝', '＋', '－', '＠'])
                        {
                            format!("\\{}", s)
                        } else {
                            s.into()
                        },
                    );
                }
            }
            ('T', format!("\\X{}", STANDARD.encode(b)))
        }
    }
}

fn row_hash(hash: &mut Sha256, tags: &str, fields: &[String]) -> Result<()> {
    ensure!(tags.len() == fields.len(), "Column count mismatch");
    hash.update(tags.as_bytes());
    for s in fields {
        hash.update((s.len() as u64).to_le_bytes());
        hash.update(s.as_bytes())
    }
    Ok(())
}

fn verify(
    mut original: Option<&mut rusqlite::Rows>,
    headers: &[String],
    path: &Path,
    map: &Path,
    xlsx: bool,
    expected: &str,
    count: u64,
) -> Result<()> {
    let mut types = BufReader::new(File::open(map)?).lines();
    let mut h = Sha256::new();
    let mut n = 0u64;
    let mut check = |fields: Vec<String>| -> Result<()> {
        if n.is_multiple_of(2048) {
            crate::checkpoint()?;
        }
        let tags = types.next().context("Missing type map row")??;
        row_hash(&mut h, &tags, &fields)?;
        if let Some(rows) = original.as_mut() {
            ensure!(fields.len() == headers.len(), "Column count mismatch");
            let row = if n == 0 {
                None
            } else {
                Some(rows.next()?.context("Extra record")?)
            };
            for (i, (tag, s)) in tags.bytes().zip(&fields).enumerate() {
                let source = if let Some(r) = row {
                    r.get_ref(i)?
                } else {
                    ValueRef::Text(headers[i].as_bytes())
                };
                let equal = match (tag, source) {
                    (b'N', ValueRef::Null) => s == r"\N",
                    (b'I', ValueRef::Integer(v)) => s.parse::<i64>()? == v,
                    (b'R', ValueRef::Real(v)) => s.parse::<f64>()?.to_bits() == v.to_bits(),
                    (b'B', ValueRef::Blob(v)) => {
                        STANDARD.decode(s.strip_prefix(r"\B").context("Blob tag")?)? == v
                    }
                    (b'T' | b'H', ValueRef::Text(v)) if (tag == b'H') == (n == 0) => {
                        if s == r"\E" {
                            v.is_empty()
                        } else if let Some(x) = s.strip_prefix(r"\X") {
                            STANDARD.decode(x)? == v
                        } else {
                            s.strip_prefix('\\').unwrap_or(s).as_bytes() == v
                        }
                    }
                    _ => false,
                };
                ensure!(
                    equal,
                    "Typed comparison failed at record {n}, column {}",
                    i + 1
                );
            }
        }
        n += 1;
        Ok(())
    };
    if xlsx {
        let mut book: Xlsx<_> = open_workbook(path)?;
        let names = book.sheet_names().to_vec();
        ensure!(!names.is_empty(), "Missing worksheets");
        for (idx, name) in names.iter().enumerate() {
            let range = book.worksheet_range(name)?;
            ensure!(range.height() > 0, "Empty worksheet");
            for (j, row) in range.rows().enumerate() {
                if idx > 0 && j == 0 {
                    ensure!(
                        row.len() == headers.len()
                            && row.iter().zip(headers).all(|(cell, s)| cell
                                == &Data::String(encode(ValueRef::Text(s.as_bytes())).1)),
                        "Repeated worksheet header mismatch"
                    );
                    continue;
                }
                check(
                    row.iter()
                        .map(|cell| match cell {
                            Data::String(s) => Ok(s.clone()),
                            _ => anyhow::bail!("Unexpected Excel cell type"),
                        })
                        .collect::<Result<_>>()?,
                )?;
            }
        }
    } else {
        for record in csv::ReaderBuilder::new()
            .has_headers(false)
            .from_path(path)?
            .records()
        {
            check(record?.iter().map(String::from).collect())?;
        }
    }
    if let Some(rows) = original {
        ensure!(rows.next()?.is_none(), "Missing record");
    }
    ensure!(n == count && types.next().is_none(), "Row count mismatch");
    ensure!(
        format!("{:x}", h.finalize()) == expected,
        "Read-back mismatch in {}",
        path.display()
    );
    Ok(())
}

pub fn table(db: &Connection, name: &str, dir: &Path, id: usize, xlsx: bool) -> Result<Value> {
    let file = format!("table_{id:04}.{}", if xlsx { "xlsx" } else { "csv" });
    let path = dir.join(&file);
    let map = dir.join(format!("table_{id:04}.types"));
    let mut tags_out = BufWriter::new(File::create(&map)?);
    let mut stmt = db.prepare(&format!(
        "SELECT * FROM main.\"{}\"",
        name.replace('"', "\"\"")
    ))?;
    let cols = stmt
        .column_names()
        .into_iter()
        .map(String::from)
        .collect::<Vec<_>>();
    let width = cols.len();
    let mut rows = stmt.query([])?;
    let mut book = Workbook::new();
    let mut sheets = 0usize;
    let mut sheet_row = 0usize;
    let header = cols
        .iter()
        .map(|s| encode(ValueRef::Text(s.as_bytes())).1)
        .collect::<Vec<_>>();
    let header_size = header.iter().map(String::len).sum::<usize>();
    let mut csv = if xlsx {
        None
    } else {
        Some(csv::Writer::from_path(&path)?)
    };
    let mut hash = Sha256::new();
    let mut n = 0u64;
    let mut bytes = 0usize;
    loop {
        let (tags, fields): (String, Vec<String>) = if n == 0 {
            (
                "H".repeat(width),
                cols.iter()
                    .map(|s| encode(ValueRef::Text(s.as_bytes())).1)
                    .collect(),
            )
        } else if let Some(row) = rows.next()? {
            (0..width)
                .map(|i| Ok(encode(row.get_ref(i)?)))
                .collect::<Result<Vec<_>>>()?
                .into_iter()
                .unzip()
        } else {
            break;
        };
        row_hash(&mut hash, &tags, &fields)?;
        if n.is_multiple_of(2048) {
            crate::checkpoint()?;
        }
        if n > 0 && n.is_multiple_of(100000) {
            println!("{n} rows written");
        }
        writeln!(tags_out, "{tags}")?;
        if let Some(ref mut w) = csv {
            w.write_record(&fields)?
        }
        if xlsx {
            let size = fields.iter().map(String::len).sum::<usize>();
            if size + if n == 0 { 0 } else { header_size } > 64 * 1024 * 1024
                || fields
                    .iter()
                    .any(|s| s.len() > 32767 && s.encode_utf16().count() > 32767)
            {
                return Ok(json!({"retry_csv":true}));
            }
            if n == 0 || (sheet_row + 1) * width > 1_000_000 || bytes + size > 64 * 1024 * 1024 {
                sheets += 1;
                let w = book.add_worksheet_with_constant_memory();
                w.set_name(if sheets == 1 {
                    "Data".to_owned()
                } else {
                    format!("Data_{sheets}")
                })?;
                sheet_row = 0;
                bytes = 0;
                if n != 0 {
                    for (j, s) in header.iter().enumerate() {
                        w.write_string(0, j as u16, s)?;
                    }
                    sheet_row = 1;
                    bytes = header_size;
                }
            }
            ensure!(
                bytes + size <= 64 * 1024 * 1024,
                "Record too large for Excel verification"
            );
            let w = book.worksheet_from_index(sheets - 1)?;
            for (j, s) in fields.iter().enumerate() {
                ensure!(
                    s.encode_utf16().count() <= 32767,
                    "Excel cell too long. Choose CSV."
                );
                w.write_string(sheet_row as u32, j as u16, s)?;
            }
            bytes += size;
            sheet_row += 1;
        }
        n += 1;
    }
    tags_out.flush()?;
    drop(tags_out);
    if let Some(mut w) = csv {
        w.flush()?
    } else {
        book.save(&path)?
    }
    let digest = format!("{:x}", hash.finalize());
    drop(rows);
    let mut second = stmt.query([])?;
    verify(Some(&mut second), &cols, &path, &map, xlsx, &digest, n)?;
    println!("  {file}   {} rows verified", n - 1);
    Ok(
        json!({"table":name,"file":file,"columns":cols,"rows":n-1,"worksheets":sheets,"typed_sha256":digest,"types":map.file_name().unwrap().to_str()}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_changed_value() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let p = dir.path().join("out.csv");
        let t = dir.path().join("out.types");
        std::fs::write(&t, "H\nI\n")?;
        let mut h = Sha256::new();
        row_hash(&mut h, "H", &["id".into()])?;
        row_hash(&mut h, "I", &["100".into()])?;
        let expected = format!("{:x}", h.finalize());
        std::fs::write(&p, "id\n100\n")?;
        verify(None, &[], &p, &t, false, &expected, 2)?;
        std::fs::write(&p, "id\n101\n")?;
        assert!(verify(None, &[], &p, &t, false, &expected, 2).is_err());
        Ok(())
    }
}
