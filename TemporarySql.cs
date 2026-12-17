using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;

internal static class TemporarySql {
 const string MsiUrl="https://download.microsoft.com/download/3/8/d/38de7036-2433-4207-8eae-06e247e17b25/SqlLocalDB.msi";
 const string MsiHash="224D483992EF60368DAC70CEA174DCFAF43A3CA06ADA331C67DC6119A26490F6";
 const string PackageUrl="https://download.microsoft.com/download/2d070c54-99e2-41fb-a006-fc9f614a4c61/sqlpackage-win-x64-en-170.6.60.2.zip";
 const string PackageHash="189C38604BB443D2B10F4BA0B13DD0354FC81A56C4BD689A3D8FC07BC659E41A";
 static string Cache { get {return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DataBridge","Packages");} }

 static bool Matches(string path,string expected){
  if(!File.Exists(path))return false;
  using(var s=File.OpenRead(path))
  using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(s)).Replace("-","")==expected;
 }
 static string Fetch(string root,string url,string hash,Action<string> log,Func<bool> stop){
  Directory.CreateDirectory(root);
  string target=Path.Combine(root,hash+Path.GetExtension(url));
  if(Matches(target,hash))return target;
  string part=target+"."+Guid.NewGuid().ToString("N");
  try{
   log("Downloading "+Path.GetFileName(url)+" from Microsoft...");
   ServicePointManager.SecurityProtocol|=SecurityProtocolType.Tls12;
   var req=(HttpWebRequest)WebRequest.Create(url);
   req.Timeout=60000;req.ReadWriteTimeout=60000;
   using(var res=req.GetResponse())
   using(var input=res.GetResponseStream())
   using(var output=File.Create(part)){
    byte[] buffer=new byte[131072];
    int n;long total=0;
    while((n=input.Read(buffer,0,buffer.Length))!=0){
     if(stop())throw new OperationCanceledException();
     total+=n;
     if(total>100000000)throw new InvalidDataException("Unexpected download length.");
     output.Write(buffer,0,n);
    }
   }
   if(!Matches(part,hash))throw new InvalidDataException("Microsoft package checksum mismatch. Setup stopped.");
   if(File.Exists(target)){
    if(Matches(target,hash))return target;
    File.Delete(target);
   }
   File.Move(part,target);
   return target;
  }finally{if(File.Exists(part))File.Delete(part);}
 }
 internal static string Find(){
  var root=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
  foreach(string version in new[]{"170","160"}){
   string path=Path.Combine(root,"Microsoft SQL Server",version,"Tools","Binn","SqlLocalDB.exe");
   if(File.Exists(path))return path;
  }
  return null;
 }
 static string EnsureEngine(Action<string> log,Func<bool> stop){
  string tool=Find();
  if(tool!=null)return tool;
  string msi=Fetch(Cache,MsiUrl,MsiHash,log,stop);
  if(stop())throw new OperationCanceledException();
  log("Complete Microsoft LocalDB setup once. Processing will resume automatically.");
  var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe"),"/i \""+msi+"\" /norestart"){UseShellExecute=true};
  using(var p=Process.Start(start)){
   p.WaitForExit();
   if(p.ExitCode==3010)throw new Exception("Restart Windows to finish LocalDB setup, then retry.");
   if(p.ExitCode==1602)throw new OperationCanceledException("LocalDB setup was cancelled.");
   if(p.ExitCode!=0)throw new Exception("LocalDB setup failed, Windows Installer code "+p.ExitCode);
  }
  tool=Find();
  if(tool==null)throw new Exception("LocalDB 2022 or later was not found after installation.");
  return tool;
 }
 internal static string Package(string cache,string tmp,Action<string> log,Func<bool> stop){
  string zip=Fetch(cache,PackageUrl,PackageHash,log,stop);
  string dir=Path.Combine(tmp,"SqlPackage");
  log("Preparing verified Microsoft SqlPackage...");
  ZipFile.ExtractToDirectory(zip,dir);
  string tool=Path.Combine(dir,"SqlPackage.exe");
  if(!File.Exists(tool))throw new FileNotFoundException("Missing SqlPackage.exe.");
  return tool;
 }
 static void Command(string tool,string args){
  var start=new ProcessStartInfo(tool,args){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
  using(var p=Process.Start(start)){
   var output=p.StandardOutput.ReadToEndAsync();
   var error=p.StandardError.ReadToEndAsync();
   p.WaitForExit();
   if(p.ExitCode!=0)throw new Exception("LocalDB "+args+" failed. "+error.Result+" "+output.Result);
  }
 }
 internal static void WithInstance(Action<string> run,Action restore,Action<string> log,string name){
  run("create "+name);
  try{
   run("start "+name);
   restore();
  }finally{
   log("Removing temporary instance "+name);
   try{run("stop "+name+" -i");}
   catch(Exception ex){log(ex.Message);}
   run("delete "+name);
  }
 }
 internal static void Stage(string file,string dest,Action<string> log,Func<bool> stop){
  if(stop())throw new OperationCanceledException();
  string tool=EnsureEngine(log,stop);
  if(stop())throw new OperationCanceledException();
  string utility=Path.GetExtension(file).Equals(".bacpac",StringComparison.OrdinalIgnoreCase)?
    Package(Cache,Path.GetDirectoryName(dest),log,stop):"";
  if(stop())throw new OperationCanceledException();
  string name="DBT"+Guid.NewGuid().ToString("N").Substring(0,13);
  log("Starting private LocalDB instance "+name);
  WithInstance(args=>Command(tool,args),()=>{
   if(stop())throw new OperationCanceledException();
   Drivers.Stage(file,dest,log,@"(localdb)\"+name,utility);
  },log,name);
 }
}
