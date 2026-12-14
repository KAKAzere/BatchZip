namespace BatchZip.Core;

public enum ControlResult { Confirmed, Rejected, Exited, Unknown }
public enum Stage { Waiting, Running, Pausing, Paused, Resuming, Finalizing, Completed, Warning, Failed, Cancelled, Unresolved }
public record Execution(int Code, bool Terminated, string? Archive, string Details, bool Settled = true);
public record Result(Guid Id, Stage State, Execution Facts);
public interface IRunner
{
    Task<Execution> Execute(string source, Action<int> progress, CancellationToken stop);
    ControlResult Control(bool pause) => ControlResult.Rejected;
    Task<ControlResult> ControlAsync(bool pause) => Task.FromResult(Control(pause));
}

// One caller context serializes commands. Process events only carry observations.
public sealed class Session(IRunner runner)
{
    public sealed class Entry(string source)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Source { get; } = source;
        public Stage State { get; internal set; }
        public int Percent { get; internal set; }
    }

    readonly List<Entry> queue = [];
    CancellationTokenSource? stop;
    public IReadOnlyList<Entry> Queue => queue.AsReadOnly();
    public Entry? Active { get; private set; }
    public bool Busy => stop != null;
    public event Action? Changed;

    public Entry Add(string source)
    {
        if (Busy) throw new InvalidOperationException();
        var entry = new Entry(source);
        queue.Add(entry);
        return entry;
    }

    public void Move(int from, int to)
    {
        if (Busy || (uint)to >= queue.Count) throw new InvalidOperationException();
        var entry = queue[from];
        queue.RemoveAt(from);
        queue.Insert(to, entry);
    }

    public void Cancel() => stop?.Cancel();

    public bool Pause(bool value) => ChangeControl(value,false).GetAwaiter().GetResult();
    public Task<bool> PauseAsync(bool value) => ChangeControl(value,true);

    async Task<bool> ChangeControl(bool value,bool asynchronous)
    {
        if (Active is not { } entry || stop?.IsCancellationRequested != false ||
            entry.State != (value ? Stage.Running : Stage.Paused)) return false;
        var sessionRequest=stop;
        var previous=entry.State;
        entry.State=value ? Stage.Pausing : Stage.Resuming;
        Changed?.Invoke();
        var outcome=asynchronous ? await runner.ControlAsync(value) : runner.Control(value);
        if (stop != sessionRequest || stop?.IsCancellationRequested!=false || Active != entry || entry.State != (value ? Stage.Pausing : Stage.Resuming)) return false;
        entry.State=outcome switch
        {
            ControlResult.Confirmed => value ? Stage.Paused : Stage.Running,
            ControlResult.Rejected => previous,
            _ => Stage.Finalizing
        };
        Changed?.Invoke();
        return outcome==ControlResult.Confirmed;
    }

    public async Task<IReadOnlyList<Result>> Run()
    {
        if (Busy || queue.Any(e => e.State == Stage.Unresolved)) throw new InvalidOperationException();
        using var request = new CancellationTokenSource();
        stop = request;
        var results = new List<Result>();
        try
        {
            foreach (var entry in queue.Where(e => e.State is Stage.Waiting or Stage.Failed or Stage.Cancelled))
            {
                if (request.IsCancellationRequested) break;
                Active = entry;
                entry.State = Stage.Running;
                entry.Percent = 0;
                Changed?.Invoke();
                var progress = new Progress<int>(p =>
                {
                    if (stop != request || Active != entry || entry.State is not (Stage.Running or Stage.Paused)) return;
                    entry.Percent = p;
                    Changed?.Invoke();
                });
                Execution facts;
                try { facts = await runner.Execute(entry.Source, ((IProgress<int>)progress).Report, request.Token); }
                catch (Exception ex) { facts = new(-1, false, null, ex.Message, false); }
                entry.State = !facts.Settled ? Stage.Unresolved :
                    facts.Terminated && request.IsCancellationRequested ? Stage.Cancelled :
                    facts.Code switch { 0 => Stage.Completed, 1 => Stage.Warning, _ => Stage.Failed };
                entry.Percent = entry.State is Stage.Completed or Stage.Warning ? 100 : 0;
                results.Add(new(entry.Id, entry.State, facts));
                Active = null;
                Changed?.Invoke();
                if (!facts.Settled) break;
            }
            return results.AsReadOnly();
        }
        finally { Active = null; stop = null; }
    }
}
