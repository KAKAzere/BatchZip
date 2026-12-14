using System.Diagnostics;
using System.Threading.Channels;
using System.Globalization;
namespace BatchZip.CompressionHost;

public sealed class Control(string id,string root,int level) {
    public const int Abort=unchecked((int)0x80004004);
    public readonly string Root=root;
    public long Total,Skipped;
    public readonly int Level=level;
    public readonly object Sync=new();
    public long BytesIn,BytesOut,Progress,Ops,Opens;
    public bool Final,Cancelled,Reached,Sealed;
    public int Pending;
    public string? Fault;
    long last;
    bool resumed;
    public readonly Channel<string> Frames=Channel.CreateBounded<string>(64);
    public int Fail(Exception e){lock(Sync)Fault??=e.Message;return Abort;}
    public void Send(int seq,string kind,long value=0) {
        if(Sealed || (kind=="progress" && Frames.Reader.Count>=24))return;
        string line=$"1 {id} {seq} {kind} {Stopwatch.GetTimestamp()} {BytesIn} {BytesOut} {Progress} {Ops} {Opens} {value}";
        if(!Frames.Writer.TryWrite(line) && kind!="progress")Environment.Exit(79);
    }
    public bool Enter(string op){
        while(Pending!=0 && !Cancelled){
            if(!Reached){Reached=true;Send(Pending,"point-"+op);}
            Monitor.Wait(Sync);
        }
        if(Cancelled)return false;
        Ops++;
        if(op=="open")Opens++;
        long now=Stopwatch.GetTimestamp();
        if(resumed || now-last>Stopwatch.Frequency/100){
            last=now;resumed=false;Send(0,"progress",op=="open"?1:op=="seek"?2:0);
        }
        return true;
    }
    public void Stop(int seq){
        lock(Sync){Cancelled=true;Monitor.PulseAll(Sync);if(seq>0)Send(seq,"cancelled");}
    }
    public void Command(int seq,string op){
        lock(Sync){
            if(Sealed)return;
            if(Final || Cancelled){Send(seq,"late");return;}
            if(op=="pause" && Pending==0){
                Pending=seq;Reached=false;

                Send(seq,"accepted");
                Send(seq,"io");
            }else if(op=="check" && Pending!=0 && Reached)Send(seq,"checked",Pending);
            else if(op=="resume" && Pending!=0){
                Pending=0;resumed=true;Send(seq,"resumed");Monitor.PulseAll(Sync);
            }else if(op=="cancel")Stop(seq);
            else Send(seq,"rejected");
        }
    }
}
class Program {
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nint GetStdHandle(int n);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",SetLastError=true)] static extern bool WriteFile(nint h,byte[] buffer,int size,out int written,nint overlap);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern nint GetModuleHandleW(string module);
    static string Read(){
        var line=new System.Text.StringBuilder();
        while(true){
            int b=Console.In.Read();
            if(b<0)throw new EndOfStreamException(line.Length==0?"EOF":"truncated");
            if(b==10)return line.ToString();
            if(b<32 || b>126 || line.Length>=512)throw new InvalidDataException("frame");
            line.Append((char)b);
        }
    }
    static int Main(string[] a){
        if(a.Length!=6 || !Guid.TryParseExact(a[0],"N",out _) || a[2] is not ("zip" or "7z")
            || !long.TryParse(a[3],out var handle) || !int.TryParse(a[4],out var level) || level is <0 or >9
            || !int.TryParse(a[5],out var mt) || mt is <0 or >256)return 72;
        using var target=new Microsoft.Win32.SafeHandles.SafeFileHandle((nint)handle,true);
        string id=a[0],source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(a[1]));
        var c=new Control(id,Path.GetDirectoryName(source) ?? throw new ArgumentException("Source root"),level);
        var output=Task.Factory.StartNew(()=>{
            try{
                var handle=GetStdHandle(-11);
                while(c.Frames.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    while(c.Frames.Reader.TryRead(out var line)){
                        byte[] msg=System.Text.Encoding.ASCII.GetBytes(line+"\n");
                        if(!WriteFile(handle,msg,msg.Length,out int written,0) || written!=msg.Length)Environment.Exit(80);
                    }
            }catch{Environment.Exit(80);}
        },TaskCreationOptions.LongRunning);

        int previous=0;
        (int seq,string op) Next(){
            string[] f=Read().Split(' ');
            if(f.Length!=4 || f[0]!="1" || f[1]!=id || !int.TryParse(f[2],NumberStyles.None,CultureInfo.InvariantCulture,out int q))
                throw new InvalidDataException("protocol");
            if(q<=previous)return(q,"duplicate");
            if(q!=previous+1)throw new InvalidDataException("sequence");
            previous=q;
            return(q,f[3]);
        }
        int result=-1;
        try{
            c.Send(0,"ready");
            if(Next()!=(1,"start"))throw new InvalidDataException("start");
            new Thread(()=>{
                try {
                    while(true){
                        var (seq,op)=Next();
                        if(op=="duplicate"){lock(c.Sync)c.Send(seq,"duplicate");continue;}
                        if(op is not ("pause" or "resume" or "cancel" or "check"))throw new InvalidDataException("unknown command");
                        c.Command(seq,op);
                    }
                }catch(Exception ex){
                    lock(c.Sync){
                        if(c.Sealed)return;
                        c.Fail(ex);
                        c.Stop(0);
                    }
                }
            }){IsBackground=true}.Start();
            var files=Enumerate(source).ToArray();
            c.Total=files.Where(File.Exists).Sum(f=>new FileInfo(f).Length);
            int hr=Adapter.Run(files,target,a[2],mt,c);
            if(GetModuleHandleW("7z.dll")!=0 || !target.IsClosed)throw new IOException("Native release incomplete");
            lock(c.Sync){
                c.Send(1,"released",c.Skipped);
                result=hr;
            }
        }catch(Exception ex){Console.Error.WriteLine(ex.Message);result=-1;}
        lock(c.Sync){
            if(c.Fault!=null){Console.Error.WriteLine(c.Fault);result=-1;}
            c.Final=true;
            c.Send(1,"end",result);
            c.Sealed=true;
            c.Frames.Writer.Complete();
        }
        if(!output.Wait(3000))return 81;
        return result==0?0:result==Control.Abort && c.Cancelled?2:1;
    }

    static IEnumerable<string> Enumerate(string path){
        var attributes=File.GetAttributes(path);
        if(attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException("Links unsupported");
        yield return path;
        if(attributes.HasFlag(FileAttributes.Directory))
            foreach(var entry in Directory.EnumerateFileSystemEntries(path))
                foreach(var item in Enumerate(entry))yield return item;
    }
}
