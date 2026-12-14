using BatchZip.Core;
using Microsoft.Win32;
using System.Text;
using System.Text.RegularExpressions;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BatchZip.Tests")]
namespace BatchZip.Infrastructure;

public sealed class Messages
{
    readonly StringBuilder tail = new();
    public override string ToString() => tail.ToString();
    public async Task Read(Stream stream,Action<int> report)
    {
        using var reader=new StreamReader(stream,Encoding.UTF8,leaveOpen:true);
        var buffer=new char[2048];
        var line=new StringBuilder();
        void Flush()
        {
            if (line.Length==0) return;
            string text=line.ToString();
            line.Clear();
            var matches=Regex.Matches(text,@"(?<!\d)(100|[1-9]?\d)%");
            if (matches.Count>0) report(int.Parse(matches[^1].Groups[1].Value));
            tail.AppendLine(text);
            if (tail.Length>16384) tail.Remove(0,tail.Length-16384);
        }
        int count;
        while ((count=await reader.ReadAsync(buffer))>0)
            for (int i=0;i<count;i++)
                if (buffer[i] is '\r' or '\n') Flush();
                else if (line.Length<16384) line.Append(buffer[i]);
        Flush();
    }
}

public sealed class SevenZip(string folder,string format="zip") : IRunner
{
    readonly object gate=new();
    OwnedProcess? current;
    public string? Staging { get; private set; }
    public int? Pid { get { lock(gate) return current?.Child.Id; } }
    public static string? Locate(IEnumerable<string> folders) =>
        folders.Where(Path.IsPathFullyQualified).Select(p=>Path.Combine(p,"7z.exe")).FirstOrDefault(File.Exists);
    public static IEnumerable<string> RegistryFolders()
    {
        foreach (var key in new[]{@"HKEY_LOCAL_MACHINE\SOFTWARE\7-Zip",@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\7-Zip",@"HKEY_CURRENT_USER\SOFTWARE\7-Zip"})
            if (Registry.GetValue(key,"Path",null) is string path) yield return path;
    }
    public static string Detect() => Locate((Environment.GetEnvironmentVariable("PATH")??"").Split(';')) ??
        Locate(RegistryFolders()) ?? Locate([@"C:\Program Files\7-Zip",@"C:\Program Files (x86)\7-Zip",@"D:\Program Files\7-Zip"]) ??
        throw new FileNotFoundException("7-Zip missing");

    internal Func<string,int,bool>? Fault { get; init; }
    internal Action<string>? BeforePublish { get; init; }
    internal Guid? FirstReservation { get; init; }
    int running;

    internal void FailOwnedWorkerForTest()
    {
        lock(gate) (current ?? throw new InvalidOperationException()).Child.Kill();
    }

    public bool SetPaused(bool pause) => Control(pause)==ControlResult.Confirmed;

    public ControlResult Control(bool pause)
    {
        lock(gate)
        {
            if (current==null) return pause ? ControlResult.Rejected : ControlResult.Unknown;
            if (current.SetPaused(pause)) return ControlResult.Confirmed;
            if (current.ControlLost) return ControlResult.Unknown;
            return current.Child.HasExited ? ControlResult.Exited : ControlResult.Rejected;
        }
    }

    public async Task<Execution> Execute(string source,Action<int> progress,CancellationToken stop)
    {
        if (Interlocked.Exchange(ref running,1)!=0) throw new InvalidOperationException("Runner busy");
        Staging=null;
        try { return await Task.Run(()=>Run(source,progress,stop)).ConfigureAwait(false); }
        catch (Exception ex) { return new(-1,false,Staging,$"{ex.Message} {Staging}",false); }
        finally { Volatile.Write(ref running,0); }
    }

    async Task<Execution> Run(string source,Action<int> progress,CancellationToken stop)
    {
        if (format is not ("zip" or "7z")) throw new ArgumentException(nameof(format));
        if (!File.Exists(source) && !Directory.Exists(source)) return new(-1,false,null,"Missing input");
        var destination=Path.GetFullPath(folder);
        Directory.CreateDirectory(destination);
        string name=Directory.Exists(source)?Path.GetFileName(source):Path.GetFileNameWithoutExtension(source);
        using var stage=new ArchiveStage(destination,format,FirstReservation);
        Staging=stage.PathName;
        var messages=new Messages();
        int code;
        bool killed=false;
        string? failure=null;
        using (var child=new OwnedProcess(Detect(),["a","-t"+format,"-y","-bsp1","-bso0","-bse1","-sccUTF-8",Staging,source],destination) { Fault=Fault })
        {
            lock(gate) current=child;
            var drain=Task.Run(()=>messages.Read(child.Output,progress));
            try
            {
                using var registration=stop.Register(()=> { lock(gate) killed|=child.Terminate(); });
                while (!child.Child.WaitForExit(25))
                {
                    stage.Observe();
                    lock (gate)
                    {
                        if (!stop.IsCancellationRequested) child.VerifyPause();
                        if (!drain.IsFaulted && !child.ControlLost && !stop.IsCancellationRequested) continue;
                        if (drain.IsFaulted || child.ControlLost) child.Terminate();
                        else killed|=child.Terminate();
                    }
                    if (!child.Child.WaitForExit(6000)) throw new TimeoutException("Unconfirmed exit");
                    break;
                }
                stage.Observe();
                code=child.Child.ExitCode;
                if (Fault?.Invoke("timeout",0)==true) throw new TimeoutException("Injected exit timeout");
                if (Fault?.Invoke("unknown",0)==true) throw new IOException("Injected unconfirmed exit");
                await drain.WaitAsync(TimeSpan.FromSeconds(6));
                if (child.ControlLost) failure=child.ControlError;
            }
            finally
            {
                lock(gate) current=null;
                if (!drain.IsCompleted)
                {
                    child.Terminate();
                    child.StopJob();
                    await drain.WaitAsync(TimeSpan.FromSeconds(6));
                }
            }
        }
        if (Fault?.Invoke("release",0)==true) throw new IOException("Injected resource release failure");
        bool publish=code is 0 or 1;
        if (publish) BeforePublish?.Invoke(Staging);
        string? archive;
        try { archive=stage.Finish(destination,name,format,publish); }
        catch (Exception ex) when (stage.Published!=null)
        {
            return new(code,false,stage.Published,$"Published {stage.Published}. Staging cleanup failed at {Staging}. {ex.Message}",false);
        }
        string details=messages.ToString();
        if (!publish) details=$"7-Zip exit {code}. {failure} {details}";
        return new(code,killed && code==0xB17 && failure==null,archive,details);
    }
}
