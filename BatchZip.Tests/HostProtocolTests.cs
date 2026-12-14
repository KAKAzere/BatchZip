using BatchZip.Core;
using BatchZip.Infrastructure;
using System.Diagnostics;
using System.Text;

static partial class HostTests
{
    // A separate deliberately nonconforming process, never shipped with the app.
    internal static int Fault(string mode,string id)
    {
        void Frame(int seq,string kind,long value=0)
        {
            Console.Write($"1 {id} {seq} {kind} {Stopwatch.GetTimestamp()} 0 0 0 0 0 {value}\n");
            Console.Out.Flush();
        }
        if(mode=="badout"){Console.Write("bad\n");return 0;}
        if(mode=="shortout"){Console.Write("1 ");return 0;}
        if(mode=="wrongid")id=Guid.NewGuid().ToString("N");
        Frame(0,"ready");
        if(Console.ReadLine()==null)return 1;
        if(mode=="exit-zero")return 0;
        Frame(1,"loaded");
        if(mode=="stall")
        {
            Thread.Sleep(TimeSpan.FromSeconds(15));
            return 1;
        }
        if(mode=="stale")
        {
            if(Console.ReadLine()==null)return 1;
            Frame(1,"accepted");
            Frame(1,"io");
            Frame(1,"point-read");
        }
        if(mode=="storm")
        {
            var command=Task.Run(Console.ReadLine);
            for(int j=0;j<100000 && !command.IsCompleted;j++)Frame(0,"progress");
            if(command.Result!=$"1 {id} 2 cancel")return 1;
            Frame(2,"cancelled");
            Frame(1,"released");
            Frame(1,"end",unchecked((int)0x80004004));
            return 2;
        }
        if(mode=="burst")
        {
            Console.Error.Write(new string('X',100000));
            for(int j=0;j<25000;j++)Frame(0,"progress");
        }
        Frame(1,"end");
        return 0; // no release evidence, never valid for publication
    }

    static async Task Substitute(string dir,string source,string mode)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stale=0,progress=0;
        var cancellation=new Stopwatch();
        var engine=new HostRunner(dir){
            TestProcess=(args,h)=>new OwnedProcess(Environment.ProcessPath!,["host-fault",mode,args[0]],dir,archive:h),
            Observe=(e,_,_)=>{if(e=="loaded")ready.TrySetResult();if(e=="stale")stale++;
                if(e=="progress" && ++progress==50 && mode=="storm"){cancellation.Start();stop.Cancel();}}
        };
        var task=engine.Execute(source,_=>{},stop.Token);
        if(mode is "stall" or "stale")
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(6));
            if(mode=="stall")stop.Cancel();
            else Check(await engine.ControlAsync(true)!=ControlResult.Confirmed);
        }
        var result=await task.WaitAsync(TimeSpan.FromSeconds(15));
        Console.WriteLine($"{mode} code={result.Code} settled={result.Settled} detail={result.Details[..Math.Min(140,result.Details.Length)]}");
        Check(result.Code<0 && result.Terminated==(mode is "stall" or "storm") && !Directory.GetFiles(dir,"*.zip").Any());
        if(mode=="storm"){
            Console.WriteLine($"storm progress={progress} cancellation={cancellation.Elapsed.TotalMilliseconds}");
            Check(progress>=50 && cancellation.Elapsed.TotalMilliseconds<1800);
        }
        if(mode=="stale")Check(stale==3);
        if(mode=="burst")Check(result.Details.Length is >=4096 and <4300);
        if(mode is "badout" or "shortout" or "wrongid")Check(!result.Settled && File.Exists(engine.Staging));
    }

    static async Task Raw(string dir,string input,string mode)
    {
        string id=Guid.NewGuid().ToString("N");
        string file=Path.Combine(dir,"probe.zip");
        using(var payload=File.OpenHandle(file,FileMode.CreateNew,FileAccess.Write,FileShare.Read|FileShare.Inheritable))
        using(var owner=new OwnedProcess(HostRunner.Executable,[id,input,"zip",payload.DangerousGetHandle().ToString(),"3","2"],dir,archive:payload))
        {
            var error=Task.Run(()=>HostLink.Drain(owner.Error!));
            using var reader=new StreamReader(owner.Output,Encoding.ASCII,leaveOpen:true);
            void Write(string message)=>owner.Input!.Write(Encoding.ASCII.GetBytes(message));
            async Task<string> Next()=>await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) ?? throw new EndOfStreamException();
            Check((await Next()).StartsWith($"1 {id} 0 ready "));
            if(mode=="version")Write($"2 {id} 1 start\n");
            else if(mode=="bad")Write("abc\n");
            else if(mode=="oversize")Write(new string('a',513)+"\n");
            else if(mode=="truncated"){Write($"1 {id}");owner.Input!.Dispose();}
            else
            {
                Write($"1 {id} 1 start\n");
                Check((await Next()).Contains(" 1 loaded "));
                if(mode=="outclosed")owner.Output.Dispose();
                if(mode=="eof")
                {
                    Write($"1 {id} 2 pause\n");
                    while(!(await Next()).Contains(" point-")){}
                    owner.Input!.Dispose();
                }
                if(mode=="duplicate")
                {
                    Write($"1 {id} 2 pause\n1 {id} 2 pause\n");
                    bool seen=false,reached=false;
                    while(!seen || !reached)
                    {
                        var m=await Next();
                        seen|=m.Contains(" 2 duplicate ");
                        reached|=m.Contains(" 2 point-");
                    }
                    Write($"1 {id} 3 resume\n1 {id} 3 resume\n");
                    while(!(await Next()).Contains(" 3 duplicate ")){}
                }
                if(mode=="final")
                {
                    while(!(await Next()).Contains(" 1 released ")){}
                    Write($"1 {id} 2 pause\n");
                }
            }
            var rest=mode=="outclosed"?Task.FromResult(""):reader.ReadToEndAsync();
            Check(owner.Child.WaitForExit(15000),"raw exit");
            string transcript=await rest;
            Console.WriteLine($"{mode} exit={owner.Child.ExitCode} stderr={await error}");
            if(mode is "duplicate" or "final")
                Check(owner.Child.ExitCode==0 && transcript.Contains(" 1 end ") && !transcript.Contains(" checked "));
            else if(mode=="outclosed")Check(owner.Child.ExitCode==80);
            else Check(owner.Child.ExitCode==1 && (await error).Length>0);
        }
        if(mode is "duplicate" or "final")
            await Stability.Verify(file,input,Path.Combine(dir,"extracted"));
    }
}
