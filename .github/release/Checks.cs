using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Forms;
using ReleaseTools;
class Verify {
    static string root,project,engine;
    static int total;
    static void Check(bool ok,string text){
        if(!ok)throw new Exception(text);total++;
        Console.WriteLine("PASS "+text);
    }
    static void Deny(Action act,string text){
        try{act();}catch(InvalidDataException){Check(true,text);return;}
        throw new Exception("Unexpected acceptance: "+text);
    }
    static void Write(string path,string text){
        Directory.CreateDirectory(Path.GetDirectoryName(path));File.WriteAllText(path,text);
    }
    static void Fixture(string path){
        foreach(string name in new[]{"Strata.exe",Prep.Player})
            Write(Path.Combine(path,name),"MZ"+new string('x',5000));
        foreach(string ext in new[]{"pak","utoc","ucas"})Write(Path.Combine(path,"Strata/Content/Paks/Game."+ext),"test");
        Write(Path.Combine(path,"Manifest_UFSFiles_Win64.txt"),"not for release");
    }
    [STAThread] static int Main(string[] editorArgs){
        if(editorArgs.Length>0){
            string asset=Environment.GetEnvironmentVariable("STRATA_ASSET_FILE");
            if(!editorArgs.Contains("-run=pythonscript")||!editorArgs.Contains("-AllowCommandletRendering")||
                editorArgs.Any(a=>a.ToLowerInvariant().Contains("nullrhi"))||!File.Exists(asset)||
                Directory.GetCurrentDirectory()!=Path.GetDirectoryName(editorArgs[0]))return 19;
            File.WriteAllText(asset,"imported");return 0;
        }
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")return 1;
        Application.EnableVisualStyles();
        using(var ui=new Window()){
            ui.Show();Application.DoEvents();
            Check(ui.Controls.OfType<Button>().Any(x=>x.Visible&&x.Text=="Build for Windows")&&ui.Controls.OfType<Button>().Any(x=>x.Visible&&x.Text=="Check launcher"),"Graphical release controls open");
            using(var bmp=new Bitmap(ui.Width,ui.Height)){ui.DrawToBitmap(bmp,ui.ClientRectangle);}
            ui.Close();
        }
        root=Path.Combine(Path.GetTempPath(),"Release check "+Guid.NewGuid().ToString("N").Substring(0,8));
        project=Path.Combine(root,"Existing game");engine=Path.Combine(root,"UE 5.9");
        foreach(var file in new[]{@"Engine\Build\BatchFiles\Build.bat",@"Engine\Build\BatchFiles\RunUAT.bat",
            @"Engine\Binaries\Win64\UnrealEditor-Cmd.exe"})Write(Path.Combine(engine,file),"fixture");
        foreach(var name in new[]{"Strata.uproject","Source/Strata.Target.cs","Tools/BuildAssets.py","Saved/SaveGames/user.sav","Intermediate/Test.txt","Content/Data.bin"})
            Write(Path.Combine(project,name),"unchanged");
        Write(Path.Combine(project,"Tools/Update.py"),"Strata-updates releases/latest latest.json UNRELATED_PRIVATE_DATA");
        var report=Prep.ProtocolReport(project);
        Check(report.Contains("latest.json")&&!report.Contains("UNRELATED")&&!report.Contains(project),"Limited launcher report omits source lines and local paths");
        foreach(var bad in new[]{"../b.exe","Strata/Content/../Strata.exe","Strata/Content/Tools/a.dll","Strata/Content/Source/a.dll","Strata/Content/test.py",
            "Strata/Content/game.cpp","Strata/Content/my.key","Strata/Content/Secret.ini","Strata/Content/Test.pdb","Strata/Content/Saved/user.sav",
            "Strata/Content/AUX.dll","Strata/Content/junk.exe","C:/data","Strata/Content/a.dll:stream","Strata/Content/Strata.uproject"})
            Deny(()=>Prep.CheckPath(bad),"Reject "+bad);
        foreach(int fail in new[]{1,2,3,0}){
            int count=0;
            Prep p=new Prep{Project=project,Engine=engine};
            p.Execute=(file,args,env)=>{
                ++count;
                string staging=Path.Combine(p.Job,"Strata");
                if(!args.Contains(Path.Combine(staging,"Strata.uproject"))||args.Contains(project))throw new Exception("Wrong project");
                if(count==1&&(!args.Contains("StrataEditor Win64")||!file.EndsWith("Build.bat")))throw new Exception("Missing build");
                if(count==2){
                    if(!file.EndsWith("UnrealEditor-Cmd.exe")||args.ToLowerInvariant().Contains("nullrhi")||!args.Contains("-AllowCommandletRendering")||
                        !args.Contains("STRATA_ASSET_FILE")||env["STRATA_ASSET_FILE"]!=Path.Combine(staging,@"Tools\BuildAssets.py"))throw new Exception("Wrong commandlet");
                    File.WriteAllText(env["STRATA_ASSET_FILE"],"changed in copy only");
                }
                if(count==3){
                    if(!file.EndsWith("RunUAT.bat")||!args.Contains("-clientconfig=Shipping")||!args.Contains("-iostore")||!args.Contains("-nodebuginfo"))throw new Exception("Wrong package");
                    Fixture(Path.Combine(p.Job,@"Archive\Windows"));
                }
                return count==fail?7:0;
            };
            if(fail==0){
                p.Build(Path.Combine(root,"Builds"));
                Check(count==3&&File.Exists(p.Output),"Three simulated engine stages with rendering enabled and Shipping packaging");
                using(var zip=ZipFile.OpenRead(Path.Combine(p.Job,"Candidate",Prep.Archive)))
                    Check(zip.Entries.Count==5&&zip.GetEntry(Prep.Player)!=null,"Only runtime files reach the candidate");
                Check(!Directory.Exists(Path.Combine(p.Job,@"Strata\Saved"))&&!Directory.Exists(Path.Combine(p.Job,@"Strata\Intermediate"))&&
                    File.ReadAllText(Path.Combine(project,@"Saved\SaveGames\user.sav"))=="unchanged"&&
                    File.ReadAllText(Path.Combine(project,@"Tools\BuildAssets.py"))=="unchanged","User files untouched, no local save or cache copy");
            }else{
                Deny(()=>p.Build(Path.Combine(root,"Builds")),"Stop after failing stage "+fail);
                Check(count==fail&&!Directory.Exists(Path.Combine(p.Job,"Candidate")),"No incomplete build advertised");
            }
        }
        string batchdir=Path.Combine(engine,@"Engine\Build\BatchFiles");
        Write(Path.Combine(batchdir,"Build.bat"),"@echo off\r\nif not \"%~1\"==\"StrataEditor\" exit /b 41\r\nexit /b 0\r\n");
        Write(Path.Combine(batchdir,"RunUAT.bat"),"@echo off\r\nif not \"%~1\"==\"BuildCookRun\" exit /b 42\r\nif not exist \"Tools\\BuildAssets.py\" exit /b 43\r\nexit /b 17\r\n");
        string bin=Path.Combine(engine,@"Engine\Binaries\Win64");
        File.Copy(typeof(Verify).Assembly.Location,Path.Combine(bin,"UnrealEditor-Cmd.exe"),true);
        File.Copy(typeof(Prep).Assembly.Location,Path.Combine(bin,"Strata-Release-Builder.exe"),true);
        var real=new Prep{Project=project,Engine=engine};
        bool propagated=false;
        try{real.Build(Path.Combine(root,"Batch tests"));}catch(InvalidDataException e){propagated=e.Message.Contains("code 17.");}
        Check(propagated&&File.ReadAllText(Path.Combine(real.Job,@"Strata\Tools\BuildAssets.py"))=="imported",
              "Real Windows child processes and batch quoting in paths with spaces, simulated editor and UAT failure");
        Check(!Directory.Exists(Path.Combine(real.Job,"Candidate")),"A failed external cooker cannot produce an upload");
        Directory.Delete(root,true);
        Console.WriteLine(total+" release helper checks. Unreal and game execution simulated.");
        return 0;
    }
}