import tempfile,sqlite3,subprocess,sys,os,json,csv,base64
from pathlib import Path
exe=Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory() as td:
    root=Path(td)
    src=root/'source.db'
    con=sqlite3.connect(src)
    blob=bytes(range(256))*200
    for name in ['sample.client_directory','sample.orderdetails','sample.brand_images','public.brand_list']+[f'misc_{i}' for i in range(19)]:
        con.execute(f'create table "{name}"(id, image)')
        con.execute(f'insert into "{name}" values(?,?)',(1,blob if name=='sample.brand_images' else '00042'))
    con.commit()
    con.close()
    env=dict(os.environ,DB_GUI='1')
    dest=root/'out'
    subprocess.run([exe,src,'xlsx',dest],env=env,check=True,stdout=subprocess.PIPE)
    records=json.loads((dest/'verification.json').read_bytes())['tables']
    assert len(records)==23
    assert len(list(dest.glob('*/*.xlsx')))==22
    assert len(list(dest.glob('*/*.csv')))==1
    assert (dest/'Index.html').exists()
    cats={t['table']:t for t in records}
    assert cats['sample.client_directory']['category']=='Customers'
    assert cats['sample.orderdetails']['category']=='Invoices'
    r=cats['sample.brand_images']
    assert r['fallback'] and r['category']=='Products'
    with (dest/r['file']).open(newline='') as f:
        assert base64.b64decode(list(csv.reader(f))[1][1][2:])==blob
    subprocess.run([exe,'--verify',dest],check=True)
    (dest/r['file']).write_bytes(b'corrupt')
    assert subprocess.run([exe,'--verify',dest],stderr=subprocess.PIPE).returncode!=0
    print('Synthetic tables, XLSX fallback, binary fidelity and category verification passed')
