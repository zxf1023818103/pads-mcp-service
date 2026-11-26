using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PadsMcp;

/// <summary>
/// Execution context passed to COM lambdas running exclusively on the dedicated STA thread.
/// </summary>
public sealed class ComStaContext
{
    public int StaThreadId { get; }
    public int CoInitHResult { get; }

    public ComStaContext(int staThreadId, int coInitHResult)
    {
        StaThreadId = staThreadId;
        CoInitHResult = coInitHResult;
    }
}

/// <summary>
/// Single-threaded COM STA dispatcher with explicit CoInitializeEx(COINIT_APARTMENTTHREADED),
/// a thread-safe FIFO message queue (ConcurrentQueue), TaskCompletionSource Futures, and a
/// Win32 MsgWaitForMultipleObjectsEx + PeekMessage COM STA message pump.
/// </summary>
public sealed class ComStaDispatcher : IDisposable
{
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint QS_ALLINPUT = 0x04FF;
    private const uint MWMO_INPUTAVAILABLE = 0x0004;
    private const uint PM_REMOVE = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(
        uint nCount, IntPtr[] pHandles, uint dwMilliseconds, uint dwWakeMask, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(
        out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    private interface IStaWorkItem
    {
        void Execute(ComStaContext ctx);
        void Cancel();
    }

    private sealed class StaWorkItem<T> : IStaWorkItem
    {
        private readonly Func<ComStaContext, T> _func;
        private readonly TaskCompletionSource<T> _tcs;
        private readonly CancellationToken _ct;

        public StaWorkItem(Func<ComStaContext, T> func, TaskCompletionSource<T> tcs, CancellationToken ct)
        {
            _func = func;
            _tcs = tcs;
            _ct = ct;
        }

        public void Execute(ComStaContext ctx)
        {
            if (_ct.IsCancellationRequested)
            {
                _tcs.TrySetCanceled(_ct);
                return;
            }
            try
            {
                T result = _func(ctx);
                _tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                _tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        public void Cancel()
        {
            _tcs.TrySetCanceled();
        }
    }

    private readonly ConcurrentQueue<IStaWorkItem> _queue = new();
    private readonly AutoResetEvent _workSignal = new(false);
    private readonly ManualResetEventSlim _readySignal = new(false);
    private readonly Thread _staThread;

    private volatile bool _stopping;
    private volatile bool _disposed;
    private int _staThreadId;
    private int _coInitHr;
    private long _completedJobs;
    private long _failedJobs;
    private ComStaContext? _context;

    public int StaThreadId => _staThreadId;
    public int CoInitHResult => _coInitHr;
    public string CoInitStatus => _coInitHr switch
    {
        0 => "S_OK (COINIT_APARTMENTTHREADED)",
        1 => "S_FALSE (Already STA initialized)",
        _ => $"0x{_coInitHr:X8}"
    };
    public int PendingQueueDepth => _queue.Count;
    public long CompletedJobs => Interlocked.Read(ref _completedJobs);
    public long FailedJobs => Interlocked.Read(ref _failedJobs);

    public ComStaDispatcher()
    {
        _staThread = new Thread(StaThreadMain)
        {
            Name = "PadsComStaWorker",
            IsBackground = true
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();

        if (!_readySignal.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("Dedicated COM STA worker thread failed to initialize within 10 seconds.");
    }

    /// <summary>
    /// Enqueues a COM work delegate onto the unique STA thread queue and returns a Task (Future)
    /// that completes asynchronously once the STA thread finishes executing the operation.
    /// </summary>
    public Task<T> InvokeAsync<T>(Func<ComStaContext, T> work, CancellationToken ct = default)
    {
        if (_disposed || _stopping)
            throw new ObjectDisposedException(nameof(ComStaDispatcher));
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        // Avoid self-deadlock if invoked directly from the STA thread itself
        if (Environment.CurrentManagedThreadId == _staThreadId && _context != null)
        {
            try { return Task.FromResult(work(_context)); }
            catch (Exception ex) { return Task.FromException<T>(ex); }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new StaWorkItem<T>(work, tcs, ct);

        CancellationTokenRegistration reg = default;
        if (ct.CanBeCanceled)
        {
            reg = ct.Register(() => tcs.TrySetCanceled(ct));
            tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        }

        _queue.Enqueue(item);
        _workSignal.Set();
        return tcs.Task;
    }

    public Task InvokeAsync(Action<ComStaContext> work, CancellationToken ct = default)
    {
        return InvokeAsync(ctx =>
        {
            work(ctx);
            return true;
        }, ct);
    }

    private void StaThreadMain()
    {
        _staThreadId = Environment.CurrentManagedThreadId;

        // Explicitly initialize COM Single-Threaded Apartment on this dedicated worker thread
        int hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
        _coInitHr = hr;
        bool shouldUninit = hr >= 0; // S_OK (0) or S_FALSE (1)

        _context = new ComStaContext(_staThreadId, _coInitHr);
        _readySignal.Set();

        var safeHandle = _workSignal.SafeWaitHandle;
        bool addedRef = false;
        try
        {
            safeHandle.DangerousAddRef(ref addedRef);
            IntPtr[] handles = { safeHandle.DangerousGetHandle() };

            while (!_stopping || !_queue.IsEmpty)
            {
                // Drain queued COM tasks strictly sequentially on the single STA thread
                while (_queue.TryDequeue(out IStaWorkItem? item))
                {
                    PumpMessages();
                    try
                    {
                        item.Execute(_context);
                        Interlocked.Increment(ref _completedJobs);
                    }
                    catch
                    {
                        Interlocked.Increment(ref _failedJobs);
                    }
                    PumpMessages();
                }

                if (_stopping) break;

                // Wait for either a new queued task OR an incoming COM/Win32 STA message
                MsgWaitForMultipleObjectsEx(1, handles, 200, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                PumpMessages();
            }
        }
        finally
        {
            if (addedRef) safeHandle.DangerousRelease();

            // Cancel any unexecuted items left during teardown
            while (_queue.TryDequeue(out IStaWorkItem? leftover))
                leftover.Cancel();

            PumpMessages();
            if (shouldUninit)
                CoUninitialize();
        }
    }

    private static void PumpMessages()
    {
        int guard = 0;
        while (guard++ < 128 && PeekMessage(out MSG msg, IntPtr.Zero, 0, 0, PM_REMOVE))
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping = true;
        try { _workSignal.Set(); } catch { }
        try { _staThread.Join(TimeSpan.FromSeconds(5)); } catch { }
        try { _workSignal.Dispose(); } catch { }
        try { _readySignal.Dispose(); } catch { }
    }
}
