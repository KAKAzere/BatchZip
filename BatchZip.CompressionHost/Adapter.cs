using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
namespace BatchZip.CompressionHost;

// 7-Zip 26.06 x64. ISequentialInStream, ISequentialOutStream, IOutStream,
// IArchiveUpdateCallback with inherited IProgress slots. Keep HRESULTs intact.

[ComVisible(true), Guid("23170F69-40C1-278A-0000-000300010000"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public unsafe interface Input {
    [PreserveSig] int Read(byte* data,uint size,uint* processed);
}
[ComVisible(true), Guid("23170F69-40C1-278A-0000-000300020000"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public unsafe interface Output {
    [PreserveSig] int Write(byte* data,uint size,uint* processed);
}
[ComVisible(true), Guid("23170F69-40C1-278A-0000-000300040000"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public unsafe interface SeekOutput {
    [PreserveSig] int Write(byte* data,uint size,uint* processed);
    [PreserveSig] int Seek(long offset,uint origin,ulong* position);
    [PreserveSig] int SetSize(ulong size);
}
[ComVisible(true), Guid("23170F69-40C1-278A-0000-000600800000"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public unsafe interface Update {
    [PreserveSig] int SetTotal(ulong total);
    [PreserveSig] int SetCompleted(long* completed);
    [PreserveSig] int GetUpdateItemInfo(uint i,int* data,int* props,uint* index);
    [PreserveSig] int GetProperty(uint i,uint prop,byte* value);
    [PreserveSig] int GetStream(uint i,nint* stream);
    [PreserveSig] int SetOperationResult(int result);
}

[ComVisible(true),ClassInterface(ClassInterfaceType.None)]
public unsafe sealed class Source(string file,Control gate) : Input,IDisposable {
    readonly FileStream input=File.OpenRead(file);
    public int Read(byte* data,uint size,uint* processed) {
        try {
            lock(gate.Sync) {
                if(processed!=null)*processed=0;
                if(!gate.Enter("read"))return Control.Abort;
                int n=input.Read(new Span<byte>(data,(int)Math.Min(size,262144u)));
                if(processed!=null)*processed=(uint)n;
                gate.BytesIn+=n;

                return 0;
            }
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public void Dispose()=>input.Dispose();
}

[ComVisible(true),ClassInterface(ClassInterfaceType.None)]
public unsafe sealed class Target(SafeFileHandle handle,Control gate) : Output,SeekOutput,IDisposable {
    readonly FileStream file=new(handle,FileAccess.Write,1);
    public int Write(byte* data,uint size,uint* processed) {
        try {
            lock(gate.Sync) {
                if(processed!=null)*processed=0;
                if(!gate.Enter("write"))return Control.Abort;
                file.Write(new ReadOnlySpan<byte>(data,checked((int)size)));
                if(processed!=null)*processed=size;
                gate.BytesOut+=size;
                return 0;
            }
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public int Seek(long offset,uint origin,ulong* position) {
        try {
            lock(gate.Sync) {
                if(!gate.Enter("seek"))return Control.Abort;
                var pos=file.Seek(offset,(SeekOrigin)origin);
                if(position!=null)*position=(ulong)pos;
                return 0;
            }
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public int SetSize(ulong size) {
        try {
            lock(gate.Sync) {
                if(!gate.Enter("size"))return Control.Abort;
                file.SetLength(checked((long)size));return 0;
            }
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public void Dispose()=>file.Dispose();
}

[ComVisible(true),ClassInterface(ClassInterfaceType.None)]
public unsafe sealed class Items(string[] files,Control gate) : Update,IDisposable {
    readonly List<Source> sources=[];
    public int SetTotal(ulong total)=>0;
    public int SetCompleted(long* completed) {
        try {
            lock(gate.Sync){
                if(!gate.Enter("progress"))return Control.Abort;
                if(completed!=null)gate.Progress=*completed;
                return 0;
            }
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public int GetUpdateItemInfo(uint i,int* data,int* props,uint* index) {
        if(data!=null)*data=1;
        if(props!=null)*props=1;
        if(index!=null)*index=uint.MaxValue;
        return 0;
    }
    public int GetProperty(uint i,uint prop,byte* value) {
        try {
            new Span<byte>(value,24).Clear();
            if(prop==3){*(ushort*)value=8; *(nint*)(value+8)=Marshal.StringToBSTR(Path.GetRelativePath(gate.Root,files[i]));}
            if(prop==6 || prop==21){*(ushort*)value=11;if(prop==6 && Directory.Exists(files[i]))*(short*)(value+8)=-1;}
            if(prop==7 && !Directory.Exists(files[i])){*(ushort*)value=21; *(long*)(value+8)=new FileInfo(files[i]).Length;}
            return 0;
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public int GetStream(uint i,nint* stream) {
        try {
            *stream=0;
            lock(gate.Sync) {
                if(!gate.Enter("open"))return Control.Abort;
                if(Directory.Exists(files[i]))return 0;
                Source source;
                try { source=new Source(files[i],gate); }
                catch (IOException ex) when ((ex.HResult & 65535)==32) {
                    gate.Skipped++;
                    Console.Error.WriteLine(ex.Message);
                    return 1; // S_FALSE skips a locked item
                }
                sources.Add(source);
                *stream=Marshal.GetComInterfaceForObject(source,typeof(Input));
                return 0;
            }
        }catch(Exception ex){return gate.Fail(ex);}
    }
    public int SetOperationResult(int result)=>result==0?0:Control.Abort;
    public void Dispose(){foreach(var s in sources)s.Dispose();}
}

public static unsafe class Adapter {
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern nint LoadLibraryExW(string file,nint reserved,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetModuleFileNameW(nint module,System.Text.StringBuilder name,int size);
    public static int Run(string[] files,SafeFileHandle target,string format,int mt,Control gate) {
        // Only machine-wide installations or known Program Files locations.
        string? installed=Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\7-Zip","Path",null) as string;
        var dll=new[]{installed,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"7-Zip"),@"D:\Program Files\7-Zip"}
            .Where(p=>p!=null && Path.IsPathFullyQualified(p)).Select(p=>Path.GetFullPath(Path.Combine(p!,"7z.dll")))
            .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("7-Zip 26.06 x64 DLL missing");
        using var pin=File.Open(dll,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var pe=new System.Reflection.PortableExecutable.PEReader(pin,System.Reflection.PortableExecutable.PEStreamOptions.LeaveOpen);
        if(pe.PEHeaders.CoffHeader.Machine!=System.Reflection.PortableExecutable.Machine.Amd64)
            throw new BadImageFormatException("x64 required");
        pin.Position=0;
        string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pin));
        if(digest!="500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E")throw new Exception("Unverified DLL");
        using var items=new Items(files,gate);
        using var sink=new Target(target,gate);
        nint lib=LoadLibraryExW(dll,0,0x900),archive=0,props=0,callback=0,output=0;
        if(lib==0)throw new System.ComponentModel.Win32Exception();
        try {
            var path=new System.Text.StringBuilder(512);
            if(GetModuleFileNameW(lib,path,512)==0 || !path.ToString().Equals(dll,StringComparison.OrdinalIgnoreCase)
                || System.Diagnostics.FileVersionInfo.GetVersionInfo(path.ToString()).FileVersion!="26.06")throw new Exception("DLL mismatch");
            Console.Error.WriteLine($"loaded {path} 26.06 SHA256={digest}");
            var create=(delegate* unmanaged[Stdcall]<Guid*,Guid*,nint*,int>)NativeLibrary.GetExport(lib,"CreateObject");
            Guid cls=new("23170F69-40C1-278A-1000-000110"+(format=="zip"?"01":"07")+"0000");
            Guid iid=new("23170F69-40C1-278A-0000-000600A00000");

            Marshal.ThrowExceptionForHR(create(&cls,&iid,&archive));
            Guid set=new("23170F69-40C1-278A-0000-000600030000");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(archive,in set,out props));
            var configure=(delegate* unmanaged[Stdcall]<nint,char**,byte*,uint,int>)(*(nint**)props)[3];
            fixed(char* threads="mt",level="x") {
                char** keys=stackalloc char*[2]{threads,level};
                byte* values=stackalloc byte[48];
                new Span<byte>(values,48).Clear();
                values[0]=values[24]=19;
                values[8]=(byte)mt;
                values[32]=(byte)gate.Level;
                Marshal.ThrowExceptionForHR(mt==0?configure(props,keys+1,values+24,1):configure(props,keys,values,2));
            }
            callback=Marshal.GetComInterfaceForObject(items,typeof(Update));
            output=Marshal.GetComInterfaceForObject(sink,typeof(Output));
            var update=(delegate* unmanaged[Stdcall]<nint,nint,uint,nint,int>)(*(nint**)archive)[3];
            lock(gate.Sync)gate.Send(1,"loaded",gate.Total);

            try {return update(archive,output,(uint)files.Length,callback);}
            finally {lock(gate.Sync){gate.Final=true;Monitor.PulseAll(gate.Sync);}}
        }finally {
            if(props!=0) Marshal.Release(props);
            bool outstanding=archive!=0 && Marshal.Release(archive)!=0;
            if(callback!=0) Marshal.Release(callback);
            if(output!=0) Marshal.Release(output);
            GC.KeepAlive(items);GC.KeepAlive(sink);
            if(outstanding)throw new IOException("Outstanding native archive references");
            NativeLibrary.Free(lib);
        }
    }
}
