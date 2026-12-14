using BatchZip.Core;
using BatchZip.Infrastructure;
using System.Diagnostics;

static partial class HostTests
{
    static void VerifyTree(string file,string source,string log){
        var target=Path.Combine(log,"extract");
        Check(!Directory.Exists(target),"existing extraction path");
        foreach(string op in new[]{"t","x"}){
            var args=op=="x"?new[]{"x",file,"-o"+target,"-bso0","-bsp0"}:new[]{"t",file,"-bso0","-bsp0"};
            using var z=new OwnedProcess(SevenZip.Detect(),args,log);
            var stdout=HostLink.Threaded(()=>HostLink.Drain(z.Output));
            
            Check(z.Child.WaitForExit(180000),"verify timeout");
            stdout.Wait();
            File.AppendAllText(Path.Combine(log,"verify.log"),$"{op} {file} exit={z.Child.ExitCode} {stdout.Result}\n");
            Check(z.Child.ExitCode==0,"7z "+op);
        }
        string[] Names(string dir)=>Directory.EnumerateFileSystemEntries(dir,"*",SearchOption.AllDirectories)
            .Select(f=>Path.GetRelativePath(dir,f)).Order(StringComparer.Ordinal).ToArray();
        var entries=Names(source);
        Check(Names(target).SequenceEqual(entries),"relative paths or count");
        using var manifest=new StreamWriter(Path.Combine(log,"sha.tsv"));
        foreach(var item in entries){
            string a=Path.Combine(source,item),b=Path.Combine(target,item);
            if(Directory.Exists(a)){Check(Directory.Exists(b),"directory");manifest.WriteLine(item+"\tdir");continue;}
            string sha=Hash(a),other=Hash(b);
            Check(sha==other,"checksum");
            manifest.WriteLine($"{item}\t{sha}\t{other}");

        }
    }

