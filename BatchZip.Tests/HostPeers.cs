using BatchZip.Core;
using BatchZip.Infrastructure;
using System.Diagnostics;
using System.Security.Cryptography;

static partial class HostTests
{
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

    internal static async Task Peer(string mode,string key,string id)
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
        OwnedProcess? child=null;
        var engine=new HostRunner("out") { BeforeFinish=mode=="race"?Barrier:null, Started=o=>child=o };
        using var progress=new ManualResetEventSlim();
        var run=engine.Execute(Path.GetFullPath(Path.Combine(id,"same.bin")),_=>progress.Set(),cancel.Token);
        try
        {
            if (mode!="race")
            {
                Check(progress.Wait(5000));
                Check(await engine.ControlAsync(true)==ControlResult.Confirmed,"pause");
                Console.WriteLine($"paused {child!.Child.Id}");
                Barrier(engine.Staging!);
                if (id=="b") Check(await engine.ControlAsync(false)==ControlResult.Confirmed);
                else if (mode=="cancel") cancel.Cancel();
                else child.Child.Kill();
            }
            var result=await run;
            Console.WriteLine($"peer={Environment.ProcessId} {result}");
            Check(result.Settled && !File.Exists(engine.Staging) && OwnedProcess.ActiveJobs==0);
            if (mode=="race" || id=="b")
            {
                Check(result.Code==0 && !result.Terminated && File.Exists(result.Archive));
                File.WriteAllText(id+".result",result.Archive);
            }
            else Check(result.Archive==null && (mode=="cancel"?result.Terminated:!result.Terminated && result.Code!=0 && result.Details.Contains("Host exit")));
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
        var seed=await new HostRunner(destination).Execute(Input("seed"),_=>{},default);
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
            RedirectStandardOutput=true,RedirectStandardError=true,ArgumentList={"host-peer",mode,key,id}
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

}

