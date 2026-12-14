using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BatchZip.Core;
using BatchZip.Infrastructure;

string self=Environment.ProcessPath!;
string zip=SevenZip.Detect();
string root=Directory.GetCurrentDirectory();
if(args.FirstOrDefault()=="host-fault")
{
    Environment.ExitCode=HostTests.Fault(args[1],args[2]);
    return;
}
if(args.FirstOrDefault()=="host-peer")
{
    await HostTests.Peer(args[1],args[2],args[3]);
    return;
}
if(args.FirstOrDefault()=="host")
{
    if(!Path.GetFileName(root).StartsWith("host-") || Directory.EnumerateDirectories(root).Any())
        throw new InvalidOperationException("Fresh host test directory required");
    await HostTests.Run(args,root);
    return;
}
if (args.Length==0 && (!Path.GetFileName(root).StartsWith("tests-") || Directory.GetDirectories(root).Length!=0))
    throw new InvalidOperationException("Run Tests.ps1 in a new fixture directory.");
string source=Path.Combine(root,"样本 files");
string big=Path.Combine(source,"large.bin");
string destination=Path.Combine(root,"out");
string Hash(string path)
{
    using var stream=File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}
static void Require(bool value,string message="assertion failed")
{
    if (!value) throw new Exception(message);
}
Process Launch(string exe,params string[] values)
{
    var info=new ProcessStartInfo(exe){ UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
    foreach (var value in values) info.ArgumentList.Add(value);
    return Process.Start(info)!;
}
async Task<string> Finish(Process process)
{
    var output=process.StandardOutput.ReadToEndAsync();
    var error=process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
    var log=await output+await error;
    Console.WriteLine(log);
    Require(process.ExitCode==0,process.ExitCode.ToString());
    return log;
}
async Task Seven(params string[] values)
{
    Console.WriteLine("7z "+string.Join(" ",values));
    using var process=Launch(zip,[..values,"-sccUTF-8"]);
    await Finish(process);
}
if (args.FirstOrDefault() is "reliability" or "peer" or "churn" or "steady")
{
    Environment.ExitCode=await Reliability.Run(args,root);
    return;
}
if (args.FirstOrDefault() is "stress" or "profile")
{
    await Stability.Run(root,int.Parse(args[1]),args[0]=="profile");
    return;
}
if (args.FirstOrDefault()=="handles")
{
    using var app=Process.GetCurrentProcess();
    void Log(string step) { app.Refresh(); Console.WriteLine($"{step} {app.HandleCount}"); }
    for(int i=0;i<10;i++)
    {
        Log("start");
        _=SevenZip.Detect();
        Log("detect");
        using (var child=new OwnedProcess(zip,["i"],root))
        {
            var read=Task.Run(()=>new Messages().Read(child.Output,_=>{}));
            child.Child.WaitForExit();
            await read;
        }
        Log("end");
    }
    return;
}
if (args.Length>0)
{
    switch(args[0])
    {
        case "tree":
            using (var leaf=Launch(self,"leaf"))
            {
                Console.WriteLine(leaf.Id);
                await Task.Delay(20000);
            }
            return;
        case "leaf": await Task.Delay(20000); return;
        case "instance":
            var engine=new SevenZip(destination);
            using (var stop=new CancellationTokenSource())
            {
                var execution=engine.Execute(args[1]=="fail"?Path.Combine(root,"absent","large.bin"):big,_=>{},stop.Token);
                if (args[1]=="cancel") stop.CancelAfter(120);
                var result=await execution;
                Console.WriteLine($"{args[1]} {result.Code} {result.Archive} {result.Terminated}");
                Require(args[1] switch {
                    "cancel"=>result.Terminated && !File.Exists(engine.Staging),
                    "fail"=>result.Code!=0,
                    _=>result.Code==0 && File.Exists(result.Archive) });
            }
            return;
    }
}
int total=0,failed=0;
async Task Test(string name,Func<Task> action)
{
    total++;
    try { await action(); Console.WriteLine("PASS "+name); }
    catch(Exception ex) { failed++; Console.WriteLine("FAIL "+name+" "+ex); }
}
Console.WriteLine($"{Environment.Version} {zip} {root}");
Directory.CreateDirectory(destination);
Directory.CreateDirectory(Path.Combine(source,"empty dir"));
Directory.CreateDirectory(Path.Combine(source,"other"));
File.WriteAllText(Path.Combine(source,"你好.txt"),"Hello");
File.WriteAllText(Path.Combine(source,"other","你好.txt"),"World");
File.WriteAllBytes(Path.Combine(source,"zero"),[]);
using (var file=File.Create(big))
{
    var chunk=new byte[1<<20];
    var random=new Random(17);
    for(int i=0;i<16;i++) { random.NextBytes(chunk); file.Write(chunk); }
}
await Test("discovery",async ()=>{
    Console.WriteLine("PATH "+SevenZip.Locate((Environment.GetEnvironmentVariable("PATH")??"").Split(';')));
    Require(SevenZip.Locate(SevenZip.RegistryFolders())!=null);
    Require(SevenZip.Locate([root,Path.GetDirectoryName(zip)!])==zip);
    Require(SevenZip.Locate([Path.GetDirectoryName(zip)!])==zip);
    Require(SevenZip.Locate([root])==null);
    await Seven("i");
});
foreach(string bad in new[]{"missing.exe","invalid.exe"})
await Test(bad,()=>{
    string path=Path.Combine(root,bad);
    if (bad=="invalid.exe") File.WriteAllText(path,"fixture");
    try { using var unexpected=new OwnedProcess(path,[],root); }
    catch(System.ComponentModel.Win32Exception ex) { Console.WriteLine(ex.NativeErrorCode); return Task.CompletedTask; }
    throw new Exception();
});
await Test("job assignment rejected",()=>{
    try { using var unexpected=new OwnedProcess(self,["leaf"],root,true); }
    catch(System.ComponentModel.Win32Exception ex) { Console.WriteLine(ex.NativeErrorCode); return Task.CompletedTask; }
    throw new Exception();
});
await Test("tree and control",async ()=>{
    using var control=Launch(self,"leaf");
    using var tree=new OwnedProcess(self,["tree"],root);
    using var reader=new StreamReader(tree.Output);
    using var leaf=Process.GetProcessById(int.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)))!));
    using var parent=Process.GetProcessById(tree.Child.Id);
    Console.WriteLine($"job {parent.Id} leaf {leaf.Id} control {control.Id}");
    tree.Dispose();
    Require(parent.WaitForExit(4000) && leaf.WaitForExit(4000) && !control.HasExited);
    control.Kill();
    Require(control.WaitForExit(4000));
});
await Test("simulated framing",async ()=>{
    var messages=new Messages();
    var values=new List<int>();
    using var stream=new MemoryStream(Encoding.UTF8.GetBytes(new string('a',50000)+"\r1%\n20% 30%\r\n你好"));
    await messages.Read(stream,values.Add);
    Require(values.SequenceEqual([1,30]) && messages.ToString().Contains("你好") && messages.ToString().Length<=16384);
});
string[] Manifest(string path)=>Directory.EnumerateFileSystemEntries(path,"*",SearchOption.AllDirectories)
    .Select(p=>Path.GetRelativePath(path,p)+" "+(Directory.Exists(p)?"DIR":Hash(p))).Order().ToArray();
