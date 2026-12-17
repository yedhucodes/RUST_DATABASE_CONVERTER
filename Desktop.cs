using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Reflection;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

class TableInfo {public string category{get;set;} public string[] groups{get;set;} public string name{get;set;} public string[] columns{get;set;} public string[][] rows{get;set;}}
class Desktop{
 Window w;
 ListBox files,tables;
 TextBox log,dest;
 PasswordBox password;
 ProgressBar bar;
 TextBlock status;
 bool busy; volatile bool stop; string flag;
 string folder,engine;
 Dictionary<string,List<CheckBox>> choices=new Dictionary<string,List<CheckBox>>();
 JavaScriptSerializer json=new JavaScriptSerializer{MaxJsonLength=int.MaxValue};
 T Get<T>(string id){return (T)w.FindName(id);}
 Button Btn(string id){return Get<Button>(id);}
 void Note(string text){w.Dispatcher.Invoke(()=>{log.AppendText("\r\n"+text);log.ScrollToEnd();status.Text=text;});}
 void Add(string[] paths){
  foreach(var p in paths)if((File.Exists(p)||p.StartsWith("ODBC:")) && !files.Items.Contains(p)){
   files.Items.Add(p);files.SelectedItem=p;
  }
  status.Text=files.Items.Count+" sources in queue";
 }
 bool refresh,selecting;
 string latest;
 List<CheckBox> Active(){
  string p=files.SelectedItem as string;
  return p!=null&&choices.ContainsKey(p)?choices[p]:new List<CheckBox>();
 }
 void Counts(){
  if(refresh)return;
  var set=Active();
  Get<TextBlock>("Hint").Text=set.Count==0?"Inspect to choose categories. All tables are included by default.":tables.Items.Count+" shown   /   "+set.Count(c=>c.IsChecked==true)+" of "+set.Count+" selected. Use Only shown to export this filter alone.";
 }
 void ShowTables(){
  refresh=true;
  var set=Active();
  bool has=set.Count>0;
  Get<Border>("Empty").Visibility=has?Visibility.Collapsed:Visibility.Visible;
  Get<StackPanel>("FilterBar").Visibility=has?Visibility.Visible:Visibility.Collapsed;
  Get<TextBox>("Query").Clear();
  var group=Get<ComboBox>("Group");
  group.Items.Clear();group.Items.Add("All categories");
  if(has){
   var names=((TableInfo)set[0].Tag).groups;
   foreach(var name in names)group.Items.Add(name);
   Get<ComboBox>("Assign").ItemsSource=names;
  }
  group.SelectedIndex=0;refresh=false;Filter();
 }
 void Filter(){
  if(refresh)return;
  var group=Get<ComboBox>("Group");
  string query=Get<TextBox>("Query").Text.Trim();
  tables.Items.Clear();Get<DataGrid>("Preview").ItemsSource=null;
  foreach(var c in Active()){
   var t=(TableInfo)c.Tag;
   if(group.SelectedIndex>0&&t.category!=(string)group.SelectedItem)continue;
   if(t.name.IndexOf(query,StringComparison.OrdinalIgnoreCase)<0)continue;
   c.Content=new TextBlock{Text=t.name+"\n"+t.category,FontSize=13,TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=175};
   tables.Items.Add(c);
  }
  Get<DockPanel>("Assignment").Visibility=tables.Items.Count==0?Visibility.Collapsed:Visibility.Visible;
  if(tables.Items.Count>0)tables.SelectedIndex=0;
  Counts();
 }
 void Pick(string action){
  if(tables.Items.Count==0&&action!="All")return;
  refresh=true;
  foreach(var c in Active()){
   if(action=="All")c.IsChecked=true;
   else if(action=="Only")c.IsChecked=tables.Items.Contains(c);
   else if(tables.Items.Contains(c))c.IsChecked=action=="Include";
  }
  refresh=false;Counts();
 }
 CheckBox Choice(TableInfo t){
  var box=new CheckBox{Tag=t,IsChecked=true,Padding=new Thickness(3),ToolTip=t.name};
  box.Click+=(s,e)=>{tables.SelectedItem=box;Counts();};
  return box;
 }
 void Grid(){
  var box=tables.SelectedItem as CheckBox;if(box==null)return;
  var t=(TableInfo)box.Tag;
  selecting=true;Get<ComboBox>("Assign").SelectedItem=t.category;selecting=false;
  var dt=new DataTable();
  for(int i=0;i<t.columns.Length;i++)dt.Columns.Add("C"+i);
  foreach(var r in t.rows)dt.Rows.Add(r);
  var grid=Get<DataGrid>("Preview");
  grid.ItemsSource=null;grid.Columns.Clear();grid.AutoGenerateColumns=false;
  for(int i=0;i<t.columns.Length;i++)grid.Columns.Add(new DataGridTextColumn{Header=t.columns[i],Binding=new System.Windows.Data.Binding("C"+i),MaxWidth=300});
  grid.ItemsSource=dt.DefaultView;
 }
 static string Q(string s){return "\""+s+"\"";}
 string Call(string args,string secret,string profile=null){
  var info=new ProcessStartInfo(engine,args){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardInput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
  info.EnvironmentVariables.Remove("DATABRIDGE_PROFILE");if(profile!=null)info.EnvironmentVariables["DATABRIDGE_PROFILE"]=profile;
  info.EnvironmentVariables["DB_GUI"]="1";info.EnvironmentVariables["DATABRIDGE_STOP"]=flag;
  using(var p=Process.Start(info)){
   var errors=p.StandardError.ReadToEndAsync();
   byte[] pass=Encoding.UTF8.GetBytes(secret+"\n");
   try{p.StandardInput.BaseStream.Write(pass,0,pass.Length);}catch(IOException){}finally{Array.Clear(pass,0,pass.Length);p.StandardInput.Close();}
   string line,preview=null;
   while((line=p.StandardOutput.ReadLine())!=null){
    if(line.StartsWith("PREVIEW "))preview=line.Substring(8);
    else if(!line.StartsWith("DataBridge "))Note(line);
   }
   p.WaitForExit();if(p.ExitCode!=0)throw new Exception(errors.Result);
   return preview;
  }
 }
 async Task History(){
  if(busy)return;
  try{
   var picker=new Window{Owner=w,Title="Exports in destination folder",Width=680,Height=420,WindowStartupLocation=WindowStartupLocation.CenterOwner};
   var panel=new DockPanel{Margin=new Thickness(18)};
   var list=new ListBox();
   var verify=new Button{Content="Check selected export",Margin=new Thickness(0,12,0,0),Padding=new Thickness(12),IsEnabled=false};
   var hint=new TextBlock{Text="Checks file hashes against the saved manifest. This does not re-read the source.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,12)};
   DockPanel.SetDock(hint,Dock.Top);DockPanel.SetDock(verify,Dock.Bottom);
   panel.Children.Add(hint);panel.Children.Add(verify);panel.Children.Add(list);picker.Content=panel;
   foreach(string dir in Directory.EnumerateDirectories(dest.Text).Where(x=>File.Exists(Path.Combine(x,"checksums.json"))).OrderByDescending(x=>Directory.GetLastWriteTimeUtc(x))){
    list.Items.Add(new ListBoxItem{Content=Path.GetFileName(dir),Tag=dir,Padding=new Thickness(8)});
   }
   if(list.Items.Count==0)hint.Text="No exports with saved checksums in "+dest.Text+". Choose the parent folder of a v0.3 export.";
   list.SelectionChanged+=(sender,evt)=>verify.IsEnabled=list.SelectedItem!=null;
   verify.Click+=(sender,evt)=>picker.DialogResult=true;
   if(picker.ShowDialog()!=true)return;
   string selected=(string)((ListBoxItem)list.SelectedItem).Tag;
   log.Clear();Note("Checking "+selected);
   busy=true;stop=false;flag=Path.Combine(folder,Guid.NewGuid().ToString("N")+".stop");
   Btn("Cancel").Visibility=Visibility.Visible;Btn("History").IsEnabled=false;Btn("Convert").IsEnabled=false;Get<Grid>("Editor").IsEnabled=false;
   bar.IsIndeterminate=true;
   await Task.Run(()=>Call("--verify "+Q(selected),""));
   bar.Value=100;
  }catch(Exception ex){Note("Check failed - "+ex.Message);bar.Value=0;}
  finally{
   busy=false;bar.IsIndeterminate=false;Btn("History").IsEnabled=true;Btn("Convert").IsEnabled=true;
   Btn("Cancel").Visibility=Visibility.Collapsed;Get<Grid>("Editor").IsEnabled=true;
  }
 }
 async Task Run(bool inspect){
  if(busy)return;
  string[] paths=inspect?new[]{files.SelectedItem as string}:files.Items.Cast<string>().ToArray();
  if(paths.Length==0||paths[0]==null){Note("Add a source first.");return;}
  Btn("History").IsEnabled=false;busy=true;stop=false;flag=Path.Combine(folder,Guid.NewGuid().ToString("N")+".stop");Btn("Cancel").Visibility=Visibility.Visible;Get<Grid>("Editor").IsEnabled=false;Btn("Convert").IsEnabled=false;
  bar.IsIndeterminate=true;log.Clear();
  int ok=0,attempted=0;
  try{
   string fmt=inspect?"inspect":Get<RadioButton>("CSV").IsChecked==true?"csv":"xlsx";
   string secret=password.Password;
   foreach(string file in paths){
    if(stop)break; attempted++;string tmp=Path.Combine(folder,Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmp);
    try{
     string ext=Path.GetExtension(file).ToLowerInvariant();
     bool driver=file.StartsWith("ODBC:")||new[]{".mdb",".accdb",".dbf",".bak",".bacpac"}.Contains(ext);
     bool backup=!file.StartsWith("ODBC:")&&(ext==".bak"||ext==".bacpac");
     Note("Processing "+file);
     string input=driver?Path.Combine(tmp,"rows.bridge"):file;
     string profile=backup?Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Profiles",Path.GetFileName(file)+".json"):null;
     if(!File.Exists(profile))profile=null;else Note("Using local category profile.");
     string destDir=dest.Text;
     string label=file.StartsWith("ODBC:")?"Database":Path.GetFileNameWithoutExtension(file);if(label.Length>45)label="Source";string output=Path.Combine(destDir,label+"-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,6));
     string args=Q(input)+" "+fmt+" "+Q(output);
     if(!inspect&&choices.ContainsKey(file)){
      var selected=choices[file].Where(x=>x.IsChecked==true).ToDictionary(x=>((TableInfo)x.Tag).name,x=>((TableInfo)x.Tag).category);
      if(selected.Count==0)throw new Exception("Select at least one table.");
      var list=Path.Combine(tmp,"tables.json");
      File.WriteAllText(list,json.Serialize(selected));args+=" "+Q(list);
     }
     string preview=await Task.Run(()=>{
      if(backup)TemporarySql.Stage(Path.GetFullPath(file),input,Note,()=>stop);
      else if(driver)Drivers.Stage(file,input,Note,"","");
      if(stop)throw new Exception("Cancelled.");
      return Call(args,driver?"":secret,profile);
     });
     if(inspect){
      choices[file]=json.Deserialize<TableInfo[]>(preview).Select(Choice).ToList();
      ShowTables();Note(choices[file].Count+" tables found.");
     }else{latest=output;Btn("Open").IsEnabled=true;Note("Saved "+output+" • Open Index.html to browse tables.");}
     if(backup)Note("SQL second scan matched staged values. Category suggestions need business review.");else if(driver||new[]{".sql",".mysql",".pgsql",".pgcopy",".xlsx",".xls",".csv",".tsv",".psv",".bridge",".bac",".dat",".bin"}.Contains(ext))Note("Checks cover imported rows only. Original source fidelity is unverified.");
     ok++;
    }catch(Exception ex){Note("Failed • "+ex.Message);}
    finally{try{Directory.Delete(tmp,true);}catch{Note("Could not clear temporary folder "+tmp);}}
   }
  }catch(Exception ex){Note(ex.Message);}
  finally{
   Btn("History").IsEnabled=true;busy=false;Btn("Cancel").Visibility=Visibility.Collapsed;Get<Grid>("Editor").IsEnabled=true;Btn("Convert").IsEnabled=true;bar.IsIndeterminate=false;bar.Value=100.0*ok/paths.Length;
   status.Text=ok+" of "+paths.Length+(inspect?" inspected":" exported")+"   •   "+(attempted-ok)+" incomplete   /   "+(paths.Length-attempted)+" skipped";
  }
 }
 [STAThread] static int Main(string[] args){
  var d=new Desktop();
  try{return d.Start(args);}
  catch(Exception ex){if(args.Contains("--test"))Console.Error.WriteLine(ex);else MessageBox.Show(ex.Message,"DataBridge");return 1;}
  finally{if(d.folder!=null)try{Directory.Delete(d.folder,true);}catch{}}
 }
 int Start(string[] args){
  var app=new Application();
  var asm=Assembly.GetExecutingAssembly();
  using(var x=asm.GetManifestResourceStream("Desktop.xaml"))w=(Window)XamlReader.Load(x);
  folder=Path.Combine(Path.GetTempPath(),"DataBridge-"+Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(folder);
  engine=Path.Combine(folder,"engine.exe");
  using(var output=File.Create(engine))using(var input=asm.GetManifestResourceStream("engine"))input.CopyTo(output);
  files=Get<ListBox>("Files");tables=Get<ListBox>("Tables");log=Get<TextBox>("Log");password=Get<PasswordBox>("Password");bar=Get<ProgressBar>("Progress");status=Get<TextBlock>("Status");
  dest=Get<TextBox>("Dest");dest.Text=Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
  Btn("Add").Click+=(s,e)=>{var dlg=new OpenFileDialog{Multiselect=true,Filter="All files|*.*"};if(dlg.ShowDialog()==true)Add(dlg.FileNames);};
  Btn("Clear").Click+=(s,e)=>{files.Items.Clear();choices.Clear();password.Clear();ShowTables();status.Text="Queue cleared";};
  Btn("Connect").Click+=(s,e)=>{string dsn=Microsoft.VisualBasic.Interaction.InputBox("Name of an existing 64-bit read-only ODBC data source. Use a stable snapshot. Only driver output can be verified.","Add ODBC source");if(dsn!="")Add(new[]{"ODBC:"+dsn});};
  Btn("Browse").Click+=(s,e)=>{using(var dlg=new Forms.FolderBrowserDialog()){if(dlg.ShowDialog()==Forms.DialogResult.OK)dest.Text=dlg.SelectedPath;}};
  Btn("History").Click+=async(s,e)=>await History();
  Btn("Open").Click+=(s,e)=>Process.Start("explorer.exe",Q(latest??dest.Text));
  Btn("Cancel").Click+=(s,e)=>{stop=true;File.WriteAllText(flag,"");Note("Stopping at the next checkpoint. Driver operations may need to finish.");};
  Btn("Inspect").Click+=async(s,e)=>await Run(true);
  Btn("Convert").Click+=async(s,e)=>await Run(false);
  Get<ComboBox>("Group").SelectionChanged+=(s,e)=>Filter();
  Get<TextBox>("Query").TextChanged+=(s,e)=>Filter();
  Get<ComboBox>("Assign").SelectionChanged+=(s,e)=>{
   if(refresh||selecting||tables.SelectedItem==null)return;
   var name=Get<ComboBox>("Assign").SelectedItem as string;if(name==null)return;
   var old=(CheckBox)tables.SelectedItem;((TableInfo)old.Tag).category=name;
   Filter();if(tables.Items.Contains(old))tables.SelectedItem=old;
  };
  foreach(string action in new[]{"Only","Include","Exclude","All"})Btn(action).Click+=(s,e)=>Pick(((Button)s).Name);
  files.SelectionChanged+=(s,e)=>ShowTables();tables.SelectionChanged+=(s,e)=>Grid();
  w.Drop+=(s,e)=>{if(!busy&&e.Data.GetDataPresent(DataFormats.FileDrop))Add((string[])e.Data.GetData(DataFormats.FileDrop));};
  w.Closing+=(s,e)=>{if(busy){e.Cancel=true;Note("Wait for the active job to finish before closing.");}};
  if(args.Contains("--test")){
   w.Loaded+=async(s,e)=>{
    try{
     if(args.Length>1){
 w.UpdateLayout();
 var bmp=new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
 bmp.Render((System.Windows.Media.Visual)w.Content);
 var png=new System.Windows.Media.Imaging.PngBitmapEncoder();png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
 using(var stream=File.Create(args[1]))png.Save(stream);
 }
 dest.Text=folder;
     var path=Path.Combine(folder,"test.csv");File.WriteAllText(path,"id,name\n0001,One\n");
     Add(new[]{path});await Run(true);
     if(tables.Items.Count!=1||Get<DataGrid>("Preview").Items.Count!=1)throw new Exception(log.Text);
     Get<ComboBox>("Assign").SelectedItem="Customers";
     Get<ComboBox>("Group").SelectedItem="Customers";
     Get<TextBox>("Query").Text="Data"; Pick("Only");
     if(tables.Items.Count!=1)throw new Exception("Filter failed");
     await Run(false);
     if(!File.Exists(Path.Combine(latest,"Index.html"))||!File.Exists(Path.Combine(latest,"Customers","Data_0001.csv")))throw new Exception("Category export failed: "+log.Text);
     if(Directory.GetFiles(folder,"verification.json",SearchOption.AllDirectories).Length!=1)throw new Exception(log.Text);
     string receipt=Directory.GetFiles(folder,"checksums.json",SearchOption.AllDirectories).Single();
     await Task.Run(()=>Call("--verify "+Q(Path.GetDirectoryName(receipt)),""));
     if(args.Length>2){
 Add(new[]{Path.GetFullPath(args[2])});await Run(true);
 if(tables.Items.Count==0)throw new Exception(log.Text);
 }
 app.Shutdown(0);
    }catch(Exception ex){Console.Error.WriteLine(ex);app.Shutdown(2);}
   };
   w.ShowInTaskbar=false;w.Opacity=0;
  }else Add(args);
  return app.Run(w);
 }
}
