using Microsoft.UI.Xaml;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace BatchZip.App;

public partial class App : Application
{
    MainWindow? window;
    public App() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window=new MainWindow();
        window.Activate();
        window.Mark("activated");
    }
}

public sealed partial class MainWindow : Window
{
    readonly string root=Path.Combine(AppContext.BaseDirectory,"Phase1",Guid.NewGuid().ToString("N"));
    readonly Core.Session session;
    readonly bool trace=Environment.GetCommandLineArgs().Contains("--trace-host");
    void Trace(string value)
    {
        if (trace) File.AppendAllText("window.log",$"{Stopwatch.GetTimestamp()} {value}\n");
    }
    bool closeAfter;
    bool asking;
    readonly bool benchmark=Environment.GetCommandLineArgs().Contains("--bench");
    public void Mark(string name)
    {
        if (benchmark) File.AppendAllText(Path.Combine(Environment.CurrentDirectory,"events.txt"),$"{name} {Stopwatch.GetTimestamp()}\n");
    }
    public MainWindow()
    {
        InitializeComponent();
        session=new(new Infrastructure.HostRunner(root));
        session.Changed+=()=>{
            if(session.Active is not {} entry)return;
            if(State.Text!=entry.State.ToString())
            {
                State.Text=entry.State.ToString();
                Trace(State.Text);
                if(trace && entry.State==Core.Stage.Pausing)
                    CompositionTarget.Rendering+=PauseFrame;
            }
            if(trace && Bar.Value==0 && entry.Percent>0)Trace("first-progress");
            Bar.Value=entry.Percent;
        };
        AppWindow.Closing+=async (_,e)=>{
            if (!session.Busy && closeAfter) return;
            if (!session.Busy && !session.Queue.Any(t=>t.State==Core.Stage.Unresolved)) return;
            e.Cancel=true;
            if (asking) return;
            if (!session.Busy)
            {
                asking=true;
                var warning=new Microsoft.UI.Xaml.Controls.ContentDialog { XamlRoot=Content.XamlRoot,Title="Teardown unresolved",Content=Details.Text,CloseButtonText="Stay",PrimaryButtonText="Exit without cleanup" };
                var answer=await warning.ShowAsync();
                asking=false;
                if (answer==Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary) { closeAfter=true; Close(); }
                else State.Text="Unresolved teardown. Check retained files before closing.";
                return;
            }
            asking=true;
            var dialog=new Microsoft.UI.Xaml.Controls.ContentDialog { XamlRoot=Content.XamlRoot,Title="Stop compression and exit?",PrimaryButtonText="Yes",CloseButtonText="No" };
            var choice=await dialog.ShowAsync();
            asking=false;
            if (choice==Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                if (session.Busy)
                {
                    closeAfter=true;
                    session.Cancel();
                }
                else Close();
            }
        };
        CompositionTarget.Rendering+=FirstRender;
    }

    void PauseFrame(object? sender,object args)
    {
        CompositionTarget.Rendering-=PauseFrame;
        Trace("frame-"+State.Text);
    }

    async void FirstRender(object? sender,object args)
    {
        CompositionTarget.Rendering-=FirstRender;
        Trace("render");
        Mark("render");
        await Task.Yield();
        DispatcherQueue.TryEnqueue(()=>{
            Mark("ready");
            Mark(Environment.Version.ToString());
            if (benchmark) _=FinishBenchmark();
        });
    }

    async Task FinishBenchmark()
    {
        using var self=Process.GetCurrentProcess();
        var modules=self.Modules.Cast<ProcessModule>().Where(m=>m.ModuleName is "coreclr.dll" or "Microsoft.UI.Xaml.dll").Select(m=>m.FileName);
        File.WriteAllLines("modules.txt",modules);
        await Task.Delay(400);
        self.Refresh();
        var cpu=self.TotalProcessorTime;
        var timer=Stopwatch.StartNew();
        await Task.Delay(1000);
        self.Refresh();
        File.WriteAllText("idle.txt",FormattableString.Invariant($"{(self.TotalProcessorTime-cpu).TotalMilliseconds/timer.Elapsed.TotalMilliseconds*100} {self.PrivateMemorySize64} {self.WorkingSet64} {self.Threads.Count} {self.HandleCount}"));
        Mark("closing");
        Close();
    }

    async void Start(object sender,RoutedEventArgs args)
    {
        if (session.Busy || session.Queue.Any(t=>t.State==Core.Stage.Unresolved)) return;
        Directory.CreateDirectory(root);
        Details.Text="";
        var source=Path.Combine(root,"Test file.bin");
        if (!File.Exists(source))
        {
            using var file=File.Create(source);
            file.SetLength(256L<<20);
        }
        if (!session.Queue.Any(t=>t.State is Core.Stage.Cancelled or Core.Stage.Failed)) session.Add(source);
        var result=(await session.Run()).Last();
        State.Text=result.State.ToString();
        Trace(State.Text);
        Bar.Value=session.Queue.Last().Percent;
        Details.Text=result.Facts.Details;
        if (!result.Facts.Settled) closeAfter=false;
        if (closeAfter) Close();
    }
    async Task Command(bool pause)
    {
        if (session.Active is not {} entry || entry.State!=(pause?Core.Stage.Running:Core.Stage.Paused)) return;
        Trace(pause?"pause-request":"resume-request");
        Details.Text="";
        var control=session.PauseAsync(pause);
        if(await Task.WhenAny(control,Task.Delay(1000))!=control && session.Active==entry && !control.IsCompleted)
        {
            Details.Text=pause?"Pause unconfirmed":"Resume unconfirmed";
            Trace(Details.Text);
        }
        bool confirmed=await control;
        if(session.Active==entry)
            Details.Text=confirmed?"":pause?"Pause unconfirmed":"Resume unconfirmed";
    }
    async void Pause(object sender,RoutedEventArgs args) => await Command(true);
    async void Resume(object sender,RoutedEventArgs args) => await Command(false);
    void Cancel(object sender,RoutedEventArgs args) => session.Cancel();
}
