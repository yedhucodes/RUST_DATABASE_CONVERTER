use anyhow::{ensure, Context, Result};
use std::{
    fs::File,
    io::Read,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Command, Stdio},
};
pub fn extract(path: &Path, dir: &Path) -> Result<PathBuf> {
    let exe = Path::new(r"C:\Program Files\7-Zip\7z.exe");
    ensure!(
        exe.exists(),
        "Install 64-bit 7-Zip in Program Files for this archive"
    );
    let command = |op: &str| {
        let mut c = Command::new(exe);
        c.creation_flags(0x08000000)
            .stdin(Stdio::null())
            .stderr(Stdio::null())
            .args([op, "-y", "-bd"]);
        c
    };
    let list = command("l")
        .args(["-slt", "-ba", "--"])
        .arg(path)
        .output()?;
    ensure!(
        list.status.success(),
        "Cannot list archive. Use a single unencrypted SQLite file."
    );
    let listing = String::from_utf8_lossy(&list.stdout);
    ensure!(
        listing.lines().filter(|l| l.starts_with("Path = ")).count() == 1
            && !listing.contains("Encrypted = +"),
        "Expected one unencrypted member"
    );
    let size = listing
        .lines()
        .find_map(|l| l.strip_prefix("Size = "))
        .context("Size missing")?
        .parse::<u64>()?;
    ensure!(size <= 4294967296, "Archive member exceeds 4 GiB");
    let out = dir.join("database");
    let mut f = File::create_new(&out)?;
    let mut child = command("x")
        .args(["-so", "--"])
        .arg(path)
        .stdout(Stdio::piped())
        .spawn()?;
    let result = std::io::copy(&mut child.stdout.take().unwrap().take(size + 1), &mut f);
    if !matches!(result,Ok(n) if n==size) {
        let _ = child.kill();
    }
    let status = child.wait()?;
    ensure!(
        result? == size && status.success(),
        "Archive extraction failed"
    );
    drop(f);
    let mut sig = [0; 16];
    File::open(&out)?.read_exact(&mut sig)?;
    ensure!(
        &sig == b"SQLite format 3\0",
        "Expected SQLite inside archive"
    );
    Ok(out)
}
