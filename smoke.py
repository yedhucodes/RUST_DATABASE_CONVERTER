import csv, json, sqlite3, tempfile, zipfile, subprocess, sys, pathlib, hashlib
exe = pathlib.Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory() as temp:
    root = pathlib.Path(temp)
    db = root / 'sample.bac'
    con = sqlite3.connect(db)
    con.executescript('CREATE TABLE "a/b"(id,v,t,b,e,f,z); CREATE TABLE empty(k);')
    con.executemany('INSERT INTO "a/b" VALUES(?,?,?,?,?,?,?)',
                    [(9223372036854775807,'00042','हिन्दी',b'\x00\xff','',None,0.1)]*2+
                    [(1,'=1+1','line\nbreak',b'',r'\N','hello, "world"',-2)])
    con.commit()
    con.close()
    before = hashlib.sha256(db.read_bytes()).digest()
    def run(source,fmt,name,ok=True):
        p = subprocess.run([exe,source,fmt,root/name])
        assert (p.returncode == 0) == ok
        if ok:
            report = json.loads((root/name/'verification.json').read_bytes())
            assert [t['rows'] for t in report['tables']] == [3,0]
    run(db,'csv','csv')
    with (root/'csv/table_0001.csv').open(encoding='utf8',newline='') as f:
        data=list(csv.reader(f))
        assert data[1] == data[2] == ['9223372036854775807','00042','हिन्दी',r'\BAP8=',r'\E',r'\N','0.1']
        assert data[3][1] == r'\=1+1'
    run(db,'csv','csv',False)
    zipfile.ZipFile(root/'db.zip','w',zipfile.ZIP_DEFLATED).write(db,'nested/data.db')
    run(root/'db.zip','xlsx','excel')
    assert hashlib.sha256(db.read_bytes()).digest()==before
    with zipfile.ZipFile(root/'bad.zip','w') as z:
        z.write(db,'../escape.db')
    run(root/'bad.zip','csv','unsafe',False)
    assert not (root/'unsafe').exists()
    print('Smoke tests passed')
