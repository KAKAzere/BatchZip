using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BatchZip.Infrastructure;

// x64 only. The job and explicit standard handles are supplied atomically at creation.
public sealed class OwnedProcess : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X,Y,Width,Height,Cols,Rows,Fill,Flags;
        public short Show,ReservedSize;
        public nint ReservedData, Input, Output, Error, Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Info { public nint Process, Thread; public int Pid, Tid; }
    const string Kernel = "kernel32.dll";
    [DllImport(Kernel, SetLastError=true)] static extern SafeFileHandle CreateJobObjectW(nint security,nint name);
    [DllImport(Kernel, SetLastError=true)] static extern bool SetInformationJobObject(SafeFileHandle job,int type,byte[] data,int size);
    [DllImport(Kernel, SetLastError=true)] static extern bool InitializeProcThreadAttributeList(nint list,int count,int flags,ref nuint size);
    [DllImport(Kernel, SetLastError=true)] static extern bool UpdateProcThreadAttribute(nint list,int flags,nuint key,nint value,nuint size,nint previous,nint result);
    [DllImport(Kernel)] static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport(Kernel, SetLastError=true,CharSet=CharSet.Unicode)] static extern bool CreateProcessW(string exe,StringBuilder command,nint ps,nint ts,bool inherit,int flags,nint env,string cwd,ref Startup start,out Info info);
    [DllImport(Kernel, SetLastError=true)] static extern bool IsProcessInJob(SafeFileHandle child,SafeFileHandle job,out bool member);
    [DllImport(Kernel, SetLastError=true)] static extern bool TerminateJobObject(SafeFileHandle job,uint code);
    [DllImport(Kernel)] static extern SafeFileHandle OpenThread(int access,bool inherit,int id);
    [DllImport(Kernel)] static extern int GetProcessIdOfThread(SafeFileHandle thread);
    [DllImport(Kernel)] static extern uint SuspendThread(SafeFileHandle thread);
    [DllImport(Kernel)] static extern uint ResumeThread(SafeFileHandle thread);

    readonly SafeFileHandle job = CreateJobObjectW(0,0);
    readonly Dictionary<int,SafeFileHandle> suspended = [];
    internal Func<string,int,bool>? Fault { get; set; }
    internal bool ControlLost { get; private set; }
    internal string? ControlError { get; private set; }
    internal static int ActiveJobs;
    bool counted;
    bool disposed;
    public AnonymousPipeServerStream Output { get; } = new(PipeDirection.In, HandleInheritability.Inheritable);
    internal AnonymousPipeServerStream? Input { get; private set; }
    internal AnonymousPipeServerStream? Error { get; private set; }
    public Process Child { get; private set; } = null!;
    static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    // All values are validated filesystem paths or controlled switches, never shell syntax.
    static string Quote(string value)
    {
        if (value.Contains('"') || value.Contains('\0')) throw new ArgumentException("Invalid argument");
        return "\"" + value + new string('\\',value.Length-value.TrimEnd('\\').Length) + "\"";
    }

    public OwnedProcess(string exe,string[] args,string cwd,bool invalidJob=false, SafeFileHandle? archive=null)
    {
        try
        {
            if (IntPtr.Size != 8 || job.IsInvalid) throw new InvalidOperationException("x64 job required");
            var limits = new byte[144]; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, x64
            BitConverter.GetBytes(0x2000).CopyTo(limits,16);
            Check(SetInformationJobObject(job,9,limits,limits.Length));
            Input = new(PipeDirection.Out,HandleInheritability.Inheritable);
            if (archive!=null) Error=new(PipeDirection.In,HandleInheritability.Inheritable);
            nuint size=0;
            InitializeProcThreadAttributeList(0,2,0,ref size);
            var list=Marshal.AllocHGlobal((int)size);
            var handles=Marshal.AllocHGlobal(40);
            bool initialized=false;
            try
            {
                Check(InitializeProcThreadAttributeList(list,2,0,ref size));
                initialized=true;
                var start=new Startup { Size=Marshal.SizeOf<Startup>(), Flags=0x100, Attributes=list,
                    Input=Input.ClientSafePipeHandle.DangerousGetHandle(), Output=Output.ClientSafePipeHandle.DangerousGetHandle() };
                start.Error=Error?.ClientSafePipeHandle.DangerousGetHandle() ?? start.Output;
                if (archive!=null)
                {
                    Marshal.WriteIntPtr(handles,24,start.Error);
                    Marshal.WriteIntPtr(handles,32,archive.DangerousGetHandle());
                }
                Marshal.WriteIntPtr(handles,invalidJob ? 0 : job.DangerousGetHandle());
                Marshal.WriteIntPtr(handles,8,start.Input);
                Marshal.WriteIntPtr(handles,16,start.Output);
                Check(UpdateProcThreadAttribute(list,0,0x2000D,handles,8,0,0));
                Check(UpdateProcThreadAttribute(list,0,0x20002,handles+8,archive==null ? 16u : 32u,0,0));
                var command=new StringBuilder(string.Join(" ",args.Prepend(exe).Select(Quote)));
                Check(CreateProcessW(exe,command,0,0,true,0x08080000,0,cwd,ref start,out var info));
                using var process=new SafeFileHandle(info.Process,true);
                using var thread=new SafeFileHandle(info.Thread,true);
                Check(IsProcessInJob(process,job,out bool member));
                if (!member) throw new InvalidOperationException("Missing job membership");
                Child=Process.GetProcessById(info.Pid);
                _=Child.Handle;
                Interlocked.Increment(ref ActiveJobs);
                counted=true;

            }
            finally
            {
                Input.DisposeLocalCopyOfClientHandle();
                Error?.DisposeLocalCopyOfClientHandle();
                if (archive==null) Input.Dispose();
                Output.DisposeLocalCopyOfClientHandle();
                if (initialized) DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
                Marshal.FreeHGlobal(handles);
            }
        }
        catch { Dispose(); throw; }
    }

    public bool Terminate() => !Child.HasExited && TerminateJobObject(job,0xB17);
    internal bool PauseIntact()
    {
        if (Child.HasExited || suspended.Count==0) return false;
        Child.Refresh();
        return Child.Threads.Count==suspended.Count && Child.Threads.Cast<ProcessThread>().All(t =>
            suspended.ContainsKey(t.Id) && t.ThreadState==System.Diagnostics.ThreadState.Wait &&
            t.WaitReason==ThreadWaitReason.Suspended);
    }

    internal void VerifyPause()
    {
        if (suspended.Count==0 || ControlLost || Child.HasExited) return;
        if (PauseIntact() || Child.HasExited) return;
        ControlError="Paused thread set no longer confirmed. Stopping owned job.";
        ControlLost=true;
        Terminate();
    }

    public bool SetPaused(bool pause)
    {
        if (Child.HasExited || ControlLost) return false;
        if (!pause) return Resume();
        if (suspended.Count!=0) return false;
        ControlError=null;
        try
        {
            Child.Refresh();
            var ids=Child.Threads.Cast<ProcessThread>().Select(t=>t.Id).ToArray();
            foreach (int id in ids)
            {
                if (Fault?.Invoke("suspend",suspended.Count)==true)
                    throw new IOException("Injected suspend failure");
                var handle=OpenThread(0x802,false,id);
                if (handle.IsInvalid || GetProcessIdOfThread(handle)!=Child.Id || Child.HasExited)
                {
                    handle.Dispose();
                    throw new InvalidOperationException("Thread no longer belongs to live child");
                }
                uint previous=SuspendThread(handle);
                if (previous==uint.MaxValue)
                {
                    handle.Dispose();
                    throw new InvalidOperationException("SuspendThread failed");
                }
                else suspended.Add(id,handle);
                if (previous!=0) throw new InvalidOperationException($"Unexpected suspend count {previous}");
            }
            if (SpinWait.SpinUntil(()=>Child.HasExited || PauseIntact(),250) && !Child.HasExited && PauseIntact())
                return true;
            ControlError="Thread set or wait state changed";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            ControlError=ex.Message;
        }
        Resume();
        return false;
    }

    bool Resume()
    {
        if (suspended.Count==0) return false;
        int index=0;
        foreach (var handle in suspended.Values)
        {
            if (Fault?.Invoke("resume",index++)==true || ResumeThread(handle)!=1)
                ControlLost=true;
            handle.Dispose();
        }
        suspended.Clear();
        if (ControlLost && !Child.HasExited)
        {
            ControlError="Resume count unconfirmed. Stopping owned job.";
            Terminate();
        }
        return !ControlLost && !Child.HasExited;
    }

    internal void StopJob()
    {
        if (job.IsClosed) return;
        job.Dispose();
        if (counted) Interlocked.Decrement(ref ActiveJobs);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        StopJob();
        foreach (var handle in suspended.Values) handle.Dispose();
        suspended.Clear();
        Input?.Dispose();
        Error?.Dispose();
        Output.Dispose();
        Child?.Dispose();
    }
}