    static async Task Suite(string root,string tiny,string big)
    {
        int total=0,failed=0;
        async Task Case(string name,Func<string,Task> test)
        {
            total++;
            try
            {
                await test(Directory.CreateDirectory(Path.Combine(root,name)).FullName);
                Check(OwnedProcess.ActiveJobs==0,"active jobs");
                Console.WriteLine($"PASS {name}");
            }
            catch(Exception e){failed++;Console.WriteLine($"FAIL {name} {e}");}
        }
        foreach(string mode in new[]{"version","bad","oversize","truncated","outclosed","eof","duplicate","final"})
            await Case("raw-"+mode,d=>Raw(d,big,mode));
        foreach(string mode in new[]{"badout","shortout","wrongid","exit-zero","stale","burst","stall","storm"})
            await Case("sim-"+mode,d=>Substitute(d,tiny,mode));
        foreach(string mode in new[]{"race","cancel","failure"})
            await Case("peer-"+mode,d=>Pair(d,mode));

        foreach(string fmt in new[]{"zip","7z"})
            await Case("tree-"+fmt,async d=>{
                string src=Directory.CreateDirectory(Path.Combine(d,"source")).FullName;
                string tree=Directory.CreateDirectory(Path.Combine(src,"文件 夹")).FullName;
                Directory.CreateDirectory(Path.Combine(tree,"empty folder"));
                var rnd=new Random(12);
                foreach(string name in new[]{"a","b"}){
                    string sub=Directory.CreateDirectory(Path.Combine(tree,name)).FullName;
                    var data=new byte[1<<20];
                    rnd.NextBytes(data);
                    File.WriteAllBytes(Path.Combine(sub,"文件 1"),data);
                }
                File.WriteAllBytes(Path.Combine(tree,"zero"),[]);
                var runner=new HostRunner(d,fmt,fmt=="zip"?1:9,fmt=="zip"?1:4);
                var result=await runner.Execute(tree,_=>{},default);
                Check(result.Code==0 && result.Settled,result.ToString());
                VerifyTree(result.Archive!,src,d);
            });
        await Case("warning-session",async d=>{
            var source=Directory.CreateDirectory(Path.Combine(d,"files")).FullName;
            string locked=Path.Combine(source,"locked");
            File.WriteAllText(locked,"locked");
            File.WriteAllText(Path.Combine(source,"ok"),"included");
            var session=new Session(new HostRunner(d));
            session.Add(source);
            using(var guard=File.Open(locked,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                var r=(await session.Run()).Single();
                Check(r.State==Stage.Warning && r.Facts.Details.Contains("locked"),r.ToString());
                var expected=Directory.CreateDirectory(Path.Combine(d,"expected","files"));
                File.WriteAllText(Path.Combine(expected.FullName,"ok"),"included");
                VerifyTree(r.Facts.Archive!,expected.Parent!.FullName,d);
            }
            var next=session.Add(tiny);
            var result=(await session.Run()).Single();
            Check(result.Id==next.Id && result.State==Stage.Completed);
        });
        await Case("retry",async d=>{
            string source=Path.Combine(d,"absent");
            var session=new Session(new HostRunner(d));
            var item=session.Add(source);
            Check((await session.Run()).Single().State==Stage.Failed);
            File.WriteAllText(source,"ok");
            var result=(await session.Run()).Single();
            Check(result.Id==item.Id && result.State==Stage.Completed);
        });
        foreach(string mode in new[]{"replace","locked","cleanup-lock","unconfirmed","publish-failure","late-cancel"})
            await Case(mode,async d=>{
                using var token=new CancellationTokenSource();
                FileStream? guard=null;
                var runner=new HostRunner(d){
                    ExitUncertain=()=>mode=="unconfirmed",
                    Observe=(e,a,b)=>{if(mode=="cleanup-lock" && e=="progress")token.Cancel();},
                    BeforeFinish=path=>{
                        Check(OwnedProcess.ActiveJobs==0);
                        if(mode=="replace"){File.Move(path,path+".old");File.WriteAllText(path,"other");}
                        if(mode is "locked" or "cleanup-lock")guard=File.OpenRead(path);
                        
                        if(mode=="late-cancel")token.Cancel();
                    }
                };
                Execution result;
                string input=mode=="cleanup-lock"?big:tiny;
                if(mode=="publish-failure"){input=Path.Combine(d,new string('x',252)+".a");File.WriteAllText(input,"ok");}
                try{result=await runner.Execute(input,_=>{},token.Token);}
                finally{guard?.Dispose();}
                Console.WriteLine(result);
                if(mode=="late-cancel"){
                    Check(result.Code==0 && result.Settled && !result.Terminated);
                    await Stability.Verify(result.Archive!,tiny,Path.Combine(d,"verified"));
                }
                else{
                    Check(!result.Settled && File.Exists(runner.Staging) && result.Details.Length>0);
                    if(mode=="replace")Check(File.ReadAllText(runner.Staging!)=="other");
                    if(mode=="cleanup-lock")Check(token.IsCancellationRequested);
                }
            });

        await Case("commands",async d=>{
            var runner=new HostRunner(d);
            var session=new Session(runner);
            var item=session.Add(big);
            var job=session.Run();
            var pause=session.PauseAsync(true);
            Check(item.State==Stage.Pausing && !await session.PauseAsync(true) && !await session.PauseAsync(false));
            Check(await pause && item.State==Stage.Paused && !await session.PauseAsync(true));
            var resume=session.PauseAsync(false);
            Check(!await session.PauseAsync(false));
            session.Cancel();
            await resume;
            var r=(await job).Single();
            Check(r.State==Stage.Cancelled && !await session.PauseAsync(true) && !await session.PauseAsync(false),r.ToString());
        });
        await Case("cancel-before-terminal",async d=>{
            using var stop=new CancellationTokenSource();
            var engine=new HostRunner(d){Observe=(e,_,_)=>{if(e=="released")stop.Cancel();}};
            var r=await engine.Execute(tiny,_=>{},stop.Token);
            Check(stop.IsCancellationRequested && !r.Terminated && r.Code==0 && r.Settled,r.ToString());
            await Stability.Verify(r.Archive!,tiny,Path.Combine(d,"verified"));
        });
        await Case("terminal-race",async d=>{
            Task<bool>? late=null;
            Session? session=null;
            var runner=new HostRunner(d){Observe=(e,_,_)=>{if(e=="released")late=session!.PauseAsync(true);}};
            session=new Session(runner);
            session.Add(tiny);
            var result=(await session.Run()).Single();
            Check(result.State==Stage.Completed && late!=null && !await late);
            await Stability.Verify(result.Facts.Archive!,tiny,Path.Combine(d,"verified"));
        });
        Console.WriteLine($"total={total} passed={total-failed} failed={failed}");
        Environment.ExitCode=failed==0?0:1;
    }
}
