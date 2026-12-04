using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
namespace fast {
 internal static partial class NodeContentSources {
  internal sealed class CatalogChangedException : InvalidOperationException { internal CatalogChangedException() : base("CONTENT_CATALOG_CHANGED") {} }
  private static long diagnosticSequence;
  /// <summary>Records bounded registry metadata only for explicitly enabled timing diagnostics.</summary>
  private static void TraceRegistry(string action,long version=0,int incoming=0,int removed=0) {
   if(!AppUpdates.DiagnosticTimingEnabled)return;
   try {
    string message;
    lock(Gate)message="CONTENT-REGISTRY seq="+Interlocked.Increment(ref diagnosticSequence)+";startup="+TaskThread.ContentStartupId+
      ";event="+action+";version="+version+";incoming="+incoming+";removed="+removed+
      ";sources="+Sources.Values.Count(x=>!x.Withdrawn)+";items="+Sources.Values.Sum(x=>x.Items.Count)+";pending="+Pending.Count;
    // Capture only bounded metadata under the registry lock; never perform log I/O in publication.
    ThreadPool.QueueUserWorkItem(_=>{try{Log.log.Info(message);}catch{}});
   }catch{}
  }
  private static readonly SemaphoreSlim BuildSlot = new SemaphoreSlim(1,1);
  private sealed class Reservation { internal string Session,Generation,Hash; internal long Version; }
  private static readonly Dictionary<string,Reservation> Reservations = new Dictionary<string,Reservation>(StringComparer.Ordinal);
  private static readonly Dictionary<string,PendingContent> Pending = new Dictionary<string,PendingContent>(StringComparer.Ordinal);
  private static int diagnosticAdmitted, diagnosticCompleted, diagnosticFailed, diagnosticUnchanged, diagnosticRebuilds;
  internal sealed class DiagnosticSnapshot {
   internal readonly int Admitted, Pending, Completed, Failed, Unchanged, Rebuilds;
   internal DiagnosticSnapshot(int admitted,int pending,int completed,int failed,int unchanged,int rebuilds) {
    Admitted=admitted;Pending=pending;Completed=completed;Failed=failed;Unchanged=unchanged;Rebuilds=rebuilds;
   }
  }
  /// <summary>Captures bounded process-local registration counts without provider or content data.</summary>
  internal static DiagnosticSnapshot GetDiagnosticSnapshot() {
   lock(Gate)return new DiagnosticSnapshot(diagnosticAdmitted,Pending.Count,diagnosticCompleted,diagnosticFailed,diagnosticUnchanged,diagnosticRebuilds);
  }
  /// <summary>Records one terminal registration outcome while holding the registry lock.</summary>
  private static void RecordDiagnosticOutcomeLocked(PendingContent value,bool succeeded) {
   if(value.DiagnosticOutcomeRecorded)return;
   value.DiagnosticOutcomeRecorded=true;
   if(!AppUpdates.DiagnosticTimingEnabled)return;
   if(succeeded) {
    diagnosticCompleted=IncrementDiagnostic(diagnosticCompleted);
    if(value.DiagnosticRebuilt)diagnosticRebuilds=IncrementDiagnostic(diagnosticRebuilds);
    else diagnosticUnchanged=IncrementDiagnostic(diagnosticUnchanged);
   } else diagnosticFailed=IncrementDiagnostic(diagnosticFailed);
   if(!succeeded&&value.DiagnosticRebuilt)diagnosticRebuilds=IncrementDiagnostic(diagnosticRebuilds);
  }
  /// <summary>Increments one diagnostic counter without allowing integer overflow.</summary>
  private static int IncrementDiagnostic(int value) {
   return value==int.MaxValue?value:value+1;
  }
  /// <summary>Reports admitted content work whose atomic publication or failure has not completed.</summary>
  internal static bool HasPendingRegistrations {
   get { lock (Gate) return Pending.Count != 0; }
  }
  internal sealed class PendingContent {
   internal string Key,Session,Generation,Body; internal long Version; internal int Started; internal bool DiagnosticOutcomeRecorded,DiagnosticRebuilt;
   internal readonly CancellationTokenSource Cancellation=new CancellationTokenSource();
   internal readonly TaskCompletionSource<JObject> Completion=new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
  }
  private sealed class BuildLease : IDisposable {public void Dispose(){BuildSlot.Release();}}
  private static IDisposable AcquireBuild(CancellationToken cancellation) {BuildSlot.Wait(cancellation);return new BuildLease();}
  internal static PendingContent Reserve(JObject body) {
   var key=Text(body,"scriptId",36)+"\n"+Text(body,"sourceId",128);var session=Text(body,"session",8192);var generation=Text(body,"generation",128);
   Check(body["version"]?.Type==JTokenType.Integer);var version=(long)body["version"];Check(version>0&&version<=9007199254740991L);
   var bytes=body.ToString(Formatting.None);
   string hash;using(var sha=System.Security.Cryptography.SHA256.Create())hash=Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(bytes)));
   PendingContent obsolete=null,value;
   lock(Gate) {
    Check(!HexoRollbackBlocked || !IsHexoProvider((string)body["scriptId"]));
    if(Reservations.TryGetValue(key,out var admitted)) {
     Check(admitted.Session==session&&admitted.Generation==generation&&version>=admitted.Version);
     if(version==admitted.Version)Check(hash==admitted.Hash);
    } else Check(Reservations.Count<4096);
    Check(Pending.Values.Where(x=>x.Key!=key).Sum(x=>System.Text.Encoding.UTF8.GetByteCount(x.Body))+System.Text.Encoding.UTF8.GetByteCount(bytes)<=32*1024*1024);
    if(Pending.TryGetValue(key,out var current)) {
     Check(current.Session==session&&current.Generation==generation&&version>=current.Version);
     if(version==current.Version) {Check(bytes==current.Body);return current;}
     obsolete=current;
    } else Check(Pending.Count<32);
    Reservations[key]=new Reservation {Session=session,Generation=generation,Version=version,Hash=hash};
    value=new PendingContent {Key=key,Session=session,Generation=generation,Version=version,Body=bytes};Pending[key]=value;
    if(AppUpdates.DiagnosticTimingEnabled)diagnosticAdmitted=IncrementDiagnostic(diagnosticAdmitted);
   }
   TraceRegistry("reserve",value.Version,(body["items"] as JArray)?.Count??0);
   obsolete?.Cancellation.Cancel();
   return value;
  }
  internal static JObject Run(PendingContent value,JObject body,bool hexo,Func<Func<JObject>,JObject> guard,CancellationToken requestCancellation) {
   if(Interlocked.CompareExchange(ref value.Started,1,0)==0) {
    try { using(requestCancellation.Register(()=>value.Cancellation.Cancel())) {
      value.Cancellation.Token.ThrowIfCancellationRequested();
      var result=Replace(body,hexo,publish=>guard(()=>{
       lock(Gate) {Check(Pending.TryGetValue(value.Key,out var current)&&ReferenceEquals(current,value));}
       return publish();
      }),value.Cancellation.Token,value);
      lock(Gate)RecordDiagnosticOutcomeLocked(value,true);
      value.Completion.TrySetResult(result);
    }} catch(Exception error) {lock(Gate)RecordDiagnosticOutcomeLocked(value,false);value.Completion.TrySetException(error);}
    finally {
     lock(Gate)if(Pending.TryGetValue(value.Key,out var current)&&ReferenceEquals(current,value))Pending.Remove(value.Key);
     TaskThread.RequestStartupHealthConfirmation();
    }
   }
   return value.Completion.Task.GetAwaiter().GetResult();
  }
  private static void CancelPending(string session) {
   PendingContent[] values;
   lock(Gate) {foreach(var key in Reservations.Where(x=>session==null||x.Value.Session==session).Select(x=>x.Key).ToArray())Reservations.Remove(key);values=Pending.Values.Where(x=>session==null||x.Session==session).ToArray();foreach(var value in values){RecordDiagnosticOutcomeLocked(value,false);Pending.Remove(value.Key);}}
   foreach(var value in values)value.Cancellation.Cancel();
  }
 }
}
