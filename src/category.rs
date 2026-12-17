use anyhow::{ensure, Result};
use serde_json::Value;
use std::{fs, path::Path};

pub const GROUPS: &[&str] = &[
    "Customers",
    "Invoices",
    "Products",
    "Inventory",
    "Suppliers",
    "Purchases",
    "Payments",
    "Accounts",
    "Employees",
    "Settings",
    "Others",
];
pub fn guess(name: &str) -> &'static str {
    let n = name
        .rsplit('.')
        .next()
        .unwrap_or(name)
        .chars()
        .filter(|c| c.is_ascii_alphanumeric())
        .collect::<String>()
        .to_ascii_lowercase();
    let n = n.strip_prefix("tbl").unwrap_or(&n);
    let has = |keys: &[&str]| keys.iter().any(|k| n.contains(k));
    if has(&["purchase", "purchorder", "purchbill", "goodsreceipt"]) || n.starts_with("grn") {
        return "Purchases";
    }
    if has(&[
        "payment",
        "receipt",
        "collection",
        "refund",
        "paymode",
        "paymethod",
        "settlement",
    ]) {
        return "Payments";
    }
    if has(&[
        "invoice",
        "sales",
        "salebill",
        "salereturn",
        "saledetail",
        "salemaster",
        "billing",
        "creditnote",
        "quotation",
        "cashmemo",
        "orderdetail",
        "ordermaster",
    ]) || n.starts_with("bill")
        || n.starts_with("posbill")
        || n == "sale"
        || n == "orders"
    {
        return "Invoices";
    }
    if has(&[
        "customer",
        "client",
        "loyalty",
        "debtor",
        "custmaster",
        "custdetail",
        "membership",
    ]) || n == "cust"
    {
        return "Customers";
    }
    if has(&["supplier", "vendor", "creditor"]) {
        return "Suppliers";
    }
    if has(&[
        "stock",
        "inventory",
        "warehouse",
        "godown",
        "batch",
        "transfer",
    ]) {
        return "Inventory";
    }
    if has(&[
        "product",
        "item",
        "catalog",
        "category",
        "categories",
        "brand",
        "barcode",
        "pricelist",
        "variant",
        "unitmaster",
        "sku",
    ]) {
        return "Products";
    }
    if has(&[
        "account", "ledger", "journal", "voucher", "expense", "tax", "bank", "balance", "cashbook",
    ]) {
        return "Accounts";
    }
    if has(&["employee", "staff", "payroll", "salary", "attendance"]) {
        return "Employees";
    }
    if has(&[
        "setting",
        "config",
        "permission",
        "role",
        "login",
        "company",
        "branch",
        "usermaster",
        "system",
    ]) {
        return "Settings";
    }
    "Others"
}

pub fn organize(dir: &Path, record: &mut Value, group: &str, id: usize) -> Result<()> {
    ensure!(GROUPS.contains(&group), "Invalid category");
    let table = record["table"].as_str().unwrap();
    let label = table
        .strip_prefix("dbo.")
        .unwrap_or(table)
        .chars()
        .take(60)
        .map(|c| {
            if c.is_alphanumeric() || c == '-' || c == '_' {
                c
            } else {
                '_'
            }
        })
        .collect::<String>();
    let raw = record["file"].as_str().unwrap();
    let ext = raw.rsplit('.').next().unwrap();
    let file = format!("{group}/{label}_{id:04}.{ext}");
    let tags = format!("Metadata/table_{id:04}.types");
    fs::create_dir_all(dir.join(group))?;
    fs::create_dir_all(dir.join("Metadata"))?;
    fs::rename(dir.join(raw), dir.join(&file))?;
    fs::rename(dir.join(record["types"].as_str().unwrap()), dir.join(&tags))?;
    record["category"] = group.into();
    record["file"] = file.into();
    record["types"] = tags.into();
    Ok(())
}
fn escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
}
pub fn index(dir: &Path, records: &[Value]) -> Result<()> {
    let mut html=String::from("<!doctype html><meta charset=utf-8><title>DataBridge export</title><style>body{font:16px Segoe UI,sans-serif;background:#f4f7fb;color:#162d4d;margin:40px auto;max-width:940px;padding:0 18px}h2{font-size:20px;margin-top:28px}a{background:white;color:#194fa5;display:flex;justify-content:space-between;gap:16px;padding:14px 20px;border-bottom:1px solid #dde5ee;text-decoration:none;overflow-wrap:anywhere}a:hover{background:#e3edff}span{color:#405579;text-align:right}b{color:#9c4400}</style><h1>DataBridge &nbsp; / &nbsp; Export index</h1>");
    html.push_str(&format!(
        "{} tables &middot; Select a table to open its file. Keep Metadata with this export.",
        records.len()
    ));
    for group in GROUPS {
        let subset = records
            .iter()
            .filter(|r| r["category"] == *group)
            .collect::<Vec<_>>();
        if subset.is_empty() {
            continue;
        }
        html.push_str(&format!("<h2>{group} ({})</h2>", subset.len()));
        for r in subset {
            let file = r["file"].as_str().unwrap();
            let label = escape(r["table"].as_str().unwrap());
            let kind = if r["fallback"].is_string() {
                "<b>CSV &middot; Excel size limit</b>"
            } else if file.ends_with(".csv") {
                "CSV"
            } else {
                "Excel"
            };
            html.push_str(&format!(
                "<a href=\"{}\">{}<span>{} rows &middot; {}</span></a>",
                escape(file),
                label,
                r["rows"],
                kind
            ));
        }
    }
    fs::write(dir.join("Index.html"), html)?;
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn business_names() {
        for (name, expected) in [
            ("catalog_entries", "Products"),
            ("sample.product_list", "Products"),
            ("sample.client_invoice", "Invoices"),
            ("tblCustomers", "Customers"),
            ("PurchaseInvoice", "Purchases"),
            ("sample.invoice_payment", "Payments"),
            ("sample.unknown", "Others"),
        ] {
            assert_eq!(guess(name), expected);
        }
    }
}
