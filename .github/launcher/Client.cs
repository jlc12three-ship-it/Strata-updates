using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Reflection;

[assembly: AssemblyTitle("Strata Launcher")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace StrataUpdate {
internal sealed class Release {
    internal string Version, Hash;
    internal long Bytes;
    internal Uri Zip=>new Uri(Feed.Web+"v"+Version+"/"+Feed.Name);
    internal Uri Manifest=>new Uri(Feed.Web+"v"+Version+"/latest.json");
}
internal static class Feed {
    internal const string Api="https://api.github.com/repos/jlc12three-ship-it/Strata-updates/releases/latest";
    internal const string Web="https://github.com/jlc12three-ship-it/Strata-updates/releases/download/";
    internal const string Name="Strata-Windows-x64.zip";
    internal const long Max=2000000000L, Expanded=8000000000L;
    internal static bool VersionOK(string v) => v!=null&&Regex.IsMatch(v,@"\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z")&&
        Version.TryParse(v,out var parsed)&&parsed.Major<=65534&&parsed.Minor<=65534&&parsed.Build<=65534&&parsed>new Version(0,0,0);
    internal static bool HashOK(string s)=>s!=null&&Regex.IsMatch(s,@"\A[0-9a-f]{64}\z");
    internal static bool Newer(string v,string old)=>old==null||new Version(v)>new Version(old);
    internal static void Require(bool b,string msg="Invalid Strata release metadata."){if(!b)throw new InvalidDataException(msg);}
    static object Get(object row,string key)=>row is IDictionary<string,object> map&&map.TryGetValue(key,out var value)?value:null;
    static long Number(object o)=>o is int i?i:o is long l?l:0;
    static object Parse(byte[] bytes){
        Require(bytes.Length<=1048576);
        return new JavaScriptSerializer{MaxJsonLength=1048576,RecursionLimit=24}.DeserializeObject(new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF'));
    }
    internal static Release Discover(byte[] bytes) {
        if(bytes==null)return null;
        var row=Parse(bytes);var tag=Get(row,"tag_name") as string;
        if(!Equals(Get(row,"draft"),false)||!Equals(Get(row,"prerelease"),false))return null;
        Require(tag!=null&&tag.StartsWith("v",StringComparison.Ordinal)&&VersionOK(tag.Substring(1)));
        var v=tag.Substring(1);
        var files=Get(row,"assets") as IList;Require(files!=null);
        var allowed=new HashSet<string>(new[]{Name,"latest.json","SHA256SUMS.txt","Strata-Setup.exe"},StringComparer.Ordinal);
        var found=new HashSet<string>(StringComparer.Ordinal);
        var r=new Release{Version=v};
        foreach(object item in files){
            string n=Get(item,"name") as string,digest=Get(item,"digest") as string;
            long length=Number(Get(item,"size"));
            Require(n!=null&&allowed.Contains(n)&&found.Add(n)&&Equals(Get(item,"state"),"uploaded")&&length>0&&length<Max&&
                digest!=null&&digest.StartsWith("sha256:",StringComparison.Ordinal)&&HashOK(digest.Substring(7))&&
                Equals(Get(item,"browser_download_url"),Web+tag+"/"+n));
            if(n==Name){r.Hash=digest.Substring(7);r.Bytes=length;}
        }
        Require(found.Contains(Name)&&found.Contains("latest.json")&&found.Contains("SHA256SUMS.txt")&&HashOK(r.Hash));
        return r;
    }
    internal static void CheckManifest(Release r,byte[] bytes){
        Require(bytes!=null&&bytes.Length<=16384);
        var value=Parse(bytes) as IDictionary<string,object>;
        Require(value!=null&&value.Count==6&&Equals(Get(value,"format"),"strata.windows.1")&&Equals(Get(value,"version"),r.Version)&&
            Equals(Get(value,"file"),Name)&&Number(Get(value,"bytes"))==r.Bytes&&Equals(Get(value,"sha256"),r.Hash)&&
            Equals(Get(value,"url"),r.Zip.AbsoluteUri));
    }
    internal static bool Allowed(Uri u)=>u!=null&&u.IsAbsoluteUri&&u.Scheme=="https"&&u.Port==443&&u.UserInfo==""&&u.Fragment==""&&
        new[]{"release-assets.githubusercontent.com","objects.githubusercontent.com","github-releases.githubusercontent.com"}.Contains(u.IdnHost);
    static readonly HttpClient Http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false}){
        Timeout=Timeout.InfiniteTimeSpan};
    internal static async Task Receive(Uri start,bool missing,CancellationToken stop,Func<HttpResponseMessage,Task> consume){
        Require(start.AbsoluteUri==Api||start.AbsoluteUri.StartsWith(Web,StringComparison.Ordinal));
        Uri url=start;
        for(int hops=0;hops<4;hops++){
            using(var request=new HttpRequestMessage(HttpMethod.Get,url)){
                request.Headers.UserAgent.ParseAdd("Strata-Launcher/1.0");
                request.Headers.Accept.ParseAdd(url.AbsoluteUri==Api?"application/vnd.github+json":"application/octet-stream");
                using(var response=await Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,stop).ConfigureAwait(false)){
                    int code=(int)response.StatusCode;
                    if(code==404&&missing&&hops==0)return;
                    if(code==301||code==302||code==303||code==307||code==308){
                        url=response.Headers.Location;Require(Allowed(url),"Unexpected download address.");continue;
                    }
                    if(code!=200)throw new IOException("GitHub returned HTTP "+code+".");
                    using(stop.Register(response.Dispose))await consume(response).ConfigureAwait(false);
                    return;
                }
            }
        }
        throw new IOException("Too many release redirects.");
    }
    internal static async Task<byte[]> Small(Uri url,int limit,bool missing,CancellationToken cancel){
        using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel)){
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            byte[] result=null;
            await Receive(url,missing,deadline.Token,async r=>{
                if(r.Content.Headers.ContentLength>limit)throw new InvalidDataException("Oversized release metadata.");
                using(var input=await r.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using(var output=new MemoryStream()){
                    byte[] buffer=new byte[16384];int n;
                    while((n=await input.ReadAsync(buffer,0,buffer.Length,deadline.Token).ConfigureAwait(false))!=0){
                        Require(output.Length+n<=limit);output.Write(buffer,0,n);
                    }
                    result=output.ToArray();
                }
            }).ConfigureAwait(false);
            return result;
        }
    }
    internal static async Task<Release> Latest(CancellationToken cancel){
        var r=Discover(await Small(new Uri(Api),1048576,true,cancel).ConfigureAwait(false));
        if(r!=null)CheckManifest(r,await Small(r.Manifest,16384,false,cancel).ConfigureAwait(false));
        return r;
    }
    internal static async Task CopyPackage(Release r,Stream input,string path,CancellationToken stop,Action<string> progress){
        long total=0,mark=-1;
        bool ok=false,created=false;
        try{
            using(var sha=SHA256.Create())
            using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true)){
                created=true;byte[] buffer=new byte[131072];int n;
                while((n=await input.ReadAsync(buffer,0,buffer.Length,stop).ConfigureAwait(false))!=0){
                    total+=n;Require(total<=r.Bytes,"Download exceeded the expected length.");
                    sha.TransformBlock(buffer,0,n,buffer,0);
                    await output.WriteAsync(buffer,0,n,stop).ConfigureAwait(false);
                    long pct=total*100/r.Bytes;
                    if(pct!=mark){mark=pct;progress("Downloading   "+pct+"%");}
                }
                sha.TransformFinalBlock(Array.Empty<byte>(),0,0);
                Require(total==r.Bytes&&Hex(sha.Hash)==r.Hash,"The download did not pass SHA-256 verification.");
                output.Flush(true);ok=true;
            }
        }finally{if(created&&!ok)File.Delete(path);}
    }
    internal static async Task Download(Release r,string path,CancellationToken cancel,Action<string> progress){
        using(var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel)){
            limit.CancelAfter(TimeSpan.FromHours(2));
            await Receive(r.Zip,false,limit.Token,async response=>{
                var len=response.Content.Headers.ContentLength;
                Require(!len.HasValue||len.Value==r.Bytes,"The download length changed.");
                using(var stream=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    await CopyPackage(r,stream,path,limit.Token,progress).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }
    internal static string Hex(byte[] bytes)=>BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
    internal static string Digest(string path){using(var sha=SHA256.Create())using(var file=File.OpenRead(path))return Hex(sha.ComputeHash(file));}
}
internal sealed class Catalog {
    internal string Active,Previous,Hold;
    const string Header="STRATA-WINDOWS-1";
    static string Field(string v)=>v??"-";
    static string Value(string v){Feed.Require(v=="-"||Feed.VersionOK(v),"Invalid installation record.");return v=="-"?null:v;}
    internal static Catalog Load(string path) {
        if(!File.Exists(path)&&!File.Exists(path+".bak"))return new Catalog();
        try{return Read(path);}
        catch(Exception ex) when (ex is IOException||ex is InvalidDataException){return Read(path+".bak");}
    }
    static Catalog Read(string path){
        var text=File.ReadAllLines(path);Feed.Require(text.Length==4&&text[0]==Header,"Invalid installation record.");
        var c=new Catalog{Active=Value(text[1]),Previous=Value(text[2]),Hold=Value(text[3])};
        Feed.Require(c.Active!=c.Previous||c.Active==null,"Invalid rollback record.");return c;
    }
    internal void Save(string path){
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            File.WriteAllLines(temp,new[]{Header,Field(Active),Field(Previous),Field(Hold)},Encoding.ASCII);
            if(File.Exists(path))File.Replace(temp,path,path+".bak");else File.Move(temp,path);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
internal sealed class Install {
    internal const string Player="Strata/Binaries/Win64/Strata-Win64-Shipping.exe";
    const string Index="runtime.sha256", Receipt="package.sha256";
    readonly string root;
    string Versions=>Path.Combine(root,"Versions");
    string State=>Path.Combine(root,"catalog.txt");
    internal Catalog Current{get;private set;}
    internal Install(string root){
        this.root=root;
        Directory.CreateDirectory(root);PlainParents(root);Directory.CreateDirectory(Versions);PlainParents(Versions);
        foreach(string f in new[]{State,State+".bak"})if(File.Exists(f))Plain(f);
        Current=Catalog.Load(State);
    }
    static void Plain(string path){Feed.Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"Unexpected linked file or folder.");}
    static void PlainParents(string path){for(DirectoryInfo p=new DirectoryInfo(path);p!=null;p=p.Parent)if(p.Exists)Plain(p.FullName);}
    internal string Slot(string version){Feed.Require(Feed.VersionOK(version));return Path.Combine(Versions,version);}
    internal static void Member(string name){
        Feed.Require(name.Length>0&&name.Length<230,"Unexpected archive path.");
        foreach(string part in name.Split('/')){
            Feed.Require(part.Length>0&&part.Trim()==part&&!part.StartsWith(".")&&!part.EndsWith(".")&&part.IndexOfAny(Path.GetInvalidFileNameChars())<0&&
                !Regex.IsMatch(part,@"(?i)^(?:con|aux|prn|nul|com\d|lpt\d)(?:\.|$)|^(?:source|tools|config|intermediate|logs|saved|secrets)$"),"Unsafe archive path.");
        }
        Feed.Require(new[]{"Strata.exe",Player,"Engine/Binaries/Win64/CrashReportClient.exe","Engine/Extras/Redist/en-us/UEPrereqSetup_x64.exe"}.Contains(name)||
            Regex.IsMatch(name,@"\A(?:Engine|Strata)/(?:Binaries|Content|Plugins|Shaders|Programs|Extras)/.+\.(?i:dll|pak|utoc|ucas|sig|bin|dat|locres|locmeta|png|ico|ttf|otf|uplugin|ushaderbytecode|upipelinecache|res|icu|tps|manifest|licenses|metallib|ushadercode|ushadercache|modules|bmp|cur|spv|nvngx|bik|bk2|mp4|webm|usfbin)\z"),
            "Not a compiled game runtime file.");
    }
    static void Pe64(string file){
        using(var f=File.OpenRead(file))using(var reader=new BinaryReader(f)){
            Feed.Require(f.Length>=4096&&reader.ReadUInt16()==0x5a4d,"Invalid Windows player.");
            f.Position=60;int offset=reader.ReadInt32();Feed.Require(offset>=64&&offset<=f.Length-26);
            f.Position=offset;Feed.Require(reader.ReadUInt32()==0x4550&&reader.ReadUInt16()==0x8664,"Expected x64 runtime.");
            f.Position=offset+24;Feed.Require(reader.ReadUInt16()==0x20b,"Expected x64 runtime.");
        }
    }
    static string IndexLine(string hash,string name)=>hash+"  "+name;
    static void Layout(IEnumerable<string> paths,string folder){
        var names=paths.ToArray();
        foreach(string exe in new[]{"Strata.exe",Player}){
            Feed.Require(names.Contains(exe),"Missing Windows game executable.");
            Pe64(Path.Combine(folder,exe));
        }
        foreach(string ext in new[]{".pak",".ucas",".utoc"})
            Feed.Require(names.Any(n=>n.StartsWith("Strata/Content/Paks/",StringComparison.Ordinal)&&n.EndsWith(ext,StringComparison.Ordinal)&&new FileInfo(Path.Combine(folder,n)).Length>0),"Missing cooked runtime data.");
    }
    internal void Verify(string v){
        string slot=Slot(v);PlainParents(slot);
        string index=Path.Combine(slot,Index);Plain(index);
        var receipt=Path.Combine(slot,Receipt);Plain(receipt);
        Feed.Require(Feed.HashOK(File.ReadAllText(receipt).Trim()),"Invalid package receipt.");
        Feed.Require(new FileInfo(index).Length<12000000,"Oversized runtime record.");
        var lines=File.ReadAllLines(index);Feed.Require(lines.Length>0&&lines.Length<=25000);
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var line in lines){
            Feed.Require(line.Length>66&&line.Substring(64,2)=="  "&&Feed.HashOK(line.Substring(0,64)));
            string name=line.Substring(66);Member(name);Feed.Require(paths.Add(name));
            string file=Path.Combine(slot,name);PlainParents(Path.GetDirectoryName(file));Plain(file);
            Feed.Require(Feed.Digest(file)==line.Substring(0,64),"A runtime file has changed.");
        }
        Layout(paths,slot);
        // Reject extra runtime code and content, including DLLs added after extraction.
        void Walk(string dir){
            Plain(dir);
            foreach(var sub in Directory.GetDirectories(dir))Walk(sub);
            foreach(var file in Directory.GetFiles(dir)){
                Plain(file);var relative=file.Substring(slot.Length+1).Replace('\\','/');
                Feed.Require(relative==Index||relative==Receipt||paths.Contains(relative),"An unexpected file was found in the game runtime.");
            }
        }
        Walk(slot);
    }
    internal void Stage(Release release,string package,CancellationToken stop,Action<string> progress){
        Feed.Require(Feed.VersionOK(release.Version)&&Feed.HashOK(release.Hash)&&release.Bytes>0&&release.Bytes<Feed.Max);
        Feed.Require(new FileInfo(package).Length==release.Bytes&&Feed.Digest(package)==release.Hash,"Package integrity check failed.");
        string target=Slot(release.Version);
        if(Directory.Exists(target)){
            PlainParents(target);
            string marker=Path.Combine(target,Receipt);
            if(File.Exists(marker)){Plain(marker);Feed.Require(File.ReadAllText(marker).Trim()==release.Hash,"The archive changed without a version increase.");}
            string old=Path.Combine(Versions,".repair-"+Guid.NewGuid().ToString("N"));
            // Preserve the damaged version until the replacement has passed every check.
            StageInto(release,package,stop,progress,target,old);return;
        }
        StageInto(release,package,stop,progress,target,null);
    }
    void StageInto(Release release,string package,CancellationToken stop,Action<string> progress,string target,string old){
        string stage=Path.Combine(Versions,".stage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(stage);
        bool moved=false;
        try {
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var records=new List<string>();
            using(var archive=ZipFile.OpenRead(package)){
                Feed.Require(archive.Entries.Count>0&&archive.Entries.Count<=25000,"Too many archive entries.");
                long expanded=0;int done=0;
                foreach(var entry in archive.Entries){
                    stop.ThrowIfCancellationRequested();
                    string name=entry.FullName;Member(name);
                    int attr=entry.ExternalAttributes;
                    Feed.Require(names.Add(name)&&((attr>>16)&0xf000)!=0xa000&&(attr&0x400)==0,"Duplicate or linked archive entry.");
                    expanded=checked(expanded+entry.Length);
                    Feed.Require(expanded<Feed.Expanded,"Oversized package.");
                    string file=Path.Combine(stage,name);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));PlainParents(Path.GetDirectoryName(file));
                    using(var input=entry.Open())using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                        byte[] buffer=new byte[131072];int n;long count=0;
                        while((n=input.Read(buffer,0,buffer.Length))>0){
                            stop.ThrowIfCancellationRequested();count+=n;Feed.Require(count<=entry.Length);output.Write(buffer,0,n);
                        }
                        Feed.Require(count==entry.Length);
                    }
                    records.Add(IndexLine(Feed.Digest(file),name));
                    if(++done%10==0)progress("Verifying files   "+done+" / "+archive.Entries.Count);
                }
            }
            Layout(names,stage);File.WriteAllLines(Path.Combine(stage,Index),records,Encoding.UTF8);
            File.WriteAllText(Path.Combine(stage,Receipt),release.Hash,Encoding.ASCII);
            stop.ThrowIfCancellationRequested();
            if(old!=null)Directory.Move(target,old);
            try{Directory.Move(stage,target);moved=true;Verify(release.Version);}
            catch{
                if(moved){Directory.Move(target,stage);moved=false;}
                if(old!=null)Directory.Move(old,target);
                throw;
            }
        }finally{
            if(!moved&&Directory.Exists(stage))Directory.Delete(stage,true);
        }
    }
    internal void Use(string version){
        Verify(version);
        var next=new Catalog{Active=version,Previous=Current.Active,Hold=null};
        if(Current.Active==version)return;
        next.Save(State);Current=next;
    }
    internal void Hold(string v) {
        var next=new Catalog{Active=Current.Active,Previous=Current.Previous,Hold=v};next.Save(State);Current=next;
    }
    internal void Rollback(){
        Feed.Require(Current.Previous!=null,"No previous working build.");
        Verify(Current.Previous);
        var next=new Catalog{Active=Current.Previous,Previous=Current.Active,Hold=Current.Active};
        next.Save(State);Current=next;
    }
    internal bool Available(string version)=>version!=null&&Directory.Exists(Slot(version));
    internal bool Has(Release r){
        if(!Available(r.Version))return false;
        try{
            PlainParents(Slot(r.Version));
            var marker=Path.Combine(Slot(r.Version),Receipt);Plain(marker);
            if(File.ReadAllText(marker).Trim()!=r.Hash)return false;
            Verify(r.Version);return true;
        }catch(Exception ex) when(ex is IOException||ex is UnauthorizedAccessException||ex is InvalidDataException){return false;}
    }
    internal Process Launch(string version){
        Verify(version);
        string file=Path.Combine(Slot(version),Player);
        var settings=new ProcessStartInfo(file,"-SaveToUserDir"){WorkingDirectory=Path.GetDirectoryName(file),UseShellExecute=false};
        foreach(string key in new[]{"GH_TOKEN","GITHUB_TOKEN","ASTROPATCH_READ_TOKEN"})settings.EnvironmentVariables.Remove(key);
        return Process.Start(settings);
    }
    // A newly staged version is committed only after the actual Windows game window exists
    // and the child remains alive for four seconds. This is a startup check, not a gameplay test.
    internal static async Task<bool> Ready(Process p,CancellationToken stop,int seconds=120){
        var clock=Stopwatch.StartNew();long seen=-1;
        while(clock.Elapsed.TotalSeconds<seconds){
            stop.ThrowIfCancellationRequested();p.Refresh();
            if(p.HasExited)return false;
            if(p.MainWindowHandle!=IntPtr.Zero){
                if(seen<0)seen=clock.ElapsedMilliseconds;
                if(clock.ElapsedMilliseconds-seen>=4000)return true;
            }
            else seen=-1;
            await Task.Delay(250,stop).ConfigureAwait(false);
        }
        return false;
    }
    internal void Prerequisites(string v){
        string file=Path.Combine(Slot(v),"Engine/Extras/Redist/en-us/UEPrereqSetup_x64.exe");
        if(!File.Exists(file))return;
        var marker=Path.Combine(root,"prereq.txt");
        string hash=Feed.Digest(file);
        if(File.Exists(marker)){Plain(marker);if(File.ReadAllText(marker).Trim()==hash)return;}
        using(var p=Process.Start(new ProcessStartInfo(file,"/quiet /norestart"){UseShellExecute=true})){
            Feed.Require(p!=null,"Windows did not start prerequisite setup.");
            p.WaitForExit();
            if(p.ExitCode==3010)throw new IOException("Windows needs a restart to finish installing the game prerequisites.");
            Feed.Require(p.ExitCode==0,"Prerequisite setup stopped with exit code "+p.ExitCode+".");
        }
        File.WriteAllText(marker,hash,Encoding.ASCII);
    }
}

