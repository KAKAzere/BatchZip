using BatchZip.Core;
using System.Diagnostics;

namespace BatchZip.Infrastructure;

// A single reader serializes commands and observations for one execution.
// Only Session translates those facts into business states.
public sealed class HostRunner(string folder,string format="zip",int level=3,int threads=0) : IRunner
{
    sealed record Request(bool Pause,TaskCompletionSource<ControlResult> Reply);
    readonly object gate=new();
    Request? pending;
    bool busy,accepting;
    internal Action<string,long,long>? Observe { get; init; }
    internal Action<string>? BeforeFinish { get; init; }
    internal Func<string[],Microsoft.Win32.SafeHandles.SafeFileHandle,OwnedProcess>? TestProcess { get; init; }
    internal Action<OwnedProcess>? Started { get; init; }
    internal Func<bool>? ExitUncertain { get; init; }
    internal static string Executable => Path.Combine(AppContext.BaseDirectory,"BatchZip.CompressionHost.exe");
    internal string? Staging { get; private set; }
    static long Now=>Stopwatch.GetTimestamp();
    static double Age(long tick)=>Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
    void Mark(string name,long a=0,long b=0)=>Observe?.Invoke(name,a,b);

    public Task<ControlResult> ControlAsync(bool pause)
    {
        lock(gate)
        {
            if(!accepting || pending!=null)return Task.FromResult(ControlResult.Rejected);
            pending=new(pause,new(TaskCreationOptions.RunContinuationsAsynchronously));
            return pending.Reply.Task;
        }
    }

    void Complete(ControlResult result,bool close=false)
    {
        lock(gate)
        {
            if(close)accepting=false;
            pending?.Reply.TrySetResult(result);
            pending=null;
        }
    }

    public async Task<Execution> Execute(string source,Action<int> progress,CancellationToken stop)
    {
        lock(gate)
        {
            if(busy)throw new InvalidOperationException("Runner busy");
            busy=accepting=true;
            Staging=null;
        }
        try { return await Task.Run(()=>Run(source,progress,stop)).ConfigureAwait(false); }
        catch(Exception e){return new(-1,false,Staging,$"{e.Message} {Staging}",Staging==null);}
        finally
        {
            Complete(ControlResult.Exited,true);
            lock(gate)busy=false;
        }
    }

