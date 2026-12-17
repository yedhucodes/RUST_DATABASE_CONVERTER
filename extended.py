import json, sqlite3, sys, subprocess, tempfile, pathlib, csv
exe=pathlib.Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory() as d:
    root=pathlib.Path(d)
    def test(name,fmt='csv',ok=True,selection=None):
        out=root/(name+'.out')
        args=[exe,root/name,fmt,out]
        if selection:
            (root/'selection.json').write_text(json.dumps(selection))
            args.append(root/'selection.json')
        result=subprocess.run(args,capture_output=True)
        assert (result.returncode==0)==ok,(name,result.stderr)
        assert out.exists()==ok
        if ok:
            report=json.loads((out/'verification.json').read_bytes())
            return report['tables']
    def write(name,s):
        (root/name).write_bytes(s.encode())
    write('dump.sql',"BEGIN; CREATE TABLE a(n);CREATE TABLE b(t); INSERT INTO b VALUES('0001');COMMIT;")
    tables=test('dump.sql','xlsx',selection=['b'])
    assert len(tables)==1 and tables[0]['table']=='b' and tables[0]['rows']==1
    write('attach.sql',"ATTACH DATABASE 'unwanted.db' AS bad;")
    test('attach.sql',ok=False)
    write('partial.sql','BEGIN;CREATE TABLE a(n);')
    test('partial.sql',ok=False)
    for ext,sep in [('csv',','),('psv','|'),('tsv','\t')]:
        write('data.'+ext,'a'+sep+'b\n001'+sep+'12345678901234567890123456789\n')
        assert test('data.'+ext)[0]['rows']==1
    write('custom.bac','001abc002xyz')
    write('custom.layout.json','[["id",3,"text"],["raw",3,"bytes"]]')
    assert test('custom.bac')[0]['rows']==2
    write('short.dat','abc')
    write('short.layout.json','[["x",2,"bytes"]]')
    test('short.dat',ok=False)
    db=sqlite3.connect(root/'data.db')
    db.execute('create table v(x)')
    db.executemany('insert into v values(?)',[(x,) for x in [None,0,1.2,1e308,5e-324,9223372036854775807,b'',b'\xff','',r'\E',r'\B',r'\X',r'\N','@SUM','\x01','"hello"', '🌻']])
    db.execute("insert into v values(cast(x'ff' as text))")
    db.commit()
    db.close()
    assert test('data.db','xlsx')[0]['rows']==18
    z=pathlib.Path(r'C:\Program Files\7-Zip\7z.exe')
    if z.exists():
        for ext in ['7z','tar','gz']:
            archive='db.'+ext
            subprocess.run([z,'a',archive,'data.db'],cwd=d,check=True,capture_output=True)
            assert test(archive)[0]['rows']==18
    print('Extended tests passed')
