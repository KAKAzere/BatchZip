using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BatchZip.Infrastructure;

// One atomic directory reservation per writer. Never adopt an existing directory.
// An open identity handle prevents reuse of the original file ID during finalization.
internal sealed class ArchiveStage : IDisposable
{
    const string Kernel = "kernel32.dll";
    [DllImport(Kernel, CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CreateDirectoryW(string path, nint attributes);
    [DllImport(Kernel, CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport(Kernel, SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,byte[] data,int size);
    [DllImport(Kernel, SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int kind,byte[] data,int size);

    readonly SafeFileHandle directory;
    SafeFileHandle? identity;
    public string PathName { get; }
    public string? Published { get; private set; }

    public ArchiveStage(string folder, string format, Guid? initial = null)
    {
        string path;
        while (true)
        {
            path=Path.Combine(folder,$".batchzip-{initial ?? Guid.NewGuid():N}");
            initial=null;
            if (CreateDirectoryW(path,0)) break;
            int error=Marshal.GetLastWin32Error();
            if (error!=183) throw new Win32Exception(error);
        }
        directory=Open(path,0x10000,3,0x02200000);
        PathName=Path.Combine(path,"payload."+format);
    }

    static SafeFileHandle Open(string path,uint access,uint share,uint flags)
    {
        var handle=CreateFileW(path,access,share,0,3,flags,0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(),path+" "+new Win32Exception().Message);
        return handle;
    }

    public void Observe()
    {
        if (identity!=null) return;
        try { identity=Open(PathName,0,7,0x00200000); }
        catch (Win32Exception ex) when (ex.NativeErrorCode==2) { }
    }

    static byte[] StandardInfo(SafeFileHandle file)
    {
        var data=new byte[24];
        if (!GetFileInformationByHandleEx(file,1,data,data.Length)) throw new Win32Exception();
        return data;
    }

    internal static long CurrentLength(string path)
    {
        using var handle=Open(path,0,7,0x00200000);
        return BitConverter.ToInt64(StandardInfo(handle),8);
    }

    static byte[] FileId(SafeFileHandle file)
    {
        var data=new byte[24]; // FileIdInfo includes volume serial and 128-bit file ID
        if (!GetFileInformationByHandleEx(file,18,data,data.Length)) throw new Win32Exception();
        return data;
    }

    public string? Finish(string destination,string name,string format,bool publish)
    {
        if (identity==null)
        {
            if (publish || File.Exists(PathName)) throw new IOException("Unconfirmed staging identity");
            RemoveEmptyDirectory();
            return null;
        }
        string? result=null;
        using (var file=Open(PathName,0x10000,1,0x00200000))
        {
            if (!FileId(identity).SequenceEqual(FileId(file))) throw new IOException("Staging file replaced");
            var attributes=new byte[8];
            if (!GetFileInformationByHandleEx(file,9,attributes,attributes.Length)) throw new Win32Exception();
            if ((BitConverter.ToUInt32(attributes)&0x400)!=0 || BitConverter.ToUInt32(StandardInfo(file),16)!=1)
                throw new IOException("Ambiguous staging link");
            if (!publish) MarkDeleted(file);
            else
            {
                for (int suffix=1;;suffix++)
                {
                    result=Path.Combine(destination,name+(suffix==1?"":$" ({suffix})")+"."+format);
                    byte[] path=Encoding.Unicode.GetBytes(result);
                    // FILE_RENAME_INFO on x64. ReplaceIfExists and RootDirectory remain zero.
                    byte[] info=new byte[20+path.Length+2];
                    BitConverter.GetBytes(path.Length).CopyTo(info,16);
                    path.CopyTo(info,20);
                    if (SetFileInformationByHandle(file,3,info,info.Length))
                    {
                        Published=result;
                        break;
                    }
                    int error=Marshal.GetLastWin32Error();
                    if (error is not (80 or 183)) throw new Win32Exception(error);
                }
            }
        }
        identity.Dispose();
        identity=null;
        RemoveEmptyDirectory();
        return result;
    }

    static void MarkDeleted(SafeFileHandle handle)
    {
        if (!SetFileInformationByHandle(handle,4,[1,0,0,0],4)) throw new Win32Exception();
    }
    void RemoveEmptyDirectory() => MarkDeleted(directory);

    public void Dispose()
    {
        identity?.Dispose();
        directory.Dispose();
    }
}
