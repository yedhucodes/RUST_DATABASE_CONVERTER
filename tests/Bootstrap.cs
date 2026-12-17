using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
class Bootstrap {
 static void Main(string[] args){
  foreach(string failed in new[]{"","create","start","restore","stop","delete"}){
   var calls=new List<string>();
   Action<string> run=s=>{var verb=s.Split(' ')[0];calls.Add(verb);if(verb==failed)throw new InvalidOperationException();};
   try{TemporarySql.WithInstance(run,()=>run("restore"),Console.WriteLine,"DBTTest");}
   catch(InvalidOperationException){if(failed=="")throw;}
   var expected=failed=="create"?"create":failed=="start"?"create,start,stop,delete":"create,start,restore,stop,delete";
   if(string.Join(",",calls)!=expected)throw new Exception("Unexpected lifecycle for "+failed);
  }
  Console.WriteLine("Lifecycle checks passed.");
  string tmp=Path.Combine(args[0],Guid.NewGuid().ToString("N"));
  string path=TemporarySql.Package(args[0],tmp,Console.WriteLine,()=>false);
  var start=new ProcessStartInfo(path,"/Version"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
  using(var p=Process.Start(start)){var version=p.StandardOutput.ReadToEnd().Trim();p.WaitForExit();if(p.ExitCode!=0||version!="170.6.60.2")throw new Exception("SqlPackage test failed");Console.WriteLine("Verified version "+version);}
 }
}
