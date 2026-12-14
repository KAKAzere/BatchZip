
using System.Text;
using System.Collections.Concurrent;
namespace BatchZip.Infrastructure;

record Frame(int Seq,string Kind,long Tick,long Input,long Output,long Progress,long Ops,long Opens,long Value);
sealed class HostLink {
    public readonly BlockingCollection<Frame> Queue=new(256);
    public string? Error;
    public int Bytes,Count;
    readonly string id;
    readonly OwnedProcess child;
    public readonly Task Reader;
    public readonly Task<string> Errors;
    public static Task<T> Threaded<T>(Func<T> f)=>Task.Run(f);
    public static string Drain(Stream stream){
        var tail=new StringBuilder();
        using var r=new StreamReader(stream,leaveOpen:true);
        char[] buf=new char[1024];
        int n;
        while((n=r.Read(buf))!=0){tail.Append(buf,0,n);if(tail.Length>4096)tail.Remove(0,tail.Length-4096);}
        return tail.ToString();
    }
    public HostLink(OwnedProcess owner,string token){
        child=owner;id=token;
        Errors=Threaded(()=>Drain(child.Error!));
        Reader=Threaded(()=>{
            try{
                using var reader=new StreamReader(child.Output,Encoding.ASCII,false,1024,true);
                StringBuilder b=new();
                int ch;
                
                while((ch=reader.Read())>=0){
                    Bytes++;
                    if(ch!=10){
                        if(ch<32 || ch>126 || b.Length>=512)throw new InvalidDataException("frame length");
                        b.Append((char)ch);continue;
                    }
                    var f=b.ToString().Split(' ');b.Clear();
                    if(f.Length!=11 || f[0]!="1" || f[1]!=id)throw new InvalidDataException("bad frame");
                    var m=new Frame(int.Parse(f[2]),f[3],long.Parse(f[4]),long.Parse(f[5]),long.Parse(f[6]),long.Parse(f[7]),long.Parse(f[8]),long.Parse(f[9]),long.Parse(f[10]));
                    Count++;
                    if(m.Kind=="progress" && Queue.Count>100)continue;
                    if(!Queue.TryAdd(m) && m.Kind!="progress")throw new IOException("consumer overflow");
                }
                if(b.Length!=0)throw new InvalidDataException("incomplete");
            }catch(Exception e){Error=e.Message;}
            finally{Queue.CompleteAdding();}
            return 0;
        });
    }
    public void Write(int seq,string op){
        byte[] bytes=Encoding.ASCII.GetBytes($"1 {id} {seq} {op}\n");
        child.Input!.WriteAsync(bytes.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
    }
}

