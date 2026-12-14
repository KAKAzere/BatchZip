using System.ComponentModel;
using System.Runtime.InteropServices;

// Diagnostic run only. Snapshot the test host itself, and record counts by type only.
static class HandleProfile
{
    const string Kernel="kernel32.dll";
    [DllImport(Kernel)] static extern int PssCaptureSnapshot(nint process,int flags,int context,out nint snapshot);
    [DllImport(Kernel)] static extern int PssWalkMarkerCreate(nint allocator,out nint marker);
    [DllImport(Kernel)] static extern int PssWalkSnapshot(nint snapshot,int kind,nint marker,[Out] byte[] buffer,int size);
    [DllImport(Kernel)] static extern int PssWalkMarkerFree(nint marker);
    [DllImport(Kernel)] static extern int PssFreeSnapshot(nint process,nint snapshot);

    static void Check(int code)
    {
        if(code!=0) throw new Win32Exception(code);
    }

    internal static void Sample(int count,string phase)
    {
        var groups=new SortedDictionary<string,int>();
        var entry=new byte[136];
        Check(PssCaptureSnapshot(-1,0x1c,0,out var snapshot));
        try
        {
            Check(PssWalkMarkerCreate(0,out var marker));
            try
            {
                while (true)
                {
                    int status=PssWalkSnapshot(snapshot,2,marker,entry,entry.Length);
                    if (status==259) break;
                    Check(status);
                    // x64 PSS_HANDLE_ENTRY. No object names or values are persisted.
                    var length=BitConverter.ToUInt16(entry,56);
                    var pointer=BitConverter.ToInt64(entry,64);
                    string type=pointer==0 || length==0 ? "Unknown" :
                        Marshal.PtrToStringUni((nint)pointer,length/2).TrimEnd('\0');
                    groups[type]=groups.GetValueOrDefault(type)+1;
                }
            }
            finally { Check(PssWalkMarkerFree(marker)); }
        }
        finally { Check(PssFreeSnapshot(-1,snapshot)); }
        Console.WriteLine($"types {count} {phase} "+string.Join(" ",groups.Select(g=>$"{g.Key}={g.Value}")));
    }
}
