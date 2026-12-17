using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Data.SqlClient;
using System.Globalization;
using System.Web.Script.Serialization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;

static class Drivers {
 static string Cell(object v){
  if(v is DBNull)return null;
  if(v is byte[])return "B"+Convert.ToBase64String((byte[])v);
  if(v is DateTime)return "T"+((DateTime)v).ToString("O");
  if(v is DateTimeOffset)return "T"+((DateTimeOffset)v).ToString("O");
  if(v is Double || v is Single)return "T"+((IFormattable)v).ToString("R",CultureInfo.InvariantCulture);
  if(v is TimeSpan || v is Guid || v is string || v is Decimal || v.GetType().IsPrimitive)return "T"+Convert.ToString(v,CultureInfo.InvariantCulture);
  throw new Exception("Unsupported driver type "+v.GetType());
 }
 static string SqlCell(DbDataReader reader,int i){
  var sql=reader as SqlDataReader;
  if(sql!=null && !sql.IsDBNull(i) && sql.GetFieldType(i)==typeof(decimal)){
   // SqlDecimal supports all 38 digits. System.Decimal can overflow or round.
   var value=sql.GetSqlDecimal(i);
   return "T"+value.ToString().Replace(CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator,".");
  }
  return Cell(reader.GetValue(i));
 }
 // Read staged records back and compare each value against a second SQL scan.
 static void CheckSource(SqlConnection db,string path,Action<string> log){
  var json=new JavaScriptSerializer{MaxJsonLength=int.MaxValue};
  var jobs=new Dictionary<string,string>();
  using(var cmd=new SqlCommand("SELECT SCHEMA_NAME(schema_id),name FROM sys.tables WHERE is_ms_shipped=0",db))
  using(var r=cmd.ExecuteReader()){
   while(r.Read()){
    string schema=r.GetString(0), name=r.GetString(1);
    jobs.Add(schema+"."+name,"["+schema.Replace("]","]]")+"].["+name.Replace("]","]]")+"]");
   }
  }
  long rows=0, cells=0;
  using(var f=new StreamReader(path,new UTF8Encoding(false,true))){
   string header;
   while((header=f.ReadLine())!=null){
    var fields=json.Deserialize<string[]>(header);
    string quoted;
    if(!jobs.TryGetValue(fields[0],out quoted))throw new InvalidDataException("Unexpected table in staging");
    jobs.Remove(fields[0]);
    using(var cmd=new SqlCommand("SELECT * FROM "+quoted+" OPTION(MAXDOP 1)",db)){
     cmd.CommandTimeout=600;
     using(var r=cmd.ExecuteReader()){
      if(fields.Length!=r.FieldCount+1)throw new InvalidDataException("Field count mismatch");
      for(int j=0;j<r.FieldCount;j++)if(fields[j+1]!=r.GetName(j))throw new InvalidDataException("Column mismatch");
      while(r.Read()){
       var values=json.Deserialize<string[]>(f.ReadLine());
       if(values.Length!=r.FieldCount)throw new InvalidDataException("Record width mismatch");
       for(int j=0;j<values.Length;j++){
        var val=values[j];
        bool same;
        if(r.IsDBNull(j))same=val==null;
        else if(r.GetFieldType(j)==typeof(byte[]))same=val!=null&&val.StartsWith("B")&&Convert.FromBase64String(val.Substring(1)).SequenceEqual((byte[])r.GetValue(j));
        else if(r.GetFieldType(j)==typeof(string))same=val=="T"+r.GetString(j);
        else same=val==SqlCell(r,j);
        if(!same)throw new InvalidDataException("SQL comparison failed in "+fields[0]+" at column "+j);
        cells++;
       }
       rows++;
      }
      if(f.ReadLine()!="end")throw new InvalidDataException("Extra staged records");
     }
    }
   }
  }
  if(jobs.Count!=0)throw new InvalidDataException("SQL tables missing from staging");
  log("Source comparison passed for "+rows+" rows and "+cells+" cells.");
 }
 static void Read(DbConnection db,string dest,string only,Action<string> log){
  var json=new JavaScriptSerializer{MaxJsonLength=int.MaxValue};
  var tables=db.GetSchema("Tables");
  var jobs=new List<string[]>();
  var builder=new OdbcCommandBuilder();
  Func<string,string> quote=s=>db is OdbcConnection?builder.QuoteIdentifier(s,(OdbcConnection)db):"["+s.Replace("]","]]")+"]";
  foreach(DataRow row in tables.Rows){
   string type=row["TABLE_TYPE"].ToString(), name=row["TABLE_NAME"].ToString(), schema=row[tables.Columns.Contains("TABLE_SCHEM")?"TABLE_SCHEM":"TABLE_SCHEMA"].ToString();
   if(type!="TABLE" && type!="BASE TABLE")continue;
   if(schema=="pg_catalog"||schema=="information_schema"||schema=="sys")continue;
   if(only!=null && !String.Equals(name,only,StringComparison.OrdinalIgnoreCase) && !String.Equals(name,Path.GetFileNameWithoutExtension(only),StringComparison.OrdinalIgnoreCase))continue;
   jobs.Add(new[]{(schema==""?"":schema+".")+name,(schema==""?"":quote(schema)+".")+quote(name)});
  }
  if(jobs.Count==0)throw new Exception("No readable base tables returned by driver.");
  using(var writer=new StreamWriter(dest,false,new UTF8Encoding(false,true))){
   foreach(var job in jobs){
    log("Reading "+job[0]);
    using(var cmd=db.CreateCommand()){
     cmd.CommandTimeout=300;
     cmd.CommandText="SELECT "+(db is SqlConnection?"COUNT_BIG(*)":"COUNT(*)")+" FROM "+job[1];
     long expected=Convert.ToInt64(cmd.ExecuteScalar()), actual=0;
     cmd.CommandText="SELECT * FROM "+job[1]+(db is SqlConnection?" OPTION(MAXDOP 1)":"");
     using(var r=cmd.ExecuteReader()){
      writer.WriteLine(json.Serialize(new[]{job[0]}.Concat(Enumerable.Range(0,r.FieldCount).Select(i=>r.GetName(i))).ToArray()));
      while(r.Read()){actual++;writer.WriteLine(json.Serialize(Enumerable.Range(0,r.FieldCount).Select(i=>SqlCell(r,i)).ToArray()));}
      if(actual!=expected)throw new Exception("Driver row count mismatch for "+job[0]);
      writer.WriteLine("end");
     }
    }
   }
  }
 }
 public static void Stage(string file,string dest,Action<string> log,string instance,string utility){
  string ext=Path.GetExtension(file).ToLowerInvariant();
  if(ext==".bak"||ext==".bacpac"){Restore(file,dest,log,instance,utility);return;}
  var b=new OdbcConnectionStringBuilder();
  if(file.StartsWith("ODBC:"))b.Dsn=file.Substring(5);
  else{
   b.Driver=ext==".dbf"?"Microsoft Access dBASE Driver (*.dbf, *.ndx, *.mdx)":"Microsoft Access Driver (*.mdb, *.accdb)";
   b["Dbq"]=ext==".dbf"?Path.GetDirectoryName(file):file;b["ReadOnly"]="1";
  }
  using(var db=new OdbcConnection(b.ConnectionString)){
   db.Open();Read(db,dest,ext==".dbf"?Path.GetFileName(file):null,log);
  }
 }
 static string Literal(string s){return "N'"+s.Replace("'","''")+"'";}
 static DataTable Run(SqlConnection c,string sql){
  using(var cmd=new SqlCommand(sql,c)){cmd.CommandTimeout=1800;
   using(var r=cmd.ExecuteReader()){var d=new DataTable();if(r.FieldCount>0)d.Load(r);return d;}
  }
 }
 static void Restore(string file,string dest,Action<string> log,string instance,string utility){
  bool local=instance.StartsWith(@"(localdb)\",StringComparison.OrdinalIgnoreCase);
  if(local)instance=instance.Substring(10);
  if(!Regex.IsMatch(instance,@"^[a-zA-Z0-9_]{1,16}$"))throw new Exception("Enter only the dedicated local SQL instance name.");
  string server=(local?@"(localdb)\":@".\")+instance,id="DataBridge_"+Guid.NewGuid().ToString("N");
  var b=new SqlConnectionStringBuilder{DataSource=server,InitialCatalog="master",IntegratedSecurity=true,Pooling=false,ConnectTimeout=60};
  using(var db=new SqlConnection(b.ConnectionString)){
   db.Open();
   log("Temporary database "+id);
   if(Run(db,"SELECT DB_ID("+Literal(id)+")").Rows[0][0]!=DBNull.Value)throw new Exception("Temporary name collision.");
   bool attempted=false;
   try{
    if(Path.GetExtension(file).ToLowerInvariant()==".bak"){
     string disk=" FROM DISK="+Literal(file);
     log("Checking SQL Server backup...");
     var header=Run(db,"RESTORE HEADERONLY"+disk);
     if(header.Rows.Count!=1||Convert.ToInt32(header.Rows[0]["BackupType"])!=1)throw new Exception("Expected one full database backup.");
     int sourceVersion=Convert.ToInt32(header.Rows[0]["SoftwareVersionMajor"]);
     int engineVersion=Convert.ToInt32(Run(db,"SELECT SERVERPROPERTY('ProductMajorVersion')").Rows[0][0]);
     if(sourceVersion>engineVersion)throw new Exception("Backup requires SQL Server "+sourceVersion+".x or later. Installed LocalDB is "+engineVersion+".x.");
     var files=Run(db,"RESTORE FILELISTONLY"+disk);
     var moves=new List<string>();
     foreach(DataRow f in files.Rows){
      string type=f["Type"].ToString();
      if(type!="D"&&type!="L")throw new Exception("Unsupported backup file type");
      string root=Run(db,"SELECT SERVERPROPERTY('InstanceDefault"+(type=="D"?"Data":"Log")+"Path')").Rows[0][0].ToString();
      if(local)root=Path.GetDirectoryName(Run(db,"SELECT physical_name FROM master.sys.database_files WHERE file_id=1").Rows[0][0].ToString());
      if(!Path.IsPathRooted(root))throw new Exception("No server default folder.");
      moves.Add("MOVE "+Literal(f["LogicalName"].ToString())+" TO "+Literal(Path.Combine(root,id+"_"+moves.Count+(type=="D"?".mdf":".ldf"))));
     }
     Run(db,"RESTORE VERIFYONLY"+disk+" WITH "+String.Join(",",moves));
     attempted=true;
     Run(db,"RESTORE DATABASE ["+id+"]"+disk+" WITH "+String.Join(",",moves));
    }else{
     log("Importing BACPAC into the temporary instance...");
     var start=new ProcessStartInfo(utility,"/Action:Import /SourceFile:\""+file+"\" /TargetServerName:"+server+" /TargetDatabaseName:"+id+" /TargetTrustServerCertificate:True"){UseShellExecute=false,CreateNoWindow=true};
     attempted=true;
     start.RedirectStandardError=true;
     using(var p=Process.Start(start)){
      var error=p.StandardError.ReadToEndAsync();
      p.WaitForExit();
      if(p.ExitCode!=0)throw new Exception("BACPAC import failed. "+error.Result);
     }
    }
    log("Checking restored database integrity...");
    Run(db,"DBCC CHECKDB (["+id+"]) WITH NO_INFOMSGS, ALL_ERRORMSGS");
    b.InitialCatalog=id;
    using(var source=new SqlConnection(b.ConnectionString)){source.Open();Read(source,dest,null,log);CheckSource(source,dest,log);}
   }finally{
    if(attempted)Run(db,"IF DB_ID("+Literal(id)+") IS NOT NULL DROP DATABASE ["+id+"]");
   }
  }
 }
}
