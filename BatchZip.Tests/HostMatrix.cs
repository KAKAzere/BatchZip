using BatchZip.Core;
using BatchZip.Infrastructure;
using System.Diagnostics;

static partial class HostTests
{
    static async Task Matrix(string root)
    {
        string large=Path.Combine(root,"大 file.bin"),random=Path.Combine(root,"random.bin");
        var rnd=new Random(112);
        byte[] buf=new byte[1<<20];
        using(var file=File.Create(large))
        {
            for(int i=0;i<256;i++){
                rnd.NextBytes(buf.AsSpan(0,32768));
                file.Write(buf);
            }
        }
        using(var file=File.Create(random))
        {
            for(int i=0;i<32;i++){rnd.NextBytes(buf);file.Write(buf);}
        }
        using var log=new StreamWriter("matrix.csv"){AutoFlush=true};
        log.WriteLine("task,attempt,tick,event,a,b");
        foreach(var (source,fmt,level,mt) in new[]{
            (large,"zip",5,4),(large,"7z",3,4),(random,"zip",9,1),(random,"7z",9,2)})
        {
            string name=$"{fmt}-x{level}-mt{mt}";
            int attempt=0;
            long total=new FileInfo(source).Length;
            var d=Directory.CreateDirectory(Path.Combine(root,name)).FullName;
            var pulses=Enumerable.Range(0,6).Select(_=>new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            OwnedProcess? host=null;
            long terminalBytes=0;
            void Log(string kind,long a=0,long b=0)
            {
                lock(log)log.WriteLine($"{name},{attempt},{Stopwatch.GetTimestamp()},{kind},{a},{b}");
            }
            HostRunner runner=null!;
            runner=new HostRunner(d,fmt,level,mt){
                Started=p=>host=p,
                Observe=(kind,a,b)=>{
                    Log(kind,a,b);
                    if(kind=="end")terminalBytes=a;
                    // Deliberately lag the receiver on one resume. The writer can advance first.
                    if(kind=="resume-sent" && attempt==1){
                        Thread.Sleep(70);
                        Log("delayed-observation",ArchiveStage.CurrentLength(runner.Staging!));
                    }
                }
            };
            var session=new Session(runner);
            var entry=session.Add(source);
            session.Changed+=()=>{
                for(int i=0;i<pulses.Length;i++)if(entry.Percent>=(i+1)*12)pulses[i].TrySetResult();
            };
            var job=session.Run();
            try
            {
                for(int j=0;j<pulses.Length;j++){
                    await Task.WhenAny(job,pulses[j].Task).WaitAsync(TimeSpan.FromSeconds(90));
                    Check(!job.IsCompleted,"early end");
                    attempt=j+1;
                    Log("request");
                    Check(await session.PauseAsync(true) && entry.State==Stage.Paused,"unconfirmed");
                    long size=ArchiveStage.CurrentLength(runner.Staging!);
                    var p=host!.Child;
                    Log("paused",size,p.TotalProcessorTime.Ticks);
                    await Task.Delay(j==2?2000:200);
                    Log("held",ArchiveStage.CurrentLength(runner.Staging!),p.TotalProcessorTime.Ticks);
                    Check(ArchiveStage.CurrentLength(runner.Staging!)==size && !p.HasExited,"not held");
                    Log("resume");
                    Check(await session.PauseAsync(false) && entry.State==Stage.Running,"resume");
                }
                var r=(await job).Single();
                Check(r.State==Stage.Completed && terminalBytes==total && OwnedProcess.ActiveJobs==0,r.ToString());
                await Stability.Verify(r.Facts.Archive!,source,Path.Combine(d,"extract"));
                Console.WriteLine($"PASS {name} pauses={attempt} bytes={terminalBytes}");
            }
            finally{session.Cancel();Console.WriteLine((await job).Single());}
        }
    }
}
