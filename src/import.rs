use anyhow::{ensure, Context, Result};
use base64::{engine::general_purpose::STANDARD, Engine};
use rusqlite::{
    hooks::{AuthAction::*, AuthContext, Authorization},
    types::Value,
    Connection,
};
use std::{
    fs::{self, File},
    io::{BufRead, BufReader},
    path::Path,
};

fn quote(s: &str) -> Result<String> {
    ensure!(
        !s.is_empty() && !s.contains('\0') && !s.to_ascii_lowercase().starts_with("sqlite_"),
        "Invalid or reserved identifier"
    );
    Ok(format!("\"{}\"", s.replace('"', "\"\"")))
}
pub(crate) fn create(db: &Connection, name: &str, cols: &[String]) -> Result<String> {
    let name = quote(name)?;
    let names = cols.iter().map(|s| quote(s)).collect::<Result<Vec<_>>>()?;
    db.execute(&format!("CREATE TABLE {name} ({})", names.join(",")), [])?;
    Ok(format!(
        "INSERT INTO {name} VALUES ({})",
        vec!["?"; cols.len()].join(",")
    ))
}
pub fn stage(p: &Path, dir: &Path, kind: &str) -> Result<std::path::PathBuf> {
    let dest = dir.join("import.sqlite");
    let db = Connection::open(&dest)?;
    db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA max_page_count=2097152;")?;
    db.progress_handler(50000, Some(|| crate::checkpoint().is_err()));
    match kind {
        "pgcopy" => crate::sources::copy(&db, p)?,
        "xlsx" | "xls" => crate::sources::workbook(&db, p)?,
        "mysql" | "pgsql" => crate::literals::load(&db, p, kind)?,
        "bac" | "dat" | "bin" => {
            let spec: Vec<(String, usize, String)> =
                serde_json::from_slice(&fs::read(p.with_extension("layout.json"))?)?;
            let mut width = 0;
            for (_, n, t) in &spec {
                ensure!(
                    *n > 0 && *n <= 1048576 && (t == "text" || t == "bytes"),
                    "Invalid layout"
                );
                width += n;
                ensure!(width <= 16 * 1024 * 1024, "Record too large");
            }
            ensure!(
                width > 0 && fs::metadata(p)?.len() % width as u64 == 0,
                "Partial fixed-width record"
            );
            let mut f = BufReader::new(File::open(p)?);
            let mut record = vec![0; width];
            db.execute_batch("BEGIN")?;
            let mut ins = db.prepare(&create(
                &db,
                "Records",
                &spec.iter().map(|x| x.0.clone()).collect::<Vec<_>>(),
            )?)?;
            while !f.fill_buf()?.is_empty() {
                std::io::Read::read_exact(&mut f, &mut record)?;
                let mut i = 0;
                let mut values = Vec::new();
                for (_, n, t) in &spec {
                    let bytes = record[i..i + n].to_vec();
                    i += n;
                    values.push(if t == "text" {
                        Value::Text(String::from_utf8(bytes)?)
                    } else {
                        Value::Blob(bytes)
                    });
                }
                ins.execute(rusqlite::params_from_iter(values))?;
            }
            db.execute_batch("COMMIT")?;
        }
        "sql" => {
            ensure!(
                fs::metadata(p)?.len() <= 128 * 1024 * 1024,
                "SQL dump exceeds 128 MiB"
            );
            let sql = fs::read_to_string(p)?;
            ensure!(!sql.contains('\0'), "NUL in SQL dump");
            db.authorizer(Some(|ctx: AuthContext<'_>| match ctx.action {
                CreateTable { .. }
                | CreateIndex { .. }
                | Insert { .. }
                | Transaction { .. }
                | Read { .. }
                | Select
                | Update {
                    table_name: "sqlite_master",
                    ..
                }
                | Pragma {
                    pragma_name: "foreign_keys",
                    ..
                } => Authorization::Allow,
                _ => Authorization::Deny,
            }));
            let mut steps = 0;
            db.progress_handler(
                10000,
                Some(move || {
                    steps += 1;
                    steps > 50000 || crate::checkpoint().is_err()
                }),
            );
            db.execute_batch(&sql)
                .context("Only restricted SQLite dump syntax is supported")?;
            ensure!(db.is_autocommit(), "Incomplete SQL transaction");
        }
        "bridge" => {
            db.execute_batch("BEGIN")?;
            let mut lines = BufReader::new(File::open(p)?).lines();
            while let Some(header) = lines.next() {
                let mut h: Vec<String> = serde_json::from_str(&header?)?;
                ensure!(h.len() > 1, "Bad table header");
                let name = h.remove(0);
                let mut ins = db.prepare(&create(&db, &name, &h)?)?;
                loop {
                    let line = lines.next().context("Incomplete driver stream")??;
                    if line == "end" {
                        break;
                    }
                    let fields: Vec<Option<String>> = serde_json::from_str(&line)?;
                    let values = fields
                        .into_iter()
                        .map(|f| {
                            Ok(match f {
                                None => Value::Null,
                                Some(s) if s.starts_with('B') => {
                                    Value::Blob(STANDARD.decode(&s[1..])?)
                                }
                                Some(s) => Value::Text(
                                    s.strip_prefix('T').context("Unknown driver tag")?.into(),
                                ),
                            })
                        })
                        .collect::<Result<Vec<_>>>()?;
                    ins.execute(rusqlite::params_from_iter(values))?;
                }
            }
            db.execute_batch("COMMIT")?;
        }
        _ => {
            let delimiter = match kind {
                "tsv" => b'\t',
                "psv" => b'|',
                _ => b',',
            };
            validate_delimited(p, delimiter)?;
            let mut reader = csv::ReaderBuilder::new()
                .delimiter(delimiter)
                .from_path(p)?;
            let cols = reader
                .headers()?
                .iter()
                .map(String::from)
                .collect::<Vec<_>>();
            db.execute_batch("BEGIN")?;
            let mut ins = db.prepare(&create(&db, "Data", &cols)?)?;
            for record in reader.records() {
                ins.execute(rusqlite::params_from_iter(record?.iter()))?;
            }
            db.execute_batch("COMMIT")?;
        }
    }
    Ok(dest)
}

// Reject records the permissive CSV reader could silently repair or skip.
fn validate_delimited(path: &Path, sep: u8) -> Result<()> {
    use std::io::Read;
    let mut r = BufReader::new(File::open(path)?);
    if r.fill_buf()?.starts_with(&[239, 187, 191]) {
        r.consume(3)
    }
    let (mut quoted, mut closed, mut start, mut content, mut cr) =
        (false, false, true, false, false);
    for (i, b) in r.bytes().enumerate() {
        if i % 131072 == 0 {
            crate::checkpoint()?;
        }
        let c = b?;
        if cr {
            cr = false;
            if c == b'\n' {
                continue;
            }
        }
        if quoted {
            if c == b'"' {
                quoted = false;
                closed = true;
            }
            continue;
        }
        if c == b'\n' || c == b'\r' {
            ensure!(content, "Blank record near byte {i}. Quote empty fields.");
            cr = c == b'\r';
            content = false;
            start = true;
            closed = false;
            continue;
        }
        content = true;
        if c == sep {
            start = true;
            closed = false;
            continue;
        }
        if c == b'"' {
            ensure!(start || closed, "Unexpected quote near byte {i}");
            quoted = true;
            closed = false;
        } else {
            ensure!(!closed, "Trailing data after quote near byte {i}");
        }
        start = false;
    }
    ensure!(!quoted, "Unterminated quoted field");
    Ok(())
}
