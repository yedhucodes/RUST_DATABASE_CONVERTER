//! Import literal INSERT lists without running SQL or coercing decimals to floats.
use anyhow::{bail, ensure, Context, Result};
use rusqlite::{types::Value as Cell, Connection};
use sqlparser::{
    ast::{Expr, SetExpr, Statement, UnaryOperator, Value},
    dialect::{Dialect, MySqlDialect, PostgreSqlDialect},
    parser::Parser,
};
use std::{collections::HashMap, fs, path::Path};
fn cell(e: &Expr) -> Result<Cell> {
    Ok(match e {
        Expr::Value(Value::Null) => Cell::Null,
        Expr::Value(Value::Number(n, false) | Value::SingleQuotedString(n)) => {
            Cell::Text(n.clone())
        }
        Expr::Value(Value::Boolean(b)) => Cell::Text(b.to_string()),
        Expr::UnaryOp {
            op: op @ (UnaryOperator::Plus | UnaryOperator::Minus),
            expr,
        } if matches!(**expr, Expr::Value(Value::Number(_, false))) => {
            Cell::Text(format!("{op}{expr}"))
        }
        _ => bail!("Only string, number, boolean and NULL literals are supported"),
    })
}
pub fn load(db: &Connection, p: &Path, kind: &str) -> Result<()> {
    ensure!(
        fs::metadata(p)?.len() <= 32 * 1024 * 1024,
        "INSERT file exceeds 32 MiB"
    );
    let sql = fs::read_to_string(p)?;
    ensure!(
        !sql.contains("/*!") && !sql.contains("/*M!") && !sql.contains('\\') && !sql.contains('\0'),
        "Executable comments, NUL and dialect-specific escapes are unsupported"
    );
    let dialect: &dyn Dialect = if kind == "mysql" {
        &MySqlDialect {}
    } else {
        &PostgreSqlDialect {}
    };
    let mut schemas = HashMap::new();
    db.execute_batch("BEGIN")?;
    for stmt in Parser::parse_sql(dialect, &sql)? {
        crate::checkpoint()?;
        let Statement::Insert(i) = stmt else {
            bail!("Expected INSERT statements only")
        };
        ensure!(
            !i.ignore
                && !i.replace_into
                && i.on.is_none()
                && i.returning.is_none()
                && i.or.is_none()
                && !i.overwrite
                && i.partitioned.is_none()
                && i.insert_alias.is_none()
                && i.table_alias.is_none(),
            "Unsupported INSERT modifiers"
        );
        ensure!(
            i.table_name.0.len() == 1 && !i.columns.is_empty(),
            "Use unqualified tables with explicit columns"
        );
        let name = &i.table_name.0[0].value;
        let cols = i
            .columns
            .iter()
            .map(|c| c.value.clone())
            .collect::<Vec<_>>();
        let query = i.source.context("Missing VALUES")?;
        let SetExpr::Values(ref values) = *query.body else {
            bail!("Expected VALUES")
        };
        ensure!(
            query.to_string() == query.body.to_string(),
            "Query modifiers unsupported"
        );
        if !schemas.contains_key(name) {
            let insert = crate::import::create(db, name, &cols)?;
            schemas.insert(name.clone(), (cols.clone(), insert));
        }
        let (expected, insert) = &schemas[name];
        ensure!(expected == &cols, "Changed column list in {name}");
        let mut prep = db.prepare(insert)?;
        for row in &values.rows {
            let fields = row.iter().map(cell).collect::<Result<Vec<_>>>()?;
            prep.execute(rusqlite::params_from_iter(fields))?;
        }
    }
    db.execute_batch("COMMIT")?;
    Ok(())
}
