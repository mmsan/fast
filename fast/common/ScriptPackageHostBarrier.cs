using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace fast {
  /// <summary>Admission for Host source reads; acquire before session, loader or configuration locks.</summary>
  internal static class ScriptPackageHostBarrier {
    private static readonly object Gate = new object();
    private static readonly Dictionary<int, int> Readers = new Dictionary<int, int>();
    private static int writer, writeDepth, readerCount;
    private const int TimeoutMilliseconds = 30000;

    internal static IDisposable Read() => Enter(false);
    internal static IDisposable Write() => Enter(true);

    private static IDisposable Enter(bool write) {
      var thread = Thread.CurrentThread.ManagedThreadId;
      var elapsed = Stopwatch.StartNew();
      lock (Gate) {
        // A read-to-write upgrade can deadlock another reader; installers acquire Write at the outer boundary.
        if (write && writer != thread && Readers.ContainsKey(thread))
          throw new InvalidOperationException("Package installation cannot upgrade an active source read.");
        while (writer != 0 && writer != thread || write && writer != thread && readerCount != 0) {
          var remaining = TimeoutMilliseconds - (int)elapsed.ElapsedMilliseconds;
          if (ConfigurationRuntimeEffects.IsUiThread || remaining <= 0)
            throw new InvalidOperationException("Script package installation is busy. Try again shortly.");
          Monitor.Wait(Gate, remaining);
        }
        // New readers remain admissible while a writer waits: a reader's synchronous Node RPC can
        // re-enter Host on another thread. Writer preference here would deadlock that callback.
        if (write) { writer = thread; writeDepth++; }
        else { Readers.TryGetValue(thread, out var depth); Readers[thread] = depth + 1; readerCount++; }
      }
      return new Lease(thread, write);
    }

    private sealed class Lease : IDisposable {
      private readonly int thread;
      private readonly bool write;
      private bool disposed;
      internal Lease(int thread, bool write) { this.thread = thread; this.write = write; }
      public void Dispose() {
        if (Thread.CurrentThread.ManagedThreadId != thread)
          throw new InvalidOperationException("Source admission leases must be released on their acquiring thread.");
        lock (Gate) {
          if (disposed) return;
          disposed = true;
          if (write) { if (--writeDepth == 0) writer = 0; }
          else { if (--Readers[thread] == 0) Readers.Remove(thread); readerCount--; }
          Monitor.PulseAll(Gate);
        }
      }
    }
  }
}
