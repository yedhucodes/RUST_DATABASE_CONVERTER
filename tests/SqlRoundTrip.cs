using System;
using System.IO;
using System.Data.SqlClient;
using System.Diagnostics;

class SqlRoundTrip {
 static void Exec(SqlConnection db,string sql){
  using(var cmd=new SqlCommand(sql,db)){cmd.CommandTimeout=300;cmd.ExecuteNonQuery();}
 }
 static int Main(string[] args){
  string instance=args[0], root=args[1], tool=args[2];
  if(!instance.StartsWith(@"(localdb)\DBT"))throw new Exception("Requires a disposable test instance");
  string id="Fixture_"+Guid.NewGuid().ToString("N");
  string bak=Path.Combine(root,"fixture.bak"), bac=Path.Combine(root,"fixture.bacpac");
  using(var db=new SqlConnection("Data Source="+instance+";Initial Catalog=master;Integrated Security=True;Pooling=False")){
   db.Open();
   Exec(db,"CREATE DATABASE ["+id+"]");
   try{
    db.ChangeDatabase(id);
    Exec(db,@"CREATE TABLE dbo.SyntheticMeasurements(
     id bigint PRIMARY KEY, price decimal(38,8), note nvarchar(120), payload varbinary(12),
     stamp datetime2(7), missing int, blank nvarchar(12));
     INSERT dbo.SyntheticMeasurements VALUES (9223372036854775807,123456789012345678901234567890.00123000,N'00123 नमस्ते',0x00FF,'2024-02-29T12:34:56.1234567',NULL,N'');
     CREATE TABLE dbo.EmptyTable(k int);
     CREATE TABLE dbo.Duplicates(v nvarchar(12));
     INSERT dbo.Duplicates VALUES (N'=1+1'),(N'=1+1');");
    db.ChangeDatabase("master");
    Exec(db,"BACKUP DATABASE ["+id+"] TO DISK=N'"+bak.Replace("'","''")+"' WITH COPY_ONLY,CHECKSUM");
    var start=new ProcessStartInfo(tool,"/Action:Export /SourceServerName:"+instance+" /SourceDatabaseName:"+id+" /SourceTrustServerCertificate:True /TargetFile:\""+bac+"\""){UseShellExecute=false};
    using(var p=Process.Start(start)){p.WaitForExit();if(p.ExitCode!=0)throw new Exception("Fixture export failed");}
   }finally{db.ChangeDatabase("master");Exec(db,"DROP DATABASE ["+id+"]");}
   foreach(string ext in new[]{"bak","bacpac"}){
    string file=Path.Combine(root,"fixture."+ext);
    Console.WriteLine("Testing "+ext+" bytes="+new FileInfo(file).Length);
    Drivers.Stage(file,Path.Combine(root,ext+".bridge"),Console.WriteLine,instance,tool);
    string broken=Path.Combine(root,"broken."+ext);
    using(var f=File.OpenRead(file)){
     var bytes=new byte[512];f.Read(bytes,0,bytes.Length);File.WriteAllBytes(broken,bytes);
    }
    bool rejected=false;
    try{Drivers.Stage(broken,broken+".bridge",Console.WriteLine,instance,tool);}catch(Exception e){Console.WriteLine("Rejected truncated "+ext+": "+e.Message);rejected=true;}
    if(!rejected||File.Exists(broken+".bridge"))throw new Exception("Bad input accepted");
    Exec(db,"IF EXISTS(SELECT 1 FROM sys.databases WHERE name LIKE 'DataBridge[_]%') THROW 51000,'Temporary database leaked',1;");
   }
  }
  return 0;
 }
}
