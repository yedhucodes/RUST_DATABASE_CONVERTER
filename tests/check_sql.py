"""Compare both native restore paths to the known SQL fixture."""
import csv
import json
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

root, exe = map(Path, sys.argv[1:])
expected = {
    "dbo.SyntheticMeasurements": [
        ["id", "price", "note", "payload", "stamp", "missing", "blank"],
        ["9223372036854775807", "123456789012345678901234567890.00123000",
         "00123 नमस्ते", r"\BAP8=", "2024-02-29T12:34:56.1234567", r"\N", r"\E"]
    ],
    "dbo.EmptyTable": [["k"]],
    "dbo.Duplicates": [["v"], [r"\=1+1"], [r"\=1+1"]]
}
for kind in ("bak", "bacpac"):
    for fmt in ("csv", "xlsx"):
        folder = root / (kind + "-" + fmt)
        subprocess.run([exe, root / (kind + ".bridge"), fmt, folder], check=True)
        subprocess.run([exe, "--verify", folder], check=True)
        report = json.loads((folder / "verification.json").read_bytes())
        actual = {}
        for table in report["tables"]:
            path = folder / table["file"]
            if fmt == "csv":
                with path.open(encoding="utf8", newline="") as f:
                    rows = list(csv.reader(f))
            else:
                with zipfile.ZipFile(path) as z:
                    sheet = ET.fromstring(z.read("xl/worksheets/sheet1.xml"))
                    rows = [["".join(c.itertext()) for c in r.findall("{*}c")]
                            for r in sheet.findall(".//{*}row")]
            actual[table["table"]] = rows
        assert actual == expected, (kind, fmt, actual)
        print(kind, fmt, "all fixture values matched")