    Execution Run(string source,Action<int> progress,CancellationToken stop)
    {
        source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string dest=Path.GetFullPath(folder);
        bool directory=Directory.Exists(source);
        if(!directory && !File.Exists(source))return new(-1,false,null,"Missing input");
        if(directory && (dest+Path.DirectorySeparatorChar).StartsWith(source+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            return new(-1,false,null,"Destination inside input");
        if(format is not ("zip" or "7z") || !File.Exists(Executable))return new(-1,false,null,"Missing host or invalid format");
        string name=directory?Path.GetFileName(source):Path.GetFileNameWithoutExtension(source);
        string id=Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(dest);
        using var stage=new ArchiveStage(dest,format);
        Staging=stage.PathName;
        Execution facts;
        // The parent creates the payload, retains identity, and lends one inherited handle.
        using(var payload=File.OpenHandle(Staging,FileMode.CreateNew,FileAccess.Write,FileShare.Read|FileShare.Inheritable))
        {
            stage.Observe();
            string[] args=[id,source,format,payload.DangerousGetHandle().ToString(),level.ToString(),threads.ToString()];
            Mark("launch");
            using var process=TestProcess?.Invoke(args,payload) ?? new OwnedProcess(Executable,args,AppContext.BaseDirectory,archive:payload);
            facts=Exchange(process,id,progress,stop);
        }
        Mark("disposed");
        if(ExitUncertain?.Invoke()==true)throw new IOException("Unconfirmed host exit");
        BeforeFinish?.Invoke(Staging);
        bool publish=facts.Code is 0 or 1 && !facts.Terminated;
        if(publish && ArchiveStage.CurrentLength(Staging)==0)throw new IOException("Empty archive");
        try { return facts with {Archive=stage.Finish(dest,name,format,publish)}; }
        catch(Exception ex){return new(-1,false,stage.Published??Staging,$"{facts.Details} {ex.Message} {Staging}",false);}
    }

    Execution Exchange(OwnedProcess owner,string id,Action<int> report,CancellationToken stop)
    {
        var p=owner.Child;
        var link=new HostLink(owner,id);
        long start=Now,cancel=0,control=0,stable=0,terminal=0,total=0,length=0,skipped=0;
        bool ready=false,loaded=false,released=false,paused=false,forced=false,cancelAck=false;
        int seq=1,pauseSeq=0,lastPercent=-1;
        string step="idle";
        Frame? barrier=null,end=null;
        TimeSpan cpu=default;
        string? error=null;
        void Send(string op)
        {
            try { link.Write(++seq,op); }
            catch(IOException) when(p.WaitForExit(100))
            {
                // A terminal frame can already be in flight. It must still pass every validation.
                Mark("closed-input");
                Complete(ControlResult.Exited,true);
            }
        }
        void Require(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}
        void VerifyCounters(Frame f)=>Require(barrier!=null && barrier.Input==f.Input && barrier.Output==f.Output &&
            barrier.Ops==f.Ops,"Pause counters changed");
        void Still(Frame f)
        {
            VerifyCounters(f);
            Require(length==ArchiveStage.CurrentLength(Staging!),"Paused output length changed");
        }
        void Finish(ControlResult result)
        {
            control=0;step="idle";
            Complete(result);
        }

        void Receive(Frame f)
        {
            Require(end==null,"Frame after terminal");
            switch(f.Kind)
            {
                case "ready":
                    Require(!ready && f.Seq==0,"Unexpected ready");
                    ready=true;Mark("ready",p.Id);link.Write(1,"start");
                    if(cancel!=0)Send("cancel");
                    return;
                case "loaded":
                    Require(ready && !loaded && f.Seq==1 && f.Value>=0,"Unexpected loaded");
                    loaded=true;total=f.Value;Mark("loaded",total);return;
                case "progress":
                    Require(loaded && !released && f.Seq==0,"Unexpected progress");
                    if(f.Progress>0 && total>0)
                    {
                        int percent=(int)Math.Clamp(f.Progress*100.0/total,0,99);
                        if(percent>lastPercent){lastPercent=percent;report(percent);}
                    }
                    Mark("progress",f.Input,f.Output);
                    if(step=="activity" && (f.Input>barrier!.Input || f.Output>barrier.Output || f.Progress>barrier.Progress))
                    {
                        Mark("activity",f.Input,f.Output);
                        Finish(ControlResult.Confirmed);
                    }
                    return;
                case "released":
                    Require(loaded && !released && f.Seq==1 && f.Value>=0,"Release mismatch");
                    released=true;skipped=f.Value;Mark("released");return;
                case "end":
                    Require(ready && f.Seq==1,"Terminal mismatch");
                    terminal=Now;end=f;Mark("end",f.Input,f.Value);Complete(ControlResult.Exited,true);return;
            }
            Require(f.Seq>0 && f.Seq<=seq,"Invalid response sequence");
            if(f.Seq<seq || f.Kind=="duplicate"){Mark("stale");return;}
            switch(f.Kind)
            {
                case "cancelled" when cancel!=0: cancelAck=true;return;
                case "accepted" when step=="request": step="accepted";Mark("accepted");return;
                case "io" when step=="accepted":
                    step="io";barrier=f;length=ArchiveStage.CurrentLength(Staging!);Mark("io",f.Input,f.Output);return;
                case "point-read" or "point-write" or "point-open" or "point-seek" or "point-size" or "point-progress" when step=="io":
                    Require(loaded,"Control point outside compression");
                    Still(f);Mark(f.Kind,f.Input,f.Output);
                    cpu=p.TotalProcessorTime;stable=Now;step="quiet";return;
                case "checked" when step=="check" && f.Value==pauseSeq:
                    Still(f);
                    if(p.HasExited || stop.IsCancellationRequested){Finish(ControlResult.Exited);return;}
                    // Check itself wakes the IPC thread. CPU charged after the quiet window
                    // cannot invalidate a locked, generation-matched I/O snapshot.
                    Mark("check-cpu",p.TotalProcessorTime.Ticks-cpu.Ticks);
                    paused=true;Mark("confirmed",f.Input,f.Output);Finish(ControlResult.Confirmed);return;
                case "resumed" when step=="resume":
                    // The host snapshots counters under the lock before waking I/O.
                    // Live file length may already have advanced when this frame arrives.
                    VerifyCounters(f);paused=false;step="activity";Mark("resumed");return;
                case "late": Finish(ControlResult.Exited);return;
                default: throw new InvalidDataException($"Unexpected {f.Kind} in {step}");
            }
        }
        try
        {
            Started?.Invoke(owner);
            while(true)
            {
                if(link.Queue.TryTake(out var frame,4))Receive(frame);
                if(link.Error!=null)throw new IOException(link.Error);
                if(p.HasExited)
                {
                    if(link.Queue.IsCompleted)break;
                    if(!link.Reader.IsCompleted && !link.Reader.Wait(3000))throw new TimeoutException("Output drain");
                    continue;
                }
                if(link.Queue.IsCompleted && end==null && !p.WaitForExit(100))throw new IOException("Unexpected output EOF");
                if(end!=null)
                {
                    if(Age(terminal)>5000)throw new TimeoutException("Host shutdown");
                    continue;
                }
                if(!ready && Age(start)>6000)throw new TimeoutException("Host not ready");
                if(stop.IsCancellationRequested)
                {
                    if(cancel==0)
                    {
                        cancel=Now;Complete(ControlResult.Exited,true);Mark("cancel");
                        if(ready)Send("cancel");
                    }
                    if(Age(cancel)>1800){forced=owner.Terminate();break;}
                    continue;
                }
                // Queue an early pause immediately after Start. Confirmation still
                // requires a real callback inside the loaded compression call.
                if(!ready || released)continue;
                if(step=="idle")
                {
                    Request? request;
                    lock(gate)request=pending;
                    if(request==null)continue;
                    if(request.Pause==paused){Finish(ControlResult.Rejected);continue;}
                    control=Now;
                    if(request.Pause){step="request";Send("pause");pauseSeq=seq;}
                    else
                    {
                        Still(barrier!);
                        step="resume";Send("resume");
                        Mark("resume-sent");
                    }
                }
                if(control!=0 && Age(control)>8000)throw new TimeoutException("Control unconfirmed");
                if(step=="quiet")
                {
                    if(cpu!=p.TotalProcessorTime){cpu=p.TotalProcessorTime;stable=Now;}
                    if(Age(stable)>=200){Mark("quiet");step="check";Send("check");}
                }
            }
        }
        catch(Exception ex){error=ex.Message;owner.Terminate();}
        finally
        {
            Complete(ControlResult.Exited,true);
            if(!p.WaitForExit(5000)){owner.Terminate();if(!p.WaitForExit(3000))throw new IOException("Exit unconfirmed");}
            Mark("exit",p.ExitCode,p.TotalProcessorTime.Ticks);
            if(!Task.WaitAll([link.Reader,link.Errors],5000))throw new IOException("Drain unconfirmed");
            link.Queue.Dispose();
        }
        string details=$"{error} {link.Error} {link.Errors.Result}".Trim();
        if(error!=null || link.Error!=null)throw new IOException("Protocol unresolved: "+details);
        if(cancel!=0 && ((forced && p.ExitCode==0xB17) ||
            (cancelAck && released && p.ExitCode==2 && end?.Value==unchecked((int)0x80004004))))
            return new(-1,true,null,details);
        if(p.ExitCode!=0 || !loaded || !released || end?.Value!=0 || cancelAck ||
            (skipped==0 && end.Input!=total) || (skipped>0 && end.Input>=total))
            return new(-1,false,null,$"Host exit {p.ExitCode}, result {end?.Value}. {details}");
        return new(skipped>0?1:0,false,null,details);
    }
}
