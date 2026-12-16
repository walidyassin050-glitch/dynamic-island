using System;
using System.Collections.Concurrent;
using System.Threading;

namespace MyDynamicIsland
{
    // The audio pump guard. Every call into Windows audio (and IP Helper,
    // and other processes' module info) is a synchronous cross-process
    // COM RPC. On a healthy machine it returns in a millisecond; during a
    // Bluetooth re-handshake, a VoIP app holding the device, or a driver
    // mid-reinstall — or simply an audiosrv working through another app's
    // request — it can take SECONDS. When that happens on a WinForms timer
    // or inside a paint frame, the UI message pump itself is what stalls:
    // the island freezes mid-click, mouse events queue up unhandled, and
    // windows decides the app is not responding.
    //
    // This worker is the single thread all of those calls run on. UI code
    // hands work here and receives results via BeginInvoke. The pump never
    // waits on COM, and COM never waits on the pump.
    //
    // The thread is MTA (the .NET default): WASAPI endpoint objects live in
    // the audio service process and are free-threaded, so calls made here
    // execute on the calling thread itself — no apartment hopping back into
    // the UI STA — and no message pump is needed on this thread because
    // event callbacks (volume notifications) arrive on COM's own RPC pool.
    internal static class ComWorker
    {
        static readonly BlockingCollection<Action> Queue = new();
        static Thread? thread;
        static readonly object InitGate = new();

        // Fire-and-forget. Safe from any thread, including the pump.
        public static void Post(Action work)
        {
            if (work == null) return;
            lock (InitGate)
            {
                if (thread is not { IsAlive: true })
                {
                    thread = new Thread(Loop) { IsBackground = true, Name = "MDI-audio" };
                    thread.Start();
                }
            }
            try { Queue.Add(work); } catch { }
        }

        // Closing: run whatever was queued (device teardown, capture stop),
        // then let the thread retire. The thread itself is a background
        // thread — process exit can't be held hostage by it.
        public static void Shutdown()
        {
            try { Queue.CompleteAdding(); } catch { }
        }

        static void Loop()
        {
            try
            {
                foreach (var work in Queue.GetConsumingEnumerable())
                {
                    try { work(); }
                    catch { }   // one poison call must never kill the worker
                }
            }
            catch { }
        }
    }
}
