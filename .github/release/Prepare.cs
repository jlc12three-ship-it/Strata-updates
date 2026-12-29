// Windows release preparation only. No game code or player data is embedded.
using System;
using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Drawing;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Reflection;
[assembly: AssemblyTitle("Strata Release Builder")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ReleaseTools {
public sealed class Prep {
    public static readonly string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Base=Path.Combine(Local,"StrataBuilds");
    public const string Archive="Strata-Windows-x64.zip";
    public const string Player="Strata/Binaries/Win64/Strata-Win64-Shipping.exe";
    public string Project, Engine, Job, Output, Report;
    public Action<string> Status=delegate{};
    public Func<string,string,IDictionary<string,string>,int> Execute;
    public Prep(){Execute=Run;}
    static void Require(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    public static bool ValidEngine(string root){
        if(string.IsNullOrEmpty(root))return false;
        return new[]{@"Engine\Build\BatchFiles\Build.bat",@"Engine\Build\BatchFiles\RunUAT.bat",
            @"Engine\Binaries\Win64\UnrealEditor-Cmd.exe"}.All(p=>File.Exists(Path.Combine(root,p)));
    }
    public static string FindEngine(){
        var registry=@"HKEY_LOCAL_MACHINE\SOFTWARE\EpicGames\Unreal Engine\5.9";
        string installed=Registry.GetValue(registry,"InstalledDirectory",null) as string;
        return new[]{installed,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"Epic Games\UE_5.9"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),@"Epic Games\UE_5.9")}.FirstOrDefault(ValidEngine)??"";
    }
    static bool SafePath(string path){
        return !string.IsNullOrWhiteSpace(path)&&Regex.IsMatch(path,@"^[A-Za-z]:\\")&&
            path.IndexOfAny(new[]{'%','!','^','\r','\n','"'})<0&&new DriveInfo(path.Substring(0,3)).DriveType==DriveType.Fixed;
    }
    static void Plain(string path){
        Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"A linked file or directory was found. Use an ordinary local folder.");
    }
    static void PlainParents(string path){
        for(var d=new DirectoryInfo(path);d!=null;d=d.Parent)if(d.Exists)Plain(d.FullName);
    }
    static bool Unwanted(string name){
        return new[]{"Saved","Intermediate","DerivedDataCache","Binaries",".git",".vs",".svn","Logs","Releases","Packages","Backups","__pycache__"}
            .Contains(name,StringComparer.OrdinalIgnoreCase);
    }
    static void CopyDir(DirectoryInfo dir,string target,bool top){
        Plain(dir.FullName);Directory.CreateDirectory(target);
        foreach(var child in dir.GetDirectories()){
            if(Unwanted(child.Name)||child.Name.StartsWith("."))continue;
            CopyDir(child,Path.Combine(target,child.Name),false);
        }
        foreach(var file in dir.GetFiles()){
            if(top&&!file.Name.Equals("Strata.uproject",StringComparison.OrdinalIgnoreCase)&&
                !Regex.IsMatch(file.Name,@"(?i)\.(?:fbx|wav|ogg|png|jpg|jpeg|tga|glb|obj)$"))continue;
            if(Regex.IsMatch(file.Name,@"(?i)\.(?:pfx|pem|key|p12|log|pyc|dmp|pdb)$|^\.env(?:\.|$)"))continue;
            Plain(file.FullName);file.CopyTo(Path.Combine(target,file.Name));
        }
    }
    static string Quote(string path){return "\""+path+"\"";}
    public void Note(string value){
        if(Job!=null)File.AppendAllText(Path.Combine(Job,"build.log"),DateTime.Now.ToString("s")+"    "+value+Environment.NewLine);
        Status(value);
    }
    int Run(string file,string arguments,IDictionary<string,string> env){
        bool bat=file.EndsWith(".bat",StringComparison.OrdinalIgnoreCase);
        var info=new ProcessStartInfo(bat?Path.Combine(Environment.SystemDirectory,"cmd.exe"):file,
            bat?"/d /v:off /s /c \""+Quote(file)+" "+arguments+"\"":arguments);
        info.UseShellExecute=false;info.CreateNoWindow=true;info.RedirectStandardOutput=true;info.RedirectStandardError=true;
        info.WorkingDirectory=Path.Combine(Job,"Strata");
        foreach(string k in new[]{"GH_TOKEN","GITHUB_TOKEN","ASTROPATCH_READ_TOKEN","GH_ENTERPRISE_TOKEN","GITHUB_ENTERPRISE_TOKEN"})info.EnvironmentVariables.Remove(k);
        foreach(var p in env)info.EnvironmentVariables[p.Key]=p.Value;
        using(var log=new StreamWriter(Path.Combine(Job,"build.log"),true,Encoding.UTF8))
        using(var p=new Process{StartInfo=info}){
            var redact=new Regex(@"(?i)(?:github_pat_|gh[pousr]_)[a-z0-9_]+|(?:token|authorization|password|signature)\s*[:=]\s*\S+");
            long written=log.BaseStream.Length;
            DataReceivedEventHandler capture=(s,e)=>{
                if(e.Data==null)return;
                lock(log){
                    if(written>=16*1024*1024)return;
                    string line=redact.Replace(e.Data,"[redacted]");
                    log.WriteLine(line);written+=Encoding.UTF8.GetByteCount(line)+2;
                    if(line.IndexOf("error",StringComparison.OrdinalIgnoreCase)>=0)log.Flush();
                }
            };
            p.OutputDataReceived+=capture;p.ErrorDataReceived+=capture;
            if(!p.Start())throw new IOException("Windows could not start the build tool.");
            p.BeginOutputReadLine();p.BeginErrorReadLine();p.WaitForExit();return p.ExitCode;
        }
    }
    void Step(string label,string relative,string args,IDictionary<string,string> env=null){
        Note(label);
        int code=Execute(Path.Combine(Engine,relative),args,env??new Dictionary<string,string>());
        Require(code==0,label+" stopped with exit code "+code+". Open the local log for details.");
    }
    static IEnumerable<FileInfo> Tree(DirectoryInfo dir){
        Plain(dir.FullName);
        foreach(var file in dir.GetFiles()){Plain(file.FullName);yield return file;}
        foreach(var d in dir.GetDirectories())foreach(var f in Tree(d))yield return f;
    }
    static string Digest(string file){
        using(var hash=SHA256.Create())using(var input=File.OpenRead(file))
            return BitConverter.ToString(hash.ComputeHash(input)).Replace("-","").ToLowerInvariant();
    }
    public static void CheckPath(string name){
        var parts=name.Split('/');
        Require(name.Length<230&&parts.All(p=>p.Length>0&&p.Trim()==p&&!p.StartsWith(".")&&!p.EndsWith(".")&&
            p.IndexOfAny(Path.GetInvalidFileNameChars())<0&&!Regex.IsMatch(p,@"(?i)^(?:aux|con|prn|nul|com\d|lpt\d)(\.|$)|^(?:source|saved|intermediate|config|logs|tools|secrets|\.git)$")),
            "Unsafe package path. Review the staging folder.");
        Require(name=="Strata.exe"||name==Player||name=="Engine/Binaries/Win64/CrashReportClient.exe"||name=="Engine/Extras/Redist/en-us/UEPrereqSetup_x64.exe"||
            (Regex.IsMatch(name,@"^(?:Engine|Strata)/(?:Binaries|Content|Plugins|Shaders|Programs|Extras)/")&&
            Regex.IsMatch(name,@"(?i)\.(?:dll|pak|utoc|ucas|sig|bin|dat|locres|locmeta|png|ico|ttf|otf|uplugin|ushaderbytecode|upipelinecache|res|icu|tps|xml\.manifest|manifest|licenses|metallib|ushadercode|ushadercache|modules|bmp|cur|spv|nvngx|bik|bk2|mp4|webm|usfbin|metallib)$")),
            "The output contains an unexpected file. Review "+Path.GetFileName(name)+" before publication.");
    }
    public static void Pack(string stage,string destination){
        string prefix=Path.GetFullPath(stage).TrimEnd('\\')+"\\";
        var files=new Dictionary<string,FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in Tree(new DirectoryInfo(stage))){
            string name=file.FullName.Substring(prefix.Length).Replace('\\','/');
            if(Regex.IsMatch(name,@"(?i)^Manifest_[^/]+\.txt$"))continue;
            CheckPath(name);files.Add(name,file);
        }
        foreach(var name in new[]{"Strata.exe",Player}){
            Require(files.ContainsKey(name),"The packaged Windows executable is missing.");
            using(var input=files[name].OpenRead())Require(input.Length>4096&&input.ReadByte()==77&&input.ReadByte()==90,"The Windows player is incomplete.");
        }
        foreach(var ext in new[]{".pak",".ucas",".utoc"})
            Require(files.Any(f=>f.Key.StartsWith("Strata/Content/Paks/")&&f.Key.EndsWith(ext)&&f.Value.Length>0),"Missing cooked "+ext+" data.");
        Require(files.Values.Sum(f=>f.Length)<8000000000L,"This release exceeds the expanded package limit.");
        using(var zip=ZipFile.Open(destination,ZipArchiveMode.Create)){
            foreach(var pair in files.OrderBy(k=>k.Key,StringComparer.Ordinal))
                zip.CreateEntryFromFile(pair.Value.FullName,pair.Key,CompressionLevel.Fastest);
        }
        Require(new FileInfo(destination).Length<2000000000L,"Package exceeds the single-file release limit.");
    }
    public static string ProtocolReport(string source){
        var clues=new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] roots={source,Path.Combine(source,"Tools"),Path.Combine(source,"Launcher")};
        foreach(string root in roots){
            if(!Directory.Exists(root))continue;
            Plain(root);
            foreach(var path in Directory.GetFiles(root)){
                if(!Regex.IsMatch(path,@"(?i)\.(?:py|pyw|ps1|cmd|json|bat)$")||new FileInfo(path).Length>2097152)continue;
                Plain(path);
                string body=File.ReadAllText(path);
                if(!Regex.IsMatch(body,"(?i)strata-updates|releases/latest|latest\\.json|update\\.json"))continue;
                foreach(Match m in Regex.Matches(body,@"(?i)(?:releases/latest|releases/download|Strata-updates|[A-Za-z0-9_.-]{1,60}\.(?:json|zip|sha256)\b|\b(?:sha256|bytes|digest|browser_download_url|tag_name|version|size|url|signature)\b)"))
                    clues.Add(m.Value);
            }
        }
        return "Strata release check"+Environment.NewLine+"Launcher hints only. No game files included."+Environment.NewLine+
            (clues.Count==0?"No readable release settings found.":string.Join(Environment.NewLine,clues.Take(70)))+Environment.NewLine;
    }
    public void Build(string baseDir){
        Require(SafePath(Project)&&SafePath(Engine)&&SafePath(baseDir),"Choose local folders with no command expansion characters.");
        Project=Path.GetFullPath(Project).TrimEnd('\\');Engine=Path.GetFullPath(Engine).TrimEnd('\\');
        PlainParents(Project);PlainParents(Engine);PlainParents(baseDir);
        Require(!Path.GetFullPath(baseDir).StartsWith(Project+"\\",StringComparison.OrdinalIgnoreCase)&&
            !string.Equals(Path.GetFullPath(baseDir).TrimEnd('\\'),Project,StringComparison.OrdinalIgnoreCase),"Choose a separate release directory.");
        Require(ValidEngine(Engine),"Choose the Unreal installation containing the Engine folder.");
        foreach(var path in new[]{"Strata.uproject",@"Tools\BuildAssets.py",@"Source\Strata.Target.cs"})
            Require(File.Exists(Path.Combine(Project,path)),path+" is missing. Choose the installed project folder.");
        Job=Path.Combine(baseDir,DateTime.Now.ToString("yyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,4));
        Require(!Directory.Exists(Job),"A build is already using this folder.");Directory.CreateDirectory(Job);
        Report=Path.Combine(Job,"Channel-check.txt");
        File.WriteAllText(Report,ProtocolReport(Project));
        Note("Preparing an isolated copy of the project");
        string copy=Path.Combine(Job,"Strata"),staging=Path.Combine(Job,"Archive");
        CopyDir(new DirectoryInfo(Project),copy,true);
        foreach(var required in new[]{"Strata.uproject",@"Tools\BuildAssets.py",@"Source\Strata.Target.cs"})
            Require(File.Exists(Path.Combine(copy,required)),"The working copy is incomplete.");
        string project=Quote(Path.Combine(copy,"Strata.uproject"));
        Step("Building the Windows editor target",@"Engine\Build\BatchFiles\Build.bat",
            "StrataEditor Win64 Development -Project="+project+" -WaitMutex -NoHotReloadFromIDE");
        Step("Preparing materials, geometry and sound",@"Engine\Binaries\Win64\UnrealEditor-Cmd.exe",
            project+" -run=pythonscript -script=\"import runpy,os; runpy.run_path(os.environ['STRATA_ASSET_FILE'],run_name='__main__')\" -NoP4 -Unattended -NoSplash -AllowCommandletRendering -NoSound -stdout -FullStdOutLogOutput",
            new Dictionary<string,string>{{"STRATA_ASSET_FILE",Path.Combine(copy,@"Tools\BuildAssets.py")}});
        Step("Cooking and packaging the Windows game",@"Engine\Build\BatchFiles\RunUAT.bat",
            "BuildCookRun -project="+project+" -noP4 -platform=Win64 -clientconfig=Shipping -build -cook -stage -pak -iostore -archive -archivedirectory="+Quote(staging)+" -prereqs -nodebuginfo -unattended -utf8output");
        Note("Checking the packaged Windows files");
        var targets=new[]{"Windows","WindowsNoEditor"}.Select(n=>Path.Combine(staging,n)).Where(d=>File.Exists(Path.Combine(d,"Strata.exe"))).ToArray();
        Require(targets.Length==1,"A unique packaged Windows game was not found.");
        string deliver=Directory.CreateDirectory(Path.Combine(Job,"Candidate")).FullName;
        var candidate=Path.Combine(deliver,Archive);
        Pack(targets[0],candidate+".partial");
        string hash=Digest(candidate+".partial");
        File.Move(candidate+".partial",candidate);
        File.WriteAllText(Path.Combine(deliver,"SHA256SUMS.txt"),hash+"  "+Archive+"\n",Encoding.ASCII);
        Output=Path.Combine(targets[0],"Strata.exe");
        File.AppendAllText(Report,"Archive size "+new FileInfo(candidate).Length+Environment.NewLine+"SHA-256 "+hash+Environment.NewLine);
        Note("Candidate ready for local play testing");
    }
}

public sealed class Window:Form {
    static readonly Color Ink=Color.FromArgb(19,22,25),Panel=Color.FromArgb(30,35,38),Light=Color.FromArgb(238,239,235),
        Muted=Color.FromArgb(175,184,184),Accent=Color.FromArgb(232,172,111);
    readonly TextBox project,engine;
    readonly Label status,detail;
    readonly Button build,check,play,folder,log;
    readonly ProgressBar progress;
    Prep work;
    bool busy;
    Label TextAt(string title,int x,int y,int w,int h,int size,Color color,bool bold=false){
        var item=new Label{Text=title,Location=new Point(x,y),Size=new Size(w,h),ForeColor=color,BackColor=Color.Transparent,
            Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel),UseMnemonic=false};
        Controls.Add(item);return item;
    }
    Button ActionAt(string title,int x,int y,int w,bool main,EventHandler act){
        var b=new Button{Text=title,Location=new Point(x,y),Size=new Size(w,38),FlatStyle=FlatStyle.Flat,
            BackColor=main?Accent:Panel,ForeColor=main?Ink:Light,UseVisualStyleBackColor=false,Cursor=Cursors.Hand};
        b.FlatAppearance.BorderSize=0;b.Click+=act;Controls.Add(b);return b;
    }
    TextBox LocationAt(string title,string path,int y){
        TextAt(title,338,y,420,22,14,Muted,true);
        var box=new TextBox{Text=path,Location=new Point(338,y+30),Size=new Size(346,29),BackColor=Panel,ForeColor=Light,
            BorderStyle=BorderStyle.FixedSingle,Font=new Font("Segoe UI",16,GraphicsUnit.Pixel)};
        Controls.Add(box);
        ActionAt("Browse",696,y+23,86,false,delegate{
            if(busy)return;
            using(var browse=new FolderBrowserDialog{Description=title,SelectedPath=box.Text,ShowNewFolderButton=false}){
                if(browse.ShowDialog(this)==DialogResult.OK)box.Text=browse.SelectedPath;
            }
        });
        return box;
    }
    static void Open(string path){
        try{Process.Start(new ProcessStartInfo(path){UseShellExecute=true,WorkingDirectory=Directory.Exists(path)?path:Path.GetDirectoryName(path)});}
        catch(Exception e){MessageBox.Show(e.Message,"Strata");}
    }
    public Window(){
        AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
        ClientSize=new Size(816,516);StartPosition=FormStartPosition.CenterScreen;Text="Strata   /   Windows release builder";
        FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;
        BackColor=Ink;Font=new Font("Segoe UI",14,FontStyle.Regular,GraphicsUnit.Pixel);
        DoubleBuffered=true;
        TextAt("S T R A T A",28,35,261,55,36,Light,true);
        TextAt("WINDOWS    /    1.0.0",31,93,250,32,13,Accent,true);
        TextAt("Release builder",338,28,420,38,27,Light,true);
        TextAt("Build a local Windows candidate from your installed project. Close the editor and game first. Nothing is uploaded.",338,74,443,53,15,Muted);
        project=LocationAt("Strata project folder",Path.Combine(Prep.Local,@"Oddworks\Strata"),139);
        engine=LocationAt("Unreal Engine 5.9 folder",Prep.FindEngine(),220);
        status=TextAt("Ready to check your project",338,309,451,29,16,Light,true);
        progress=new ProgressBar{Location=new Point(338,342),Size=new Size(442,4),Style=ProgressBarStyle.Marquee,Visible=false};
        Controls.Add(progress);
        detail=TextAt("Use Check launcher to copy a short report about the update settings. No source files are copied to the clipboard.",338,357,449,65,14,Muted);
        build=ActionAt("Build for Windows",338,434,158,true,StartBuild);
        check=ActionAt("Check launcher",506,434,143,false,delegate{
            try{
                if(!File.Exists(Path.Combine(project.Text,"Strata.uproject")))throw new IOException("Choose the folder containing Strata.uproject.");
                string report=Prep.ProtocolReport(project.Text);Clipboard.SetText(report);
                MessageBox.Show(report+"\nCopied to the clipboard.","Update settings");
            }catch(Exception ex){MessageBox.Show(ex.Message,"Strata");}
        });
        log=ActionAt("Open log",660,434,122,false,delegate{Open(Path.Combine(work.Job,"build.log"));});
        log.Enabled=false;
        play=ActionAt("Test game",338,434,132,true,delegate{Open(work.Output);});
        folder=ActionAt("Open candidate folder",481,434,168,false,delegate{Open(Path.Combine(work.Job,"Candidate"));});
        play.Visible=folder.Visible=false;
        FormClosing+=(s,e)=>{if(busy){e.Cancel=true;WindowState=FormWindowState.Minimized;}};
    }
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        var g=e.Graphics;float scale=ClientSize.Width/816f;g.ScaleTransform(scale,scale);
        g.SetClip(new Rectangle(0,0,303,516));g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var bg=new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0,0,303,516),Color.FromArgb(39,44,45),Color.FromArgb(92,73,58),85f))g.FillRectangle(bg,0,0,303,516);
        using(var b=new SolidBrush(Accent))g.FillEllipse(b,122,207,55,55);
        for(int layer=0;layer<13;layer++){
            var points=new List<PointF>();
            for(int x=-4;x<310;x+=3){
                double y=259+layer*19+17*Math.Sin(x*.018+layer*.43)+4*Math.Cos(x*.07-layer*.22)+Math.Sin(x*.24);
                points.Add(new PointF(x,(float)y));
            }
            points.Add(new PointF(310,518));points.Add(new PointF(-4,518));
            using(var fill=new SolidBrush(Color.FromArgb(113-layer*8,89-layer*6,70-layer*4)))g.FillPolygon(fill,points.ToArray());
            using(var line=new Pen(Color.FromArgb(72,Accent),1))g.DrawLines(line,points.ToArray());
        }
    }
    async void StartBuild(object sender,EventArgs args){
        if(busy)return;
        if(MessageBox.Show(this,"Continue only with your trusted Strata project and Unreal installation. This runs the local build tools and project scripts in a separate copy. Allow several GB of disk space. A build may take a while.","Build Strata",MessageBoxButtons.OKCancel,MessageBoxIcon.Information)!=DialogResult.OK)return;
        busy=true;project.Enabled=engine.Enabled=build.Enabled=check.Enabled=log.Enabled=false;progress.Visible=true;
        detail.Text="The original project stays in place. Closing this window minimises it while the build is running.";
        work=new Prep{Project=project.Text.Trim(),Engine=engine.Text.Trim()};
        var updates=new Progress<string>(s=>{status.Text=s;log.Enabled=File.Exists(Path.Combine(work.Job,"build.log"));});
        work.Status=s=>((IProgress<string>)updates).Report(s);
        try{
            await Task.Run(()=>work.Build(Prep.Base));
            build.Visible=check.Visible=false;play.Visible=folder.Visible=true;
            detail.Text="Open the game and verify that it loads and plays. Only the Candidate folder contains release files. Keep the project and logs private.";
        }catch(Exception ex){
            status.Text="The candidate was not completed";detail.Text=ex.Message;
            if(work.Job!=null)try{File.AppendAllText(Path.Combine(work.Job,"build.log"),ex.Message+Environment.NewLine);}catch(IOException){}
            MessageBox.Show(this,ex.Message,"Build stopped",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }finally{
            progress.Visible=false;busy=false;build.Enabled=check.Enabled=project.Enabled=engine.Enabled=true;
            log.Enabled=work.Job!=null&&File.Exists(Path.Combine(work.Job,"build.log"));
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [STAThread] public static int Main(string[] args){
        if(args.Length!=0){
            if(args.Length!=1||args[0]!="--prepare-candidate")return 2;
            var job=new Prep{Project=Path.Combine(Prep.Local,@"Oddworks\Strata"),Engine=Prep.FindEngine()};
            try{job.Build(Prep.Base);return 0;}
            catch(Exception ex){
                if(job.Job!=null)try{File.AppendAllText(Path.Combine(job.Job,"build.log"),ex.Message+Environment.NewLine);}catch(IOException){}
                return 1;
            }
        }
        SetProcessDPIAware();Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Window());return 0;
    }
}
}
