use anyhow::{ensure, Context, Result};
use std::{
    fs::File,
    io::{Read, Write},
    path::{Path, PathBuf},
};
use zeroize::Zeroizing;
use zip::ZipArchive;

fn signature(path: &Path) -> Result<[u8; 16]> {
    let mut bytes = [0; 16];
    File::open(path)?
        .read_exact(&mut bytes)
        .context("Input too short")?;
    Ok(bytes)
}

pub fn prepare(path: &Path, scratch: &Path) -> Result<PathBuf> {
    unlock(path, scratch, || {
        if std::env::var_os("DB_GUI").is_some() {
            let mut s = String::new();
            std::io::stdin().read_line(&mut s)?;
            return Ok(s.trim_end_matches(['\r', '\n']).into());
        }
        Ok(rpassword::prompt_password("ZIP password (hidden): ")?)
    })
}
fn unlock(
    path: &Path,
    scratch: &Path,
    password: impl FnOnce() -> Result<String>,
) -> Result<PathBuf> {
    let sig = signature(path)?;
    if &sig == b"SQLite format 3\0" {
        return Ok(path.into());
    }
    ensure!(
        sig.starts_with(b"PK\x03\x04"),
        "Unsupported input. Expected SQLite or a ZIP containing one SQLite database."
    );
    let mut archive = ZipArchive::new(File::open(path)?)?;
    let mut selected = None;
    for i in 0..archive.len() {
        let item = archive.by_index_raw(i)?;
        if item.is_dir() {
            continue;
        }
        ensure!(selected.is_none(),"ZIP must contain exactly one standalone database. Multiple entries or journal files found.");
        ensure!(
            item.enclosed_name().is_some() && !item.is_symlink(),
            "Unsafe archive entry"
        );
        ensure!(
            item.size() <= 4_294_967_296,
            "ZIP entry exceeds 4 GiB limit"
        );
        selected = Some((i, item.encrypted(), item.size()));
    }
    let (i, locked, size) = selected.context("Empty ZIP")?;
    let mut entry = if locked {
        let secret = Zeroizing::new(password()?);
        archive
            .by_index_decrypt(i, secret.as_bytes())
            .context("Cannot unlock ZIP")?
    } else {
        archive.by_index(i)?
    };
    let out = scratch.join("source.sqlite");
    let mut dest = File::create_new(&out)?;
    let n = std::io::copy(&mut entry.by_ref().take(size + 1), &mut dest)?;
    ensure!(n == size, "ZIP length mismatch");
    dest.flush()?;
    drop(dest);
    ensure!(
        &signature(&out)? == b"SQLite format 3\0",
        "Archive member is not SQLite"
    );
    Ok(out)
}

#[test]
fn encrypted_zip() -> Result<()> {
    use zip::{write::SimpleFileOptions, AesMode, ZipWriter};
    let d = tempfile::tempdir()?;
    let db = d.path().join("fixture.db");
    rusqlite::Connection::open(&db)?
        .execute_batch("CREATE TABLE t(v); INSERT INTO t VALUES(42);")?;
    let bytes = std::fs::read(db)?;
    for mode in [AesMode::Aes128, AesMode::Aes192, AesMode::Aes256] {
        let path = d.path().join("protected.zip");
        let mut zip = ZipWriter::new(File::create(&path)?);
        zip.start_file(
            "folder/data.db",
            SimpleFileOptions::default().with_aes_encryption(mode, "test-secret"),
        )?;
        zip.write_all(&bytes)?;
        zip.finish()?;
        let dest = tempfile::tempdir()?;
        assert!(unlock(&path, dest.path(), || Ok("wrong".into())).is_err());
        let good = tempfile::tempdir()?;
        assert_eq!(
            std::fs::read(unlock(&path, good.path(), || Ok("test-secret".into()))?)?,
            bytes
        );
    }
    Ok(())
}
