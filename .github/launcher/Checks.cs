using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace StrataUpdate {
internal static class Checks {
    static int passed;
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);passed++;Console.WriteLine("PASS "+message);}
    static void Deny(Action f,string msg){
        try{f();}catch(InvalidDataException){Check(true,msg);return;}
        throw new Exception("Unexpected acceptance: "+msg);
    }
    static string Json(object o)=>new JavaScriptSerializer().Serialize(o);
    static byte[] Bytes(object o)=>Encoding.UTF8.GetBytes(Json(o));
    static Release Pack(string folder,string v,string fixture,string extra=null){
        var file=Path.Combine(folder,v+".zip");
        using(var zip=ZipFile.Open(file,ZipArchiveMode.Create)){
            zip.CreateEntryFromFile(fixture,"Strata.exe");
            zip.CreateEntryFromFile(fixture,Install.Player);
            foreach(string ext in new[]{".pak",".ucas",".utoc"}){
                using(var entry=zip.CreateEntry("Strata/Content/Paks/test"+ext).Open())entry.WriteByte(42);
            }
            if(extra!=null)using(var entry=zip.CreateEntry(extra).Open())entry.WriteByte(42);
        }
        return new Release{Version=v,Bytes=new FileInfo(file).Length,Hash=Feed.Digest(file)};
    }
    static Process Start(Install m,string v,bool ready){
        var child=m.Launch(v);
        bool result=Install.Ready(child,CancellationToken.None,25).GetAwaiter().GetResult();
        if(result!=ready){if(!child.HasExited){child.CloseMainWindow();child.WaitForExit(5000);}child.Dispose();throw new Exception("Unexpected fixture startup");}
        return child;
    }
    static void Close(Process child){
        using(child){
            if(!child.HasExited){Check(child.CloseMainWindow()&&child.WaitForExit(5000),"Fixture closed cleanly");}
        }
    }
    [STAThread] static int Main(){
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")return 2;
        string root=Path.Combine(Path.GetTempPath(),"Strata Windows QA "+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            string bin=AppDomain.CurrentDomain.BaseDirectory;
            string fixture=Path.Combine(bin,"Fixture.exe"),bad=Path.Combine(bin,"BadFixture.exe");
            string game=Path.Combine(root,"Managed game"),old=Path.Combine(root,"Legacy Saved");
            Directory.CreateDirectory(old);
            string save=Path.Combine(old,"data.sav");File.WriteAllText(save,"keep");
            var one=Pack(root,"0.2.8",fixture);var two=Pack(root,"0.2.10",fixture);var three=Pack(root,"0.2.11",bad);
            object Asset(string n)=>new{name=n,state="uploaded",size=one.Bytes,digest="sha256:"+one.Hash,browser_download_url=Feed.Web+"v"+one.Version+"/"+n};
            var assets=new[]{Asset(Feed.Name),Asset("latest.json"),Asset("SHA256SUMS.txt")};
            byte[] Row(string tag,bool draft=false,bool pre=false,object[] files=null)=>Bytes(new{tag_name=tag,draft,prerelease=pre,assets=files??assets});
            var found=Feed.Discover(Row("v0.2.8"));Check(found.Version==one.Version&&found.Hash==one.Hash&&found.Bytes==one.Bytes,"Stable GitHub release metadata");
            var manifest=new{format="strata.windows.1",version=one.Version,file=Feed.Name,bytes=one.Bytes,sha256=one.Hash,url=one.Zip.AbsoluteUri};
            Feed.CheckManifest(found,Bytes(manifest));
            Check(Feed.Discover(Row("tools-v1.0.0",pre:true))==null&&Feed.Discover(Row("v0.2.8",draft:true))==null&&Feed.Discover(null)==null,"Skip draft, prerelease and empty feed");
            Deny(()=>Feed.Discover(Row("v0.02.8")),"Reject malformed version");
            Deny(()=>Feed.Discover(Row("v0.2.8",files:assets.Take(2).ToArray())),"Reject incomplete feed");
            Deny(()=>Feed.Discover(Row("v0.2.8",files:assets.Concat(assets).ToArray())),"Reject duplicate assets");
            Deny(()=>Feed.CheckManifest(found,Bytes(new{format="strata.windows.1",version=one.Version,file=Feed.Name,bytes=one.Bytes,sha256=one.Hash,url="https://example.invalid/binary.zip"})),"Reject unexpected manifest URL");
            Check(Feed.Newer("0.2.10","0.2.8")&&!Feed.Newer("0.2.8","0.2.10")&&!Feed.Newer("0.2.8","0.2.8"),"Numeric version ordering and downgrade prevention");
            Check(Feed.Allowed(new Uri("https://release-assets.githubusercontent.com/asset"))&&!Feed.Allowed(new Uri("http://release-assets.githubusercontent.com/asset"))&&!Feed.Allowed(new Uri("https://release-assets.githubusercontent.com.invalid/asset")),"HTTPS redirects restricted");
            string downloaded=Path.Combine(root,"test.download");
            using(var input=File.OpenRead(Path.Combine(root,one.Version+".zip")))Feed.CopyPackage(one,input,downloaded,CancellationToken.None,_=>{}).GetAwaiter().GetResult();
            Check(Feed.Digest(downloaded)==one.Hash,"Package download checksum and size");
            string corrupt=Path.Combine(root,"corrupt.download");
            using(var input=new MemoryStream(new byte[]{0,1,2}))Deny(()=>Feed.CopyPackage(one,input,corrupt,CancellationToken.None,_=>{}).GetAwaiter().GetResult(),"Truncated download refused");
            Check(!File.Exists(corrupt),"Failed download removed");
            var manager=new Install(game);
            void Stage(Release r)=>manager.Stage(r,Path.Combine(root,r.Version+".zip"),CancellationToken.None,_=>{});
            manager.Stage(one,downloaded,CancellationToken.None,_=>{});
            Check(manager.Current.Active==null,"Staged game stays inactive until it starts");
            using(var child=Start(manager,one.Version,true)){manager.Use(one.Version);Check(manager.Current.Active==one.Version,"Windows executable readiness commits first version");child.CloseMainWindow();child.WaitForExit(5000);}
            Stage(two);
            var exe=Path.Combine(manager.Slot(two.Version),Install.Player);
            Check(manager.Current.Active==one.Version&&manager.Has(two),"Next release verified separately");
            using(var child=Start(manager,two.Version,true)){manager.Use(two.Version);child.CloseMainWindow();child.WaitForExit(5000);}
            manager=new Install(game);
            Check(manager.Current.Active==two.Version&&manager.Current.Previous==one.Version,"Update and previous build survive launcher restart");
            Stage(three);
            Close(Start(manager,three.Version,false));manager.Hold(three.Version);
            manager=new Install(game);
            Check(manager.Current.Active==two.Version&&manager.Current.Hold==three.Version,"Failed Windows startup keeps previous working game");
            manager.Rollback();
            Check(manager.Current.Active==one.Version&&manager.Current.Hold==two.Version,"Manual rollback holds replaced release");
            Close(Start(manager,one.Version,true));
            File.AppendAllText(exe,"damage");
            Check(!manager.Has(two),"Tamper detected in installed executable");
            Stage(two);manager.Verify(two.Version);
            Check(manager.Has(two)&&manager.Current.Active==one.Version,"Repair stages verified files without changing working game");
            var traversal=Pack(root,"0.2.12",fixture,"../escape.dll");
            Deny(()=>Stage(traversal),"Reject archive traversal");
            var privateFile=Pack(root,"0.2.13",fixture,"Strata/Source/file.cpp");
            Deny(()=>Stage(privateFile),"Reject game source from compiled archive");
            var altered=Pack(root,"0.2.14",fixture);
            altered.Hash=new string('0',64);
            Deny(()=>Stage(altered),"Reject corrupt archive");
            var unknown=Path.Combine(manager.Slot(one.Version),"Strata","Binaries","Win64","unexpected.dll");File.WriteAllText(unknown,"bad");
            Deny(()=>manager.Verify(one.Version),"Reject added runtime files");
            File.Delete(unknown);manager.Verify(one.Version);
            Check(File.ReadAllText(save)=="keep","Legacy saves remain independent");
            var v=Pack(root,"0.2.15",fixture);
            using(var stop=new CancellationTokenSource()){
                stop.Cancel();bool cancelled=false;
                try{manager.Stage(v,Path.Combine(root,v.Version+".zip"),stop.Token,_=>{});}catch(OperationCanceledException){cancelled=true;}
                Check(cancelled&&!manager.Available(v.Version)&&manager.Current.Active==one.Version,"Cancelled extraction keeps working version");
            }
            using(var window=new MainWindow(Path.Combine(root,"UI preview"),false)){
                window.Show();Application.DoEvents();
                Check(window.Controls.OfType<Button>().Any(x=>x.Text=="Check & play"&&x.Visible),"Launcher graphical controls render");
                window.Close();
            }
            var live=Feed.Latest(CancellationToken.None).GetAwaiter().GetResult();
            Check(live==null,"Anonymous public GitHub client reaches empty game channel without authentication");
            Console.WriteLine(passed+" launcher checks. Actual Windows process tested with disposable fixture; no Unreal game built.");
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
        finally{Directory.Delete(root,true);}
    }
}
}