foreach(string format in new[]{"zip","7z"})
await Test(format+" integrity",async ()=>{
    var engine=new SevenZip(destination,format);
    var samples=new List<int>();
    var result=await engine.Execute(source,p=>{samples.Add(p);Console.WriteLine($"progress {p} pid {engine.Pid}");},default);
    Console.WriteLine(result);
    Require(result.Code==0 && samples.Count>0);
    await Seven("t",result.Archive!);
    var extract=Path.Combine(root,format);
    await Seven("x",result.Archive!,"-o"+extract);
    var expected=Manifest(source);
    var actual=Manifest(Path.Combine(extract,Path.GetFileName(source)));
    Console.WriteLine(string.Join("\n",actual));
    Require(expected.SequenceEqual(actual));
});
await Test("warning and new session",async ()=>{
    var runner=new SevenZip(destination);
    var session=new Session(runner);
    var warning=session.Add(source);
    var locked=Path.Combine(source,"你好.txt");
    using (File.Open(locked,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
    {
        var first=(await session.Run()).Single();
        Console.WriteLine(first);
        Require(first.State==Stage.Warning && first.Facts.Details.Contains("你好"));
        await Seven("t",first.Facts.Archive!);
        var extract=Path.Combine(root,"warning");
        await Seven("x",first.Facts.Archive!,"-o"+extract);
        var content=Path.Combine(extract,Path.GetFileName(source));
        Require(!File.Exists(Path.Combine(content,"你好.txt")) && Hash(Path.Combine(content,"large.bin"))==Hash(big));
    }
    var next=session.Add(locked);
    var second=(await session.Run()).Single();
    Require(second.Id==next.Id && second.State==Stage.Completed && warning.State==Stage.Warning);
});
await Test("ownership and retry simulated",async ()=>{
    var session=new Session(new Fake());
    var a=session.Add("first");
    var b=session.Add("second");
    session.Move(0,1);
    var first=await session.Run();
    Require(first[0].Id==b.Id && first[0].State==Stage.Failed && first[1].Id==a.Id);
    Require((await session.Run()).Single().Id==b.Id);
    Require((await session.Run()).Single().State==Stage.Unresolved);
    try { await session.Run(); } catch(InvalidOperationException) {return;}
    throw new Exception();
});
foreach (string action in new[]{"running","paused","resume"})
await Test(action,async ()=>{
    var runner=new SevenZip(destination);
    var session=new Session(runner);
    session.Add(big);
    var work=session.Run();
    for(int i=0;i<100 && runner.Pid==null;i++) await Task.Delay(10);
    using var process=Process.GetProcessById(runner.Pid!.Value);
    await Task.Delay(130);
    if (action!="running")
    {
        Require(session.Pause(true) && !session.Pause(true));
        await Task.Delay(80);
        var cpu=process.TotalProcessorTime;
        long Size()=>File.Exists(runner.Staging)?new FileInfo(runner.Staging).Length:0;
        var size=Size();
        await Task.Delay(320);
        process.Refresh();
        Console.WriteLine($"paused pid={process.Id} cpuDelta={process.TotalProcessorTime-cpu} bytes={size}/{Size()} threads={process.Threads.Count}");
        Require(process.TotalProcessorTime==cpu && Size()==size);
        if (action=="resume")
        {
            Require(session.Pause(false) && !session.Pause(false));
            await Task.Delay(180);
            process.Refresh();
            Console.WriteLine($"resumed cpuDelta={process.TotalProcessorTime-cpu} bytes={Size()}");
            Require(process.TotalProcessorTime>cpu);
            Require(session.Pause(true) && session.Pause(false));
        }
    }
    session.Cancel();
    var end=(await work).Single();
    Console.WriteLine(end);
    Require(end.State==Stage.Cancelled && process.HasExited && !File.Exists(runner.Staging) && !session.Pause(true));
});
await Test("fast completion and pause after exit",async ()=>{
    using var cancel=new CancellationTokenSource();
    var runner=new SevenZip(destination);
    var result=await runner.Execute(Path.Combine(source,"zero"),p=>{
        Console.WriteLine($"late cancel progress={p}");
        if(p==100) cancel.Cancel();
    },cancel.Token);
    Console.WriteLine(result);
    Require(!runner.SetPaused(true));
    Require(result.Terminated ? !File.Exists(runner.Staging) : result.Code==0 && File.Exists(result.Archive));
});
await Test("handle trend and fast jobs", async ()=>{
    using var app=Process.GetCurrentProcess();
    int baseline=0;
    for(int i=0;i<24;i++)
    {
        var runner=new SevenZip(destination);
        var fact=await runner.Execute(Path.Combine(source,"zero"),_=>{},default);
        Require(fact.Code==0);
        app.Refresh();
        if(i==3) baseline=app.HandleCount;
        Console.WriteLine($"fast {i} handles={app.HandleCount} output={fact.Details.Length}");
    }
    Require(app.HandleCount-baseline<12);
});
await Test("cancel during final drain",async ()=>{
    using var stop=new CancellationTokenSource();
    var runner=new SevenZip(Path.Combine(root,"drain"));
    using var reading=new ManualResetEventSlim();
    using var release=new ManualResetEventSlim();
    var run=runner.Execute(big,p=>{reading.Set(); release.Wait(8000);},stop.Token);
    try
    {
        Require(reading.Wait(4000));
        using var process=Process.GetProcessById(runner.Pid!.Value);
        _=process.Handle;
        Require(process.WaitForExit(6000));
        Require(!run.IsCompleted && !runner.SetPaused(true));
        stop.Cancel();
        Console.WriteLine($"exit before cancellation={process.ExitCode}, drain pending");
    }
    finally { release.Set(); }
    var fact=await run;
    Require(fact.Code==0 && !fact.Terminated && File.Exists(fact.Archive));
    await Seven("t",fact.Archive!);
});
await Test("locked staging cleanup",async ()=>{
    var runner=new SevenZip(destination);
    var session=new Session(runner);
    session.Add(big);
    var work=session.Run();
    try
    {
        for(int i=0;i<300 && !File.Exists(runner.Staging);i++) await Task.Delay(5);
        using var held=File.Open(runner.Staging!,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        session.Cancel();
        var result=(await work).Single();
        Console.WriteLine(result);
        Require(result.State==Stage.Unresolved && result.Facts.Archive==runner.Staging && File.Exists(runner.Staging));
    }
    finally { session.Cancel(); await work; }
});
await Test("parallel publication",async ()=>{
    var existing=Path.Combine(destination,"large.zip");
    await Seven("a",existing,Path.Combine(source,"zero"));
    var before=Hash(existing);
    foreach (string mode in new[]{"ok","cancel","fail"})
    {
        int count=Directory.GetFiles(destination,"large*.zip").Length;
        using var one=Launch(self,"instance",mode);
        using var two=Launch(self,"instance","ok");
        await Task.WhenAll(Finish(one),Finish(two));
        Console.WriteLine($"{mode} {before} {Hash(existing)}");
        Require(before==Hash(existing) && Directory.GetFiles(destination,"large*.zip").Length==count+(mode=="ok"?2:1));
    }
    foreach(var file in Directory.GetFiles(destination,"large*.zip")) await Seven("t",file);
});
Console.WriteLine($"total={total} passed={total-failed} failed={failed}");
Environment.ExitCode=failed==0?0:1;

sealed class Fake : IRunner
{
    int calls;
    public ControlResult Control(bool pause)=>ControlResult.Rejected;
    public Task<Execution> Execute(string source,Action<int> progress,CancellationToken stop)
    {
        calls++;
        return Task.FromResult(new Execution(calls==2?0:255,false,null,"simulated",calls!=4));
    }
}