internal sealed class MainWindow:Form {
    readonly Install game;
    readonly string data;
    readonly Label current,available,status;
    readonly Button check,play,rollback,repair,cancel,logs;
    readonly ProgressBar progress;
    CancellationTokenSource work;
    Process child;
    bool gameRunning;
    static readonly Color Ink=Color.FromArgb(19,22,25),Panel=Color.FromArgb(29,33,36),Accent=Color.FromArgb(232,172,111),
        Light=Color.FromArgb(240,240,236),Muted=Color.FromArgb(166,174,176);
    internal MainWindow(string folder,bool launchOnOpen){
        data=folder;game=new Install(folder);
        AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
        Text="Strata";StartPosition=FormStartPosition.CenterScreen;
        ClientSize=new Size(820,507);FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;
        BackColor=Ink;Font=new Font("Segoe UI",14,FontStyle.Regular,GraphicsUnit.Pixel);
        DoubleBuffered=true;
        LabelAt("S T R A T A",30,34,260,58,35,Light,true);
        LabelAt("Windows launcher   /   1.0.0",31,98,265,25,14,Accent);
        LabelAt("Strata",343,33,430,49,32,Light,true);
        current=LabelAt("",343,96,447,30,17,Light,true);
        available=LabelAt("",343,129,447,28,15,Muted);
        status=LabelAt("Ready to check GitHub",343,211,447,95,17,Light);
        progress=new ProgressBar{Location=new Point(343,308),Size=new Size(447,5),Style=ProgressBarStyle.Marquee,Visible=false};
        Controls.Add(progress);
        check=ButtonAt("Check & play",343,355,138,true,async(s,e)=>await Run(true,false));
        play=ButtonAt("Play offline",492,355,138,false,async(s,e)=>await Run(false,false));
        repair=ButtonAt("Verify & repair",641,355,149,false,async(s,e)=>await Run(true,true));
        rollback=ButtonAt("Roll back",343,402,138,false,async(s,e)=>await Undo());
        cancel=ButtonAt("Cancel check",492,402,138,false,(s,e)=>work?.Cancel());
        logs=ButtonAt("Open logs",641,402,149,false,(s,e)=>{
            try{Process.Start(new ProcessStartInfo(Path.Combine(data,"Logs")){UseShellExecute=true});}catch{ShowStatus("The log folder is unavailable.");}
        });
        LabelAt("Compiled Windows builds   /   GitHub",343,469,447,24,13,Muted);
        Directory.CreateDirectory(Path.Combine(data,"Logs"));
        RefreshState();
        if(launchOnOpen)Shown+=async(s,e)=>await Run(true,false);
        FormClosing+=(s,e)=>{if(work!=null){e.Cancel=true;work.Cancel();WindowState=FormWindowState.Minimized;}
            else if(gameRunning){e.Cancel=true;WindowState=FormWindowState.Minimized;}};
    }
    Label LabelAt(string v,int x,int y,int width,int height,int size,Color color,bool bold=false){
        var l=new Label{Text=v,Location=new Point(x,y),Size=new Size(width,height),ForeColor=color,BackColor=Color.Transparent,
            Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel),UseMnemonic=false};
        Controls.Add(l);return l;
    }
    Button ButtonAt(string v,int x,int y,int w,bool primary,EventHandler click){
        var b=new Button{Text=v,Location=new Point(x,y),Size=new Size(w,38),FlatStyle=FlatStyle.Flat,
            BackColor=primary?Accent:Panel,ForeColor=primary?Ink:Light,UseVisualStyleBackColor=false,Cursor=Cursors.Hand};
        b.FlatAppearance.BorderSize=0;b.Click+=click;Controls.Add(b);return b;
    }
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        var g=e.Graphics;float scale=ClientSize.Width/820f;g.ScaleTransform(scale,scale);g.SetClip(new Rectangle(0,0,310,507));
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var bg=new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0,0,310,507),Color.FromArgb(41,47,49),Color.FromArgb(91,70,58),86f))
            g.FillRectangle(bg,0,0,310,507);
        using(var circle=new SolidBrush(Accent))g.FillEllipse(circle,125,197,56,56);
        for(int y=0;y<13;y++){
            var points=new List<PointF>();
            for(int x=-4;x<317;x+=3)points.Add(new PointF(x,(float)(249+y*19+15*Math.Sin(x*.018+y*.43)+4*Math.Cos(x*.07-y*.22))));
            points.Add(new PointF(317,509));points.Add(new PointF(-4,509));
            using(var fill=new SolidBrush(Color.FromArgb(114-y*8,90-y*6,71-y*4)))g.FillPolygon(fill,points.ToArray());
            using(var line=new Pen(Color.FromArgb(72,Accent),1))g.DrawLines(line,points.ToArray());
        }
    }
    void Log(string text){
        try{
            var file=Path.Combine(data,"Logs","launcher.log");
            if(File.Exists(file)&&new FileInfo(file).Length>524288){File.Copy(file,file+".1",true);File.Delete(file);}
            File.AppendAllText(file,DateTime.Now.ToString("s")+" "+text.Replace('\r',' ').Replace('\n',' ')+Environment.NewLine);
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    void ShowStatus(string text){status.Text=text;Log(text);}
    string Explain(Exception e){
        if(e is OperationCanceledException)return "Check cancelled.";
        if(e is InvalidDataException)return e.Message;
        return "Could not complete the operation. Check storage, network and Windows permissions ("+e.GetType().Name+").";
    }
    void RefreshState(){
        current.Text="Installed   /   "+(game.Current.Active??"No compiled game yet");
        available.Text=game.Current.Hold==null?"Updates   /   Public stable channel":"Held update   /   "+game.Current.Hold;
        bool idle=work==null&&!gameRunning;
        check.Enabled=idle;play.Enabled=idle&&game.Current.Active!=null;
        rollback.Enabled=idle&&game.Current.Previous!=null;repair.Enabled=idle;cancel.Enabled=work!=null;
        progress.Visible=work!=null;
    }
    async Task Undo(){
        if(work!=null||gameRunning)return;
        if(MessageBox.Show(this,"Restore the previous verified build and hold the replaced version? Your local game data stays in place.",
            "Strata rollback",MessageBoxButtons.OKCancel,MessageBoxIcon.Information)!=DialogResult.OK)return;
        work=new CancellationTokenSource();RefreshState();
        try{await Task.Run(()=>game.Rollback());ShowStatus("Restored "+game.Current.Active+".");}
        catch(Exception e){ShowStatus(Explain(e));}
        finally{work.Dispose();work=null;RefreshState();}
    }
    async Task Run(bool online,bool forceRepair){
        if(work!=null||gameRunning)return;
        // Guard installations even when the existing game was started outside this launcher.
        foreach(var p in Process.GetProcessesByName("Strata-Win64-Shipping"))
            using(p){ShowStatus("Close the currently running Strata game before checking or launching.");return;}
        var session=work=new CancellationTokenSource();
        var stop=session.Token;RefreshState();
        string candidate=null,notice=null;
        var updates=new Progress<string>(value=>{if(work==session)status.Text=value;});
        try{
            if(online){
                ShowStatus("Checking GitHub for a stable Windows release...");
                try{
                    var release=await Feed.Latest(stop);
                    if(release==null)notice="The first compiled Windows release has not been published.";
                    else{
                        available.Text="Available   /   "+release.Version;
                        bool newer=Feed.Newer(release.Version,game.Current.Active);
                        bool same=release.Version==game.Current.Active;
                        bool allowed=release.Version!=game.Current.Hold||forceRepair;
                        if((newer||forceRepair&&same)&&allowed){
                            ShowStatus("Preparing "+release.Version+"...");
                            if(!await Task.Run(()=>game.Has(release))){
                                var drive=new DriveInfo(Path.GetPathRoot(data));
                                if(drive.AvailableFreeSpace<release.Bytes+Feed.Expanded)throw new InvalidDataException("Free more disk space to stage a verified update.");
                                string cache=Path.Combine(data,Guid.NewGuid().ToString("N")+".download");
                                try{
                                    await Feed.Download(release,cache,stop,v=>((IProgress<string>)updates).Report(v));
                                    ShowStatus("Extracting and verifying "+release.Version+"...");
                                    await Task.Run(()=>game.Stage(release,cache,stop,v=>((IProgress<string>)updates).Report(v)));
                                }finally{if(File.Exists(cache))File.Delete(cache);}
                            }
                            candidate=release.Version;
                        }else if(!allowed)notice="Version "+release.Version+" is on hold. Verify & repair allows a retry.";
                        else notice="The installed version is current.";
                    }
                }catch(Exception e) when (!(e is OperationCanceledException)){
                    notice=Explain(e)+" The existing installation was preserved.";
                }
            }
            stop.ThrowIfCancellationRequested();
            string version=candidate??game.Current.Active;
            if(version==null){ShowStatus(notice??"No verified offline installation is available.");return;}
            if(notice!=null)Log(notice);
            ShowStatus((candidate!=null?"Starting new version ":"Starting installed version ")+version+"...");
            try{
                await Task.Run(()=>game.Verify(version));
                await Task.Run(()=>game.Prerequisites(version));
                stop.ThrowIfCancellationRequested();
                child=await Task.Run(()=>game.Launch(version));
                Feed.Require(child!=null,"Windows could not start Strata.");
                gameRunning=true;RefreshState();
                if(!await Install.Ready(child,stop)){
                    if(!child.HasExited){
                        if(candidate!=null)game.Hold(candidate);
                        ShowStatus("The game is running but did not report a ready window. Close it and check the game logs.");
                        await WaitChild();return;
                    }
                    throw new InvalidDataException("The game exited before its startup check completed.");
                }
                if(candidate!=null)await Task.Run(()=>game.Use(version));
                RefreshState();ShowStatus("Running Strata "+version+".");
                WindowState=FormWindowState.Minimized;
                await WaitChild();
                WindowState=FormWindowState.Normal;ShowStatus("Strata closed. Ready to play.");
            }catch(Exception e) when (!(e is OperationCanceledException)){
                if(child!=null&&!child.HasExited){
                    ShowStatus(Explain(e)+" Close the game before retrying.");await WaitChild();return;
                }
                if(candidate!=null)game.Hold(candidate);
                if(candidate!=null&&game.Current.Active!=null&&game.Current.Active!=candidate){
                    ShowStatus("New version did not start. Restoring the previous game.");
                    child=await Task.Run(()=>game.Launch(game.Current.Active));
                    gameRunning=true;
                    if(child!=null)await WaitChild();
                    ShowStatus("Previous version retained. The unsuccessful update is on hold.");
                }else if(candidate==null&&game.Current.Previous!=null){
                    ShowStatus("Installed version could not start. Use Roll back to restore the previous verified build.");
                }else ShowStatus(Explain(e));
            }
        }catch(OperationCanceledException){
            // Do not kill a game or prerequisite installer just because the user cancels a download.
            if(child!=null&&!child.HasExited){ShowStatus("Waiting for the running game to close.");await WaitChild();}
            ShowStatus("Check cancelled. Existing installation preserved.");
        }catch(Exception e){ShowStatus(Explain(e));}
        finally{
            if(child!=null){child.Dispose();child=null;}
            gameRunning=false;work=null;session.Dispose();RefreshState();
        }
    }
    async Task WaitChild(){
        if(child==null)return;
        await Task.Run(()=>child.WaitForExit());
        Log("Game process exited with code "+child.ExitCode);
        child.Dispose();child=null;gameRunning=false;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]static extern bool SetProcessDPIAware();
    [STAThread] public static int Main(){
        using(var singleton=new Mutex(true,@"Local\Strata.Compiled.Launcher.1",out bool first)){
            if(!first){MessageBox.Show("Strata is already checking updates or running.","Strata");return 0;}
            try{
                SetProcessDPIAware();Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                string folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"Oddworks\Strata-Windows");
                using(var form=new MainWindow(folder,true))Application.Run(form);
                return 0;
            }catch(Exception e){MessageBox.Show("The launcher could not start. Existing game and saves were kept. "+e.GetType().Name,"Strata");return 1;}
            finally{singleton.ReleaseMutex();}
        }
    }
}
}
