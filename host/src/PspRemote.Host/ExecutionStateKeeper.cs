using System.Runtime.InteropServices;

namespace PspRemote.Host;

/// <summary>
/// Keeps the display and the system awake while a session exists. SetThreadExecutionState
/// is per thread, so one dedicated thread owns the request.
/// </summary>
internal sealed class ExecutionStateKeeper : IDisposable
{
    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;

    private readonly AutoResetEvent _changed = new(false);
    private readonly Thread _thread;
    private volatile bool _awake;
    private volatile bool _stop;

    public ExecutionStateKeeper()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "execution-state" };
        _thread.Start();
    }

    public void SetAwake(bool awake)
    {
        _awake = awake;
        _changed.Set();
    }

    public void Dispose()
    {
        _stop = true;
        _changed.Set();
        _thread.Join();
        _changed.Dispose();
    }

    private void Run()
    {
        bool applied = false;
        while (!_stop)
        {
            _changed.WaitOne();
            bool awake = _awake && !_stop;
            if (awake == applied) continue;
            SetThreadExecutionState(awake ? EsContinuous | EsDisplayRequired | EsSystemRequired : EsContinuous);
            applied = awake;
        }
        if (applied) SetThreadExecutionState(EsContinuous);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
