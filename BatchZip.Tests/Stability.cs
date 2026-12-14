using BatchZip.Infrastructure;
using System.Diagnostics;
using System.Security.Cryptography;

static class Stability
{
    public static async Task Run(string root,int seconds,bool profile=false)
    {
        if (!Path.GetFileName(root).StartsWith("stress-") || Directory.GetDirectories(root).Length>0)
            throw new InvalidOperationException("Use a fresh stress directory");
        var destination=Directory.CreateDirectory(Path.Combine(root,"out")).FullName;
        var tiny=Path.Combine(root,"tiny.txt");
        File.WriteAllText(tiny,"Phase 1.9");
        var big=Path.Combine(root,"data.bin");
        using (var input=File.Create(big)) input.SetLength(32L<<20);
        using var self=Process.GetCurrentProcess();
        using var csv=new StreamWriter("resources.csv"){AutoFlush=true};
        csv.WriteLine("seconds,phase,count,completed,cancelled,cycles,handles,threads,private,working,cpuMs,cpuPct,processes,activeJobs,files,gc0,gc1,gc2,heap");
        int count=0,completed=0,cancelled=0,cycles=0;
        var timer=Stopwatch.StartNew();
        double previous=0,previousCpu=self.TotalProcessorTime.TotalMilliseconds;
        var engine=new SevenZip(destination);
        void Sample(string phase)
        {
            self.Refresh();
            double now=timer.Elapsed.TotalSeconds,cpu=self.TotalProcessorTime.TotalMilliseconds;
            double percent=(cpu-previousCpu)/Math.Max(0.001,now-previous)/10;
            int files=Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).Count();
            int processes=1+(engine.Pid.HasValue?1:0);
            csv.WriteLine(FormattableString.Invariant($"{now:F3},{phase},{count},{completed},{cancelled},{cycles},{self.HandleCount},{self.Threads.Count},{self.PrivateMemorySize64},{self.WorkingSet64},{cpu},{percent:F3},{processes},{OwnedProcess.ActiveJobs},{files},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{GC.GetTotalMemory(false)}"));
            if (processes!=1 || OwnedProcess.ActiveJobs!=0) throw new Exception("Unsettled worker");
            if (profile && (count%50==0 || phase=="end")) HandleProfile.Sample(count,phase);
            previous=now;
            previousCpu=cpu;
        }
        async Task Once(string phase,bool cancel,bool pause)
        {
            using var stop=new CancellationTokenSource();
            using var started=new ManualResetEventSlim();
            var task=engine.Execute(cancel?big:tiny,_=>started.Set(),stop.Token);
            if (cancel)
            {
                try
                {
                    if (!started.Wait(5000)) throw new Exception("No progress");
                    if (pause)
                    {
                        if (!engine.SetPaused(true) || !engine.SetPaused(false)) throw new Exception("Pause cycle failed");
                        cycles++;
                    }
                }
                finally { stop.Cancel(); }
            }
            var result=await task;
            if (!result.Settled || result.Terminated!=cancel || (!cancel && result.Code!=0))
                throw new Exception(result.ToString());
            if (cancel) cancelled++;
            else completed++;
            count++;
            if (count%10==0 || count==1) Sample(phase);
        }
        Sample("start");
        for(int i=0;i<200;i++) await Once("fast",false,false);
        for(int i=0;i<50;i++) await Once("cancel",true,false);
        for(int i=0;i<50;i++) await Once("pause",true,true);
        var mixed=Stopwatch.StartNew();
        int mix=0;
        while (mixed.Elapsed.TotalSeconds<seconds)
        {
            await Once("mixed",mix%3!=0,mix%3==2);
            mix++;
            // Limit throughput and disk churn. Task completion is independently confirmed.
            if (!profile) await Task.Delay(1000);
        }
        Sample("end");
        Console.WriteLine($"mixedSeconds={mixed.Elapsed.TotalSeconds:F3} mixed={mix} count={count} completed={completed} cancelled={cancelled} cycles={cycles}");
        var archives=Directory.GetFiles(destination,"*.zip");
        if (archives.Length!=completed || Directory.GetDirectories(destination).Length!=0) throw new Exception("Residuals");
        foreach (var archive in archives)
            await Verify(archive,tiny,Path.Combine(root,"verify",Path.GetFileNameWithoutExtension(archive)));
        Console.WriteLine($"PASS verified={archives.Length}");
    }

    internal static async Task Verify(string archive,string source,string output)
    {
        foreach(string command in new[]{"t","x"})
        {
            var info=new ProcessStartInfo(SevenZip.Detect()){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
            info.ArgumentList.Add(command);
            info.ArgumentList.Add(archive);
            if (command=="x") info.ArgumentList.Add("-o"+output);
            using var process=Process.Start(info)!;
            string log=await process.StandardOutput.ReadToEndAsync();
            process.WaitForExit();
            if (process.ExitCode!=0) throw new Exception(log);
        }
        var extracted=Directory.GetFiles(output,"*",SearchOption.AllDirectories).Single();
        using var input=File.OpenRead(source);
        using var copy=File.OpenRead(extracted);
        var hash=SHA256.HashData(input);
        if (Path.GetRelativePath(output,extracted)!=Path.GetFileName(source) || !SHA256.HashData(copy).SequenceEqual(hash))
            throw new Exception(archive);
        Console.WriteLine($"verified t/x {archive} {Path.GetFileName(source)} {Convert.ToHexString(hash)}");
    }
}
