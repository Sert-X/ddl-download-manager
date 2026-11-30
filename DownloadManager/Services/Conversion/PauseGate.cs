using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DownloadManager.Services.Conversion;

/// <summary>
/// Pausa di una conversione: ffmpeg viene sospeso (riparte dallo stesso punto) e i trasferimenti SFTP
/// si fermano tra un blocco e l'altro. Chi lavora chiede <see cref="WaitAsync"/> / <see cref="Wait"/>
/// prima di continuare.
/// </summary>
public sealed class PauseGate
{
    private readonly object _lock = new();
    private TaskCompletionSource _resumed = Done();
    private bool _paused;

    public bool IsPaused { get { lock (_lock) return _paused; } }

    /// <summary>Cambio di stato (true = in pausa). Può arrivare da qualsiasi thread.</summary>
    public event Action<bool>? Changed;

    public void Pause()
    {
        lock (_lock)
        {
            if (_paused) return;
            _paused = true;
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Changed?.Invoke(true);
    }

    public void Resume()
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            if (!_paused) return;
            _paused = false;
            tcs = _resumed;
        }
        tcs.TrySetResult();
        Changed?.Invoke(false);
    }

    public Task WaitAsync(CancellationToken ct)
    {
        Task t;
        lock (_lock) t = _resumed.Task;
        return t.IsCompleted ? Task.CompletedTask : t.WaitAsync(ct);
    }

    /// <summary>Attesa bloccante (per gli stream dei trasferimenti, che sono sincroni).</summary>
    public void Wait(CancellationToken ct)
    {
        if (!IsPaused) return;
        try { WaitAsync(ct).Wait(ct); }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException oce) { throw oce; }
    }

    private static TaskCompletionSource Done()
    {
        var t = new TaskCompletionSource();
        t.SetResult();
        return t;
    }
}

/// <summary>Sospende e riprende un processo (ffmpeg) senza chiuderlo.</summary>
internal static class ProcessSuspender
{
    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr handle);
    [DllImport("ntdll.dll")] private static extern int NtResumeProcess(IntPtr handle);

    public static void Suspend(Process p)
    {
        try { if (!p.HasExited) NtSuspendProcess(p.Handle); } catch { }
    }

    public static void Resume(Process p)
    {
        try { if (!p.HasExited) NtResumeProcess(p.Handle); } catch { }
    }
}
