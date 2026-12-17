mod archive;
mod audit;
mod category;
mod export;
mod import;
mod input;
mod literals;
mod sources;
use anyhow::{ensure, Context, Result};
use rusqlite::{Connection, OpenFlags};
use std::{
    env, fs,
    io::{self, Write},
    path::PathBuf,
};

fn checkpoint() -> Result<()> {
    ensure!(
        !env::var_os("DATABRIDGE_STOP").is_some_and(|p| PathBuf::from(p).exists()),
        "Cancelled"
    );
    Ok(())
}
fn ask(label: &str) -> Result<String> {
    print!("{label}");
    io::stdout().flush()?;
    let mut s = String::new();
    io::stdin().read_line(&mut s)?;
    Ok(s.trim().trim_matches('"').to_owned())
}
fn run(args: Vec<String>) -> Result<()> {
    println!("DataBridge 0.5   |   Data to CSV or Excel");
    if args.len() == 2 && args[0] == "--verify" {
        return audit::check(std::path::Path::new(&args[1]));
    }
    let path = PathBuf::from(match args.first() {
        Some(p) => p.clone(),
        None => ask("Drop a database here and press Enter: ")?,
    });
    let fmt = match args.get(1) {
        Some(s) => s.clone(),
        None => ask("Format [csv / xlsx, default csv]: ")?,
    }
    .to_lowercase();
    ensure!(
        args.len() <= 4 && matches!(fmt.as_str(), "" | "csv" | "xlsx" | "inspect"),
        "Usage: databridge INPUT csv|xlsx [NEW_FOLDER]"
    );
    let path = path.canonicalize()?;
    let out = args.get(2).map(PathBuf::from).unwrap_or_else(|| {
        let mut s = path.as_os_str().to_owned();
        s.push(if fmt == "xlsx" {
            ".excel-export"
        } else {
            ".csv-export"
        });
        s.into()
    });
    ensure!(
        !out.try_exists()?,
        "Destination already exists. Choose a new folder."
    );
    checkpoint()?;
    let scratch = tempfile::tempdir()?;
    let ext = path
        .extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_lowercase();
    let layout = path.with_extension("layout.json");
    let fixed = matches!(ext.as_str(), "bac" | "dat" | "bin") && layout.is_file();
    let staged = fixed
        || matches!(
            ext.as_str(),
            "sql"
                | "csv"
                | "tsv"
                | "psv"
                | "mysql"
                | "pgsql"
                | "pgcopy"
                | "xlsx"
                | "xls"
                | "bridge"
        );
    let source = if matches!(ext.as_str(), "7z" | "rar" | "tar" | "gz") {
        archive::extract(&path, scratch.path())?
    } else if staged {
        import::stage(&path, scratch.path(), &ext)?
    } else {
        input::prepare(&path, scratch.path())?
    };
    let db = Connection::open_with_flags(source, OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    db.progress_handler(50000, Some(|| checkpoint().is_err()));
    db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; BEGIN;")?;
    println!("Checking database integrity...");
    let status: String = db.query_row("PRAGMA integrity_check", [], |r| r.get(0))?;
    ensure!(status == "ok", "Integrity check failed: {status}");
    let mut stmt=db.prepare("SELECT name,type FROM pragma_table_list WHERE schema='main' AND substr(name,1,7)!='sqlite_' AND type!='view' ORDER BY name")?;
    let tables = stmt
        .query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    ensure!(!tables.is_empty(), "No user tables");
    ensure!(
        tables.iter().all(|(_, kind)| kind == "table"),
        "Virtual or shadow tables unsupported"
    );
    let profile: std::collections::BTreeMap<String, String> =
        match env::var_os("DATABRIDGE_PROFILE") {
            Some(path) => serde_json::from_slice(&fs::read(path)?)?,
            None => Default::default(),
        };
    ensure!(
        profile
            .values()
            .all(|g| category::GROUPS.contains(&g.as_str())),
        "Unknown category in local profile"
    );
    let classify = |name: &str| {
        profile
            .get(name)
            .map(String::as_str)
            .unwrap_or_else(|| category::guess(name))
    };
    if fmt == "inspect" {
        let mut preview = vec![];
        for (name, _) in &tables {
            let mut q = db.prepare(&format!(
                "SELECT * FROM main.\"{}\" LIMIT 8",
                name.replace('"', "\"\"")
            ))?;
            let cols = q
                .column_names()
                .into_iter()
                .map(String::from)
                .collect::<Vec<_>>();
            let mut rows = q.query([])?;
            let mut sample = vec![];
            while let Some(row) = rows.next()? {
                sample.push(
                    (0..cols.len())
                        .map(|i| {
                            Ok(export::encode(row.get_ref(i)?)
                                .1
                                .chars()
                                .take(120)
                                .collect::<String>())
                        })
                        .collect::<Result<Vec<_>>>()?,
                );
            }
            preview.push(serde_json::json!({"name":name,"category":classify(name),"groups":category::GROUPS,"columns":cols,"rows":sample}));
        }
        println!("PREVIEW {}", serde_json::to_string(&preview)?);
        return Ok(());
    }
    let grouped = env::var_os("DB_GUI").is_some();
    let mut overrides = std::collections::BTreeMap::<String, String>::new();
    let selected: Vec<String> = if let Some(file) = args.get(3) {
        let bytes = fs::read(file)?;
        if grouped && bytes.first() == Some(&b'{') {
            overrides = serde_json::from_slice(&bytes)?;
            overrides.keys().cloned().collect()
        } else {
            serde_json::from_slice(&bytes)?
        }
    } else {
        tables.iter().map(|t| t.0.clone()).collect()
    };
    ensure!(
        !selected.is_empty() && selected.iter().all(|s| tables.iter().any(|t| &t.0 == s)),
        "Invalid selection. Inspect again."
    );
    let stage = tempfile::tempdir_in(
        out.parent()
            .filter(|p| !p.as_os_str().is_empty())
            .unwrap_or(std::path::Path::new(".")),
    )?;
    let mut report = vec![];
    for (i, (name, _)) in tables.iter().enumerate() {
        if !selected.contains(name) {
            continue;
        }
        println!("[{}/{}] {:?}", i + 1, tables.len(), name);
        let write = |xlsx| {
            export::table(&db, name, stage.path(), i + 1, xlsx)
                .with_context(|| format!("Table {name:?}"))
        };
        let mut record = write(fmt == "xlsx")?;
        if record["retry_csv"] == true {
            println!("Excel size limit in {name:?}. Saving the complete table as CSV.");
            record = write(false)?;
            record["fallback"] = "Excel size limit".into();
        }
        if grouped {
            let group = overrides
                .get(name)
                .map(String::as_str)
                .unwrap_or_else(|| classify(name));
            category::organize(stage.path(), &mut record, group, i + 1)?;
        }
        report.push(record);
    }
    if grouped {
        category::index(stage.path(), &report)?;
    }
    let count = report.iter().filter(|r| r["fallback"].is_string()).count();
    if count > 0 {
        println!("{count} table(s) saved as CSV because of Excel limits.");
    }
    fs::write(
        stage.path().join("verification.json"),
        serde_json::to_vec_pretty(
            &serde_json::json!({"status":"typed read-back matched","source":if staged{ext.as_str()}else{"SQLite"},"scope":if staged{"staged records only, original import unverified"}else{"selected SQLite rows"},"version":5,"tables":report}),
        )?,
    )?;
    checkpoint()?;
    audit::seal(stage.path())?;
    fs::rename(stage.path(), &out)?;
    println!("Export saved in {}", out.display());
    Ok(())
}
fn main() {
    let args = env::args().skip(1).collect::<Vec<_>>();
    let interactive = args.len() < 2;
    let result = run(args);
    if let Err(e) = &result {
        eprintln!("FAILED: {e:#}")
    }
    if interactive {
        let _ = ask("Press Enter to close.");
    }
    if result.is_err() {
        std::process::exit(1)
    }
}
