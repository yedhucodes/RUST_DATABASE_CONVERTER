"""Run against a Windows CLI release. Pass --large for a real split."""
import csv, json, os, sqlite3, subprocess, sys, tempfile, zipfile
from pathlib import Path

exe = Path(sys.argv[1]).resolve()
def run(*args, ok=True, env=None):
    p = subprocess.run([exe, *args], capture_output=True, env=env)
    assert (p.returncode == 0) == ok, (args, p.stderr, p.stdout)

with tempfile.TemporaryDirectory() as d:
    root = Path(d)
    for kind in ("pgsql", "mysql"):
        source = root / ("input." + kind)
        dest = root / kind
        source.write_text("INSERT INTO sales(id,note,amt) VALUES (001,'can''t',-1234567890123456789.00900),(002,NULL,0.00);",encoding="utf8")
        run(source, "csv", dest)
        file = dest / "table_0001.csv"
        with file.open(encoding="utf8",newline="") as f:
            assert list(csv.reader(f))[1:] == [["001","can't",r"\-1234567890123456789.00900"],["002",r"\N","0.00"]]
        run("--verify",dest)
        file.write_bytes(file.read_bytes()+b"0")
        run("--verify",dest,ok=False)
        for bad in ["DELETE FROM sales","INSERT INTO sales(x) VALUES (now())","INSERT INTO sales(x) VALUES (1); DROP TABLE sales;"]:
            source.write_text(bad)
            run(source,"csv",root/"invalid",ok=False)
            assert not (root/"invalid").exists()
    source=root/"data.csv"
    for malformed in ['a\n"oops','a\n1\n\n2','a\n"1"2','x,y\n2','a\nx"y']:
        source.write_text(malformed)
        run(source,"csv",root/"invalid",ok=False)
    source.write_bytes(b'\xef\xbb\xbf"a",b\r\n"a""b","line\n2"\r\n')
    run(source,"xlsx",root/"valid")
    run("--verify",root/"valid")
    run(source,"csv",root/"cancelled",env=dict(os.environ,DATABRIDGE_STOP=str(source)),ok=False)
    assert not (root/"cancelled").exists()
    run(root/"valid/table_0001.xlsx","csv",root/"from_excel")
    source=root/"test.pgcopy"
    source.write_text("COPY public.orders (id, amount, note) FROM stdin;\n01\t1.00200\t\\N\n02\t0.00\t\\\\N\n\\.\n")
    run(source,"csv",root/"pg")
    with (root/"pg/table_0001.csv").open(encoding="utf8",newline="") as f:
        assert list(csv.reader(f))[1:]==[["01","1.00200",r"\N"],["02","0.00",r"\\N"]]
    source.write_text("COPY a (a) FROM stdin;\n1\n")
    run(source,"csv",root/"truncated",ok=False)
    if "--large" in sys.argv:
        db=root/"big.db"
        con=sqlite3.connect(db)
        con.executescript("CREATE TABLE t(id); WITH RECURSIVE x(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM x WHERE n<1000002) INSERT INTO t SELECT n FROM x;")
        con.close()
        run(db,"xlsx",root/"split")
        r=json.loads((root/"split/verification.json").read_bytes())["tables"][0]
        assert (r["rows"],r["worksheets"])==(1000002,2)
        with zipfile.ZipFile(root/"split/table_0001.xlsx") as z:
            assert b"1000002" in z.read("xl/worksheets/sheet2.xml")
        run("--verify",root/"split")
print("Regression suite passed",sys.argv[2:])
