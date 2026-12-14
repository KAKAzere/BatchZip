using BatchZip.Core;
using BatchZip.Infrastructure;
using System.Diagnostics;
using System.Security.Cryptography;

static class Reliability
{
    static void Check(bool condition,string message="assertion failed")
    {
        if (!condition) throw new Exception(message);
    }

    static string Hash(string file)
    {
        using var input=File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    static void Until(Func<bool> ready)
    {
        if (!SpinWait.SpinUntil(ready,15000)) throw new TimeoutException("Barrier timeout");
    }

    static string Signal(string key,string name)=>@"Local\BatchZip-"+key+"-"+name;

    static async Task Peer(string mode,string key,string id)
    {
        using var ready=EventWaitHandle.OpenExisting(Signal(key,id+"ready"));
        using var go=EventWaitHandle.OpenExisting(Signal(key,mode=="race"?"ago":id+"go"));
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        void Barrier(string path)
        {
            File.WriteAllText(id+".stage",path);
            ready.Set();
            Check(go.WaitOne(20000),"peer release timeout");
        }
        var engine=new SevenZip("out") { BeforePublish=mode=="race"?Barrier:null };
        using var progress=new ManualResetEventSlim();
        var run=engine.Execute(Path.GetFullPath(Path.Combine(id,"same.bin")),_=>progress.Set(),cancel.Token);
        try
        {
            if (mode!="race")
            {
                Check(progress.Wait(5000));
                using var worker=Process.GetProcessById(engine.Pid!.Value);
                Until(()=>File.Exists(engine.Staging) && worker.TotalProcessorTime.TotalMilliseconds>=100 && ArchiveStage.CurrentLength(engine.Staging!)>0);
                Console.WriteLine($"cpuMs={worker.TotalProcessorTime.TotalMilliseconds}");
                Check(engine.SetPaused(true),"peer pause rejected");
                Console.WriteLine($"paused 7z={engine.Pid} bytes={ArchiveStage.CurrentLength(engine.Staging!)}");
                Barrier(engine.Staging!);
                if (id=="b") Check(engine.SetPaused(false));
                else if (mode=="cancel") cancel.Cancel();
                else engine.FailOwnedWorkerForTest();
            }
            var result=await run;
            Console.WriteLine($"peer={Environment.ProcessId} {result}");
            Check(result.Settled && !File.Exists(engine.Staging) && OwnedProcess.ActiveJobs==0);
            if (mode=="race" || id=="b")
            {
                Check(result.Code==0 && !result.Terminated && File.Exists(result.Archive));
                File.WriteAllText(id+".result",result.Archive);
            }
            else Check(result.Archive==null && (mode=="cancel"?result.Terminated:!result.Terminated && result.Code!=0 && result.Details.Contains($"7-Zip exit {result.Code}")));
        }
        finally { cancel.Cancel(); await run; }
    }

    static async Task Pair(string folder,string mode)
    {
        Directory.CreateDirectory(folder);
        var destination=Path.Combine(folder,"out");
        string Input(string id)=>Path.Combine(folder,id,"same.bin");
        foreach(string id in new[]{"a","b","seed"})
        {
            Directory.CreateDirectory(Path.Combine(folder,id));
            using var file=File.Create(Input(id));
            file.WriteByte((byte)id[0]);
            if (mode!="race" && id!="seed")
            {
                for (int i=0;i<12;i++) file.Write(RandomNumberGenerator.GetBytes(1<<20));
                file.SetLength(32L<<20);
            }
        }
        var seed=await new SevenZip(destination).Execute(Input("seed"),_=>{},default);
        Check(seed.Code==0 && seed.Settled);
        string before=Hash(seed.Archive!);
        await Stability.Verify(seed.Archive!,Input("seed"),Path.Combine(folder,"verified-seed"));
        using var locked=File.Open(seed.Archive!,FileMode.Open,FileAccess.Read,FileShare.Read);
        string key=Guid.NewGuid().ToString("N");
        EventWaitHandle Event(string name)=>new(false,EventResetMode.ManualReset,Signal(key,name));
        using var readyA=Event("aready");
        using var readyB=Event("bready");
        using var goA=Event("ago");
        using var goB=Event("bgo");
        Process Start(string id)=>Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory=folder,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,ArgumentList={"peer",mode,key,id}
        })!;
        async Task Finish(Process p)
        {
            var output=p.StandardOutput.ReadToEndAsync();
            var errors=p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
            Console.WriteLine(await output+await errors);
            Check(p.ExitCode==0,"peer failed");
        }
        using var a=Start("a");
        using var b=Start("b");
        var first=Finish(a);
        var second=Finish(b);
        try
        {
            Check(WaitHandle.WaitAll([readyA,readyB],20000),"missing peers");
            string StagePath(string id)=>File.ReadAllText(Path.Combine(folder,id+".stage"));
            string left=StagePath("a"),right=StagePath("b");
            Console.WriteLine($"barrier {mode} {a.Id} {b.Id} {left} {right}");
            Check(left!=right && File.Exists(left) && File.Exists(right));
            Check(Directory.GetFiles(destination,"*.zip").Length==1);
            goA.Set();
            if(mode!="race")
            {
                await first;
                Check(!File.Exists(left) && File.Exists(right) && !b.HasExited);
            }
            goB.Set();
        }
        finally
        {
            goA.Set(); goB.Set();
            await Task.WhenAll(first,second);
        }
        string after=Hash(seed.Archive!);
        Console.WriteLine($"seed {before} {after}");
        Check(before==after && Directory.GetDirectories(destination).Length==0);
        Check(Directory.GetFiles(destination).Length==(mode=="race"?3:2));
        Check(File.Exists(Path.Combine(destination,"same (2).zip")));
        Check(File.Exists(Path.Combine(destination,"same (3).zip"))==(mode=="race"));
        foreach(string id in mode=="race"?new[]{"a","b"}:new[]{"b"})
            await Stability.Verify(File.ReadAllText(Path.Combine(folder,id+".result")),Input(id),Path.Combine(folder,"verified-"+id));
    }

    static void Churn(string folder)
    {
        using var worker=new OwnedProcess(Environment.ProcessPath!,["churn"],folder);
        Until(()=>File.Exists(Path.Combine(folder,"ready")));
        bool confirmed=worker.SetPaused(true);
        Console.WriteLine($"churn confirmed={confirmed} detail={worker.ControlError}");
        if (confirmed) Check(worker.PauseIntact() && worker.SetPaused(false));
        File.WriteAllText(Path.Combine(folder,"done"),"");
        Check(worker.Child.WaitForExit(5000));
        Check(worker.ControlLost || worker.Child.ExitCode==0);
        Check(!worker.SetPaused(true));
    }

    static void Control(string folder,string mode)
    {
        using var worker=new OwnedProcess(Environment.ProcessPath!,["steady"],folder);
        Until(()=>File.Exists(Path.Combine(folder,"ready")));
        bool reached=false;
        worker.Fault=(operation,index)=>{
            if (mode=="exit" && operation=="suspend" && index==0)
            {
                File.WriteAllText(Path.Combine(folder,"done"),"");
                Check(worker.Child.WaitForExit(5000));
                reached=true;
                return false;
            }
            if (operation!=mode || index!=1) return false;
            reached=true;
            return true;
        };
        bool paused=worker.SetPaused(true);
        if (mode=="resume")
        {
            Check(paused && !worker.SetPaused(false) && worker.ControlLost);
        }
        else
        {
            Check(!paused && !worker.ControlLost);
            if (mode=="suspend")
            {
                worker.Fault=null;
                Check(worker.SetPaused(true) && worker.SetPaused(false));
                File.WriteAllText(Path.Combine(folder,"done"),"");
            }
        }
        Check(reached && worker.Child.WaitForExit(5000));
        Console.WriteLine($"{mode} lost={worker.ControlLost} exit={worker.Child.ExitCode} {worker.ControlError}");
        Check(worker.Child.ExitCode==(mode=="resume"?0xB17:0));
    }

    public static async Task<int> Run(string[] args,string root)
    {
        if (args[0]=="peer")
        {
            try { await Peer(args[1],args[2],args[3]); return 0; }
            catch (Exception ex) { Console.WriteLine(ex); return 1; }
        }
        if (args[0] is "churn" or "steady")
        {
            var limit=Stopwatch.StartNew();
            int count=0;
            while (!File.Exists("done") && limit.Elapsed.TotalSeconds<25)
            {
                if (args[0]=="churn")
                {
                    var t=new Thread(()=>Thread.SpinWait(5000));
                    t.Start();
                    t.Join();
                }
                else Thread.Sleep(1);
                if (++count==20) File.WriteAllText("ready","");
            }
            return File.Exists("done")?0:1;
        }
        Check(Path.GetFileName(root).StartsWith("reliability-") && !Directory.EnumerateDirectories(root).Any());
        int total=0,failed=0;
        async Task Test(string name,string kind,Func<string,Task> run)
        {
            total++;
            var folder=Directory.CreateDirectory(Path.Combine(root,name)).FullName;
            try
            {
                await run(folder);
                Check(OwnedProcess.ActiveJobs==0,"job remains");
                Console.WriteLine($"PASS {kind} {name}");
            }
            catch (Exception ex) { failed++; Console.WriteLine($"FAIL {kind} {name} {ex}"); }
        }

        var tiny=Path.Combine(root,"small.txt");
        File.WriteAllText(tiny,"Phase 1.9");
        var big=Path.Combine(root,"busy.bin");
        using (var source=File.Create(big)) source.SetLength(64L<<20);
        foreach (var mode in new[]{"race","race","race","fail","cancel"})
            await Test(mode+total,"real",folder=>Pair(folder,mode));
        await Test("churn","real",folder=>{ Churn(folder); return Task.CompletedTask; });
        foreach (var mode in new[]{"suspend","resume","exit"})
            await Test(mode,mode=="exit"?"synchronized":"injected",folder=>{ Control(folder,mode); return Task.CompletedTask; });

        foreach (var mode in new[]{"timeout","unknown","release","reader"})
            await Test(mode,"injected",async folder=>{
                var runner=new SevenZip(folder){Fault=(point,_)=>point==mode};
                if (mode=="reader")
                {
                    var result=await runner.Execute(big,_=>throw new IOException("Injected reader fault"),default);
                    Console.WriteLine(result);
                    Check(!result.Settled && result.Details.Contains("Injected reader fault"));
                }
                else
                {
                    var session=new Session(runner);
                    session.Add(tiny);
                    session.Add(big);
                    var result=(await session.Run()).Single();
                    Console.WriteLine(result);
                    Check(result.State==Stage.Unresolved && result.Facts.Details.Contains("Injected") &&
                        File.Exists(runner.Staging) && session.Queue[1].State==Stage.Waiting);
                }
                Check(!Directory.GetFiles(folder).Any() && runner.Pid==null);
            });

        foreach (string operation in new[]{"resume","suspend"})
            await Test("core-"+operation,"injected",async folder=>{
                var runner=new SevenZip(folder){Fault=(name,index)=>name==operation && index==1};
                var session=new Session(runner);
                var item=session.Add(big);
                var states=new System.Collections.Concurrent.ConcurrentQueue<Stage>();
                session.Changed+=()=>states.Enqueue(item.State);
                var run=session.Run();
                try
                {
                    Until(()=>runner.Pid!=null && File.Exists(runner.Staging));
                    using var process=Process.GetProcessById(runner.Pid!.Value);
                    Until(()=>process.TotalProcessorTime.TotalMilliseconds>=100);
                    if (operation=="suspend")
                    {
                        Check(!session.Pause(true) && item.State==Stage.Running && !states.Contains(Stage.Paused));
                        session.Cancel();
                        Check((await run).Single().State==Stage.Cancelled);
                    }
                    else
                    {
                        Check(session.Pause(true) && !session.Pause(false));
                        var end=(await run).Single();
                        Check(end.State==Stage.Failed && end.Facts.Details.Contains("Resume count unconfirmed"));
                        Check(states.Contains(Stage.Resuming) && states.Contains(Stage.Finalizing));
                    }
                    Check(process.HasExited && !File.Exists(runner.Staging));
                }
                finally
                {
                    session.Cancel();
                    await run;
                    Console.WriteLine(string.Join(",",states.Distinct()));
                }
            });

        await Test("resume-cancel","real",async folder=>{
            var runner=new SevenZip(folder);
            using var cancel=new CancellationTokenSource();
            using var ready=new ManualResetEventSlim();
            var run=runner.Execute(big,_=>ready.Set(),cancel.Token);
            try
            {
                Check(ready.Wait(5000) && runner.SetPaused(true));
                using var sync=new Barrier(2);
                var resume=Task.Run(()=>{Check(sync.SignalAndWait(5000)); return runner.SetPaused(false);});
                Check(sync.SignalAndWait(5000));
                cancel.Cancel();
                Console.WriteLine("resume="+await resume);
                var fact=await run;
                Check(fact.Terminated && fact.Settled && !File.Exists(runner.Staging));
            }
            finally { cancel.Cancel(); await run; }
        });
        await Test("replace","real",async folder=>{
            var runner=new SevenZip(folder){BeforePublish=path=>{
                File.Move(path,path+".original");
                File.WriteAllText(path,"new occupant");
            }};
            var result=await runner.Execute(tiny,_=>{},default);
            Console.WriteLine(result);
            Check(!result.Settled && result.Details.Contains("replaced") && File.ReadAllText(runner.Staging!)=="new occupant");
            await Stability.Verify(runner.Staging+".original",tiny,Path.Combine(folder,"verified"));
        });
        await Test("publish-lock","real",async folder=>{
            FileStream? held=null;
            var runner=new SevenZip(folder){BeforePublish=path=>held=File.OpenRead(path)};
            try
            {
                var result=await runner.Execute(tiny,_=>{},default);
                Console.WriteLine(result);
                Check(held!=null && !result.Settled && File.Exists(runner.Staging) && !Directory.GetFiles(folder).Any());
            }
            finally { held?.Dispose(); }
        });
        await Test("rename-failure","real",async folder=>{
            // The source component fits NTFS, but its proposed .zip component exceeds 255.
            string input=Path.Combine(folder,new string('x',252)+".a");
            File.WriteAllText(input,"valid input");
            bool reached=false;
            var runner=new SevenZip(folder){BeforePublish=path=>reached=File.Exists(path)};
            var result=await runner.Execute(input,_=>{},default);
            Console.WriteLine(result);
            Check(reached && !result.Settled && File.Exists(runner.Staging) && Directory.GetFiles(folder).Length==1);
            await Stability.Verify(runner.Staging!,input,Path.Combine(folder,"verified"));
        });
        await Test("cleanup-replaced","real",folder=>{
            using var stage=new ArchiveStage(folder,"zip");
            File.WriteAllText(stage.PathName,"original");
            stage.Observe();
            File.Move(stage.PathName,stage.PathName+".old");
            File.WriteAllText(stage.PathName,"replacement");
            try { stage.Finish(folder,"result","zip",false); throw new Exception("unsafe cleanup"); }
            catch (IOException ex) when (ex.Message.Contains("replaced")) { Console.WriteLine(ex.Message); }
            Check(File.ReadAllText(stage.PathName)=="replacement" && File.ReadAllText(stage.PathName+".old")=="original");
            return Task.CompletedTask;
        });
        await Test("extra-file","real",async folder=>{
            var runner=new SevenZip(folder){BeforePublish=path=>File.WriteAllText(path+".keep","unowned")};
            var result=await runner.Execute(tiny,_=>{},default);
            Console.WriteLine(result);
            Check(!result.Settled && result.Details.Contains("cleanup failed") && File.Exists(result.Archive));
            Check(File.ReadAllText(runner.Staging+".keep")=="unowned");
            await Stability.Verify(result.Archive!,tiny,Path.Combine(folder,"verified"));
        });
        await Test("late-cancel","real",async folder=>{
            using var cancel=new CancellationTokenSource();
            var runner=new SevenZip(folder){BeforePublish=_=>{
                Check(OwnedProcess.ActiveJobs==0);
                cancel.Cancel();
            }};
            var result=await runner.Execute(tiny,_=>{},cancel.Token);
            Check(result.Settled && !result.Terminated && result.Code==0 && cancel.IsCancellationRequested);
            await Stability.Verify(result.Archive!,tiny,Path.Combine(folder,"verified"));
        });
        await Test("reservation-restart","real",async folder=>{
            var old=new ArchiveStage(folder,"zip");
            var id=Guid.Parse(Path.GetFileName(Path.GetDirectoryName(old.PathName))![10..]);
            File.WriteAllText(old.PathName,"active");
            var hash=Hash(old.PathName);
            using (old)
            {
                var engine=new SevenZip(folder){FirstReservation=id};
                var result=await engine.Execute(tiny,_=>{},default);
                Check(result.Code==0 && result.Settled && engine.Staging!=old.PathName && Hash(old.PathName)==hash);
                await Stability.Verify(result.Archive!,tiny,Path.Combine(folder,"active"));
            }
            var next=await new SevenZip(folder){FirstReservation=id}.Execute(tiny,_=>{},default);
            Console.WriteLine($"retained {old.PathName} no ownership after restart {hash} {Hash(old.PathName)}");
            Check(Hash(old.PathName)==hash && next.Code==0 && next.Settled);
            await Stability.Verify(next.Archive!,tiny,Path.Combine(folder,"restart"));
        });
        Console.WriteLine($"total={total} passed={total-failed} failed={failed}");
        return failed==0?0:1;
    }
}
