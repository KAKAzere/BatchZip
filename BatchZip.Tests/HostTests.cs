using System.Diagnostics;
using BatchZip.Core;
using BatchZip.Infrastructure;

static partial class HostTests
{
    static void Check(bool ok,string message="assertion failed")
    {
        if(!ok)throw new InvalidOperationException(message);
    }

    internal static async Task Run(string[] args,string root)
    {
        string dir=Directory.CreateDirectory(Path.Combine(root,"out")).FullName;
        string tiny=Path.Combine(root,"小 file.txt"),big=Path.Combine(root,"big file.bin");
        File.WriteAllText(tiny,"BatchZip 1.12");
        using(var f=File.Create(big))f.SetLength(64L<<20);
        using var sample=new StreamWriter("resources.csv"){AutoFlush=true};
        sample.WriteLine("index,mode,seconds,totalMs,state,handles,threads,privateBytes,workingSet,cpuMs,heap,gc2,jobs");
        using var events=new StreamWriter("events.csv"){AutoFlush=true};
        events.WriteLine("index,tick,event,a,b");
        using var self=Process.GetCurrentProcess();
        var sw=Stopwatch.StartNew();
        int i=0;
        async Task Once(string mode)
        {
            i++;
            bool pause=mode.StartsWith("pause"),cancel=mode.EndsWith("cancel");
            string source=mode=="tiny"?tiny:big;
            var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer=Stopwatch.StartNew();
            void Log(string e,long a=0,long b=0)
            {
                lock(events)events.WriteLine($"{i},{Stopwatch.GetTimestamp()},{e},{a},{b}");
            }
            var runner=new HostRunner(dir){Observe=(e,a,b)=>{
                Log(e,a,b);
                if(e=="progress" && a>0)started.TrySetResult();
                if(e=="ready"){
                    using var child=Process.GetProcessById((int)a);
                    Log("host-memory",child.PrivateMemorySize64,child.WorkingSet64);
                    Log("host-count",child.HandleCount,child.Threads.Count);
                }
            }};
            var session=new Session(runner);
            session.Add(source);
            var job=session.Run();
            if(pause || cancel)
            {
                await Task.WhenAny(job,started.Task).WaitAsync(TimeSpan.FromSeconds(10));
                if(job.IsCompleted)throw new Exception((await job).Single().ToString());
                if(pause)
                {
                    Log("request");
                    Check(await session.PauseAsync(true),"pause");
                    Log("paused");
                    if(!cancel)
                    {
                        Log("resume");
                        Check(await session.PauseAsync(false),"resume");
                    }
                }
                if(cancel)session.Cancel();
            }
            var result=(await job).Single();
            self.Refresh();
            sample.WriteLine(FormattableString.Invariant($"{i},{mode},{sw.Elapsed.TotalSeconds:F3},{timer.Elapsed.TotalMilliseconds:F3},{result.State},{self.HandleCount},{self.Threads.Count},{self.PrivateMemorySize64},{self.WorkingSet64},{self.TotalProcessorTime.TotalMilliseconds},{GC.GetTotalMemory(false)},{GC.CollectionCount(2)},{OwnedProcess.ActiveJobs}"));
            Check(result.State==(cancel?Stage.Cancelled:Stage.Completed) && OwnedProcess.ActiveJobs==0,result.ToString());
            if(i%25==0)HandleProfile.Sample(i,"host");
        }
        if(args[1]=="matrix")
        {
            await Matrix(root);
            return;
        }
        if(args[1]=="suite")
        {
            await Suite(root,tiny,big);
            return;
        }
        if(args[1]=="smoke")
        {
            foreach(var mode in new[]{"tiny","pause","pause-cancel","cancel"})await Once(mode);
        }
        else if(args[1]=="stress")
        {
            for(int j=0;j<100;j++)await Once("tiny");
            Console.WriteLine($"100 tiny tasks {sw.Elapsed.TotalSeconds} seconds");
            var mixed=Stopwatch.StartNew();
            int k=0;
            while(mixed.Elapsed.TotalSeconds<int.Parse(args[2]))
            {
                await Once(new[]{"tiny","pause-cancel","cancel","tiny","pause"}[k++%5]);
                await Task.Delay(args.Length>3?int.Parse(args[3]):2000); // pacing only
            }
            Console.WriteLine($"mixed={mixed.Elapsed.TotalSeconds} count={k}");
        }
        else throw new ArgumentException();
        Check(!Directory.EnumerateDirectories(dir).Any(),"stage retained");
        foreach(var file in Directory.GetFiles(dir,"小*.zip"))
            await Stability.Verify(file,tiny,Path.Combine(root,"verify",Path.GetFileNameWithoutExtension(file)));
        var large=Directory.GetFiles(dir,"big*.zip");
        if(large.Length>0){
            await Stability.Verify(large[0],big,Path.Combine(root,"verify","big"));
            foreach(var other in large.Skip(1)){
                // Identical immutable input and archive bytes allow reuse of the verified extraction.
                Check(File.ReadAllBytes(other).SequenceEqual(File.ReadAllBytes(large[0])),"non-identical large archive");
            }
        }
        Console.WriteLine($"PASS {i} tasks, {large.Length} large");
    }
}
