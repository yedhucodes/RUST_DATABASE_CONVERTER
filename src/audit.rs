use anyhow::{ensure, Context, Result};
use sha2::{Digest, Sha256};
use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::Read,
    path::Path,
};

fn inventory(dir: &Path) -> Result<BTreeMap<String, String>> {
    let mut result = BTreeMap::new();
    let mut files = vec![];
    for entry in fs::read_dir(dir)? {
        let item = entry?;
        if item.file_type()?.is_dir() {
            let folder = item
                .file_name()
                .into_string()
                .map_err(|_| anyhow::anyhow!("Invalid folder name"))?;
            ensure!(
                folder == "Metadata" || crate::category::GROUPS.contains(&folder.as_str()),
                "Unexpected directory"
            );
            for sub in fs::read_dir(item.path())? {
                files.push(sub?)
            }
        } else {
            files.push(item)
        }
    }
    for item in files {
        ensure!(item.file_type()?.is_file(), "Unexpected directory or link");
        let name = item
            .path()
            .strip_prefix(dir)?
            .to_str()
            .context("Invalid filename")?
            .replace('\\', "/");
        if name == "checksums.json" {
            continue;
        }
        let mut f = File::open(item.path())?;
        let mut h = Sha256::new();
        let mut buf = vec![0; 131072];
        loop {
            crate::checkpoint()?;
            let n = f.read(&mut buf)?;
            if n == 0 {
                break;
            }
            h.update(&buf[..n]);
        }
        result.insert(name, format!("{:x}", h.finalize()));
    }
    ensure!(
        result.contains_key("verification.json") && result.len() >= 3,
        "Incomplete export"
    );
    Ok(result)
}
pub fn seal(dir: &Path) -> Result<()> {
    fs::write(
        dir.join("checksums.json"),
        serde_json::to_vec_pretty(&inventory(dir)?)?,
    )?;
    Ok(())
}
pub fn check(dir: &Path) -> Result<()> {
    let data = inventory(dir)?;
    let saved: BTreeMap<String, String> = serde_json::from_slice(
        &fs::read(dir.join("checksums.json")).context("Missing checksum file")?,
    )?;
    ensure!(
        data == saved,
        "Export files changed, missing or added since conversion"
    );
    println!("Checksums matched for {} files.", data.len());
    Ok(())
}
