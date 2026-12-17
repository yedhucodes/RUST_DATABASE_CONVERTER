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
     cmd.CommandText="SELECT * FROM "+job[1];
     using(var r=cmd.ExecuteReader()){
      writer.WriteLine(json.Serialize(new[]{job[0]}.Concat(Enumerable.Range(0,r.FieldCount).Select(i=>r.GetName(i))).ToArray()));
      while(r.Read()){actual++;writer.WriteLine(json.Serialize(Enumerable.Range(0,r.FieldCount).Select(i=>Cell(r.GetValue(i))).ToArray()));}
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
  if(!Regex.IsMatch(instance,@"^[a-zA-Z0-9_]{1,16}$"))throw new Exception("Enter only the dedicated local SQL instance name.");
  string server=@".\"+instance,id="DataBridge_"+Guid.NewGuid().ToString("N");
  var b=new SqlConnectionStringBuilder{DataSource=server,InitialCatalog="master",IntegratedSecurity=true,Pooling=false};
  using(var db=new SqlConnection(b.ConnectionString)){
   db.Open();
   log("Temporary database "+id);
   bool created=false;
   try{
    if(Path.GetExtension(file).ToLowerInvariant()==".bak"){
     string disk=" FROM DISK="+Literal(file);
     var header=Run(db,"RESTORE HEADERONLY"+disk);
     if(header.Rows.Count!=1||Convert.ToInt32(header.Rows[0]["BackupType"])!=1)throw new Exception("Expected one full database backup.");
     var files=Run(db,"RESTORE FILELISTONLY"+disk);
     var moves=new List<string>();
     foreach(DataRow f in files.Rows){
      string type=f["Type"].ToString();
      if(type!="D"&&type!="L")throw new Exception("Unsupported backup file type");
      string root=Run(db,"SELECT SERVERPROPERTY('InstanceDefault"+(type=="D"?"Data":"Log")+"Path')").Rows[0][0].ToString();
      if(!Path.IsPathRooted(root))throw new Exception("No server default folder.");
      moves.Add("MOVE "+Literal(f["LogicalName"].ToString())+" TO "+Literal(Path.Combine(root,id+"_"+moves.Count+(type=="D"?".mdf":".ldf"))));
     }
     Run(db,"RESTORE VERIFYONLY"+disk+" WITH "+String.Join(",",moves));
     Run(db,"RESTORE DATABASE ["+id+"]"+disk+" WITH "+String.Join(",",moves));
    }else{
     var start=new ProcessStartInfo(utility,"/Action:Import /SourceFile:\""+file+"\" /TargetServerName:"+server+" /TargetDatabaseName:"+id+" /TargetTrustServerCertificate:True"){UseShellExecute=false,CreateNoWindow=true};
     using(var p=Process.Start(start)){p.WaitForExit();if(p.ExitCode!=0)throw new Exception("SqlPackage failed. Check temporary database "+id);}
    }
    created=true;
    Run(db,"DBCC CHECKDB (["+id+"]) WITH NO_INFOMSGS, ALL_ERRORMSGS");
    b.InitialCatalog=id;
    using(var source=new SqlConnection(b.ConnectionString)){source.Open();Read(source,dest,null,log);}
   }finally{
    if(created)Run(db,"DROP DATABASE ["+id+"]");
   }
  }
 }
}
