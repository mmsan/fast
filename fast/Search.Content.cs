using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FastBroker;
using FastContracts;
namespace fast {
 public partial class Search {
  private long catalogRevision;
  private long searchDiagnosticSequence;
  private int lastRankedCount,lastRankedContentCount,lastVisibleContentCount;
  private bool lastQueryLicenseAllowed;
  private Newtonsoft.Json.Linq.JObject ContentDiagnosticCounts() {
   lock(gate)return new Newtonsoft.Json.Linq.JObject { ["catalogMembers"]=catalog.Count,["contentMembers"]=catalog.Count(x=>x.Command.IsContentItem),
    ["invalidContentMembers"]=catalog.Count(x=>x.Command.IsContentItem&&x.Command.isInvalid),["bindingMembers"]=bindingSnapshot.Count,
    ["contentBindings"]=bindingSnapshot.Values.Count(x=>x.IsContentItem),["membershipDirty"]=membershipDirty,["indexesDirty"]=indexesDirty,
    ["prepared"]=preparedCatalog!=null,["catalogRevision"]=catalogRevision,["contentPublication"]=contentPublication,
    ["lastRankedCount"]=lastRankedCount,["lastRankedContentCount"]=lastRankedContentCount,["lastVisibleContentCount"]=lastVisibleContentCount,["lastQueryLicenseAllowed"]=lastQueryLicenseAllowed };
  }
  private void TraceContentSearch(string reason) {
   if(!AppUpdates.DiagnosticTimingEnabled)return;
   try {string message;lock(gate) {var counts=ContentDiagnosticCounts();message="CONTENT-SEARCH seq="+Interlocked.Increment(ref searchDiagnosticSequence)+
     ";startup="+TaskThread.ContentStartupId+";event="+reason+";counts="+counts.ToString(Newtonsoft.Json.Formatting.None);}
     ThreadPool.QueueUserWorkItem(_=>{try{Log.log.Info(message);}catch{}});
   }catch{}
  }
  private long contentPublication;
  internal void InvalidateContentBindings() { lock(gate) { contentPublication++; Refresh(true); } }
  private CoreClient.PreparedCatalog preparedCatalog;
  internal bool CanRetainContentCatalog {
   get { lock(gate) return preparedCatalog!=null&&preparedCatalog.IsCurrent&&!membershipDirty&&!indexesDirty&&dirtyEntries.Count==0&&indexedLocale==Settings.Locale&&indexedRuleVersion==SearchLocaleRules.CurrentVersion; }
  }
  private void InvalidateStalePrepared() {
   lock(gate) if(preparedCatalog!=null&&!preparedCatalog.IsCurrent) {
    var retired=preparedCatalog;preparedCatalog=null;membershipDirty=indexesDirty=true;catalogRevision++;indexConfigurationRevision++;
    ThreadPool.QueueUserWorkItem(_=>{try{retired.Dispose();}catch(Exception error){Log.Error(error);}});
   }
  }
  internal sealed class ContentCandidate : IDisposable {
   internal long Revision; internal string Locale; internal int Rule;
   internal CoreClient.PreparedCatalog Prepared;
   internal HashSet<CmdBean> RemovedSet; internal CmdBean[] Removed, Planned; internal List<CmdBean> Added;
   public void Dispose() { Prepared?.Dispose(); Prepared = null; }
  }
  internal void SealContentModels(List<CmdBean> added,CancellationToken cancellation) {
   ushort batch;
   lock(gate) { addIndex=addIndex>ushort.MaxValue-10?(ushort)0:(ushort)(addIndex+1);batch=addIndex; }
   foreach(var command in added) { cancellation.ThrowIfCancellationRequested();command.addIndex=batch; }
   for(var offset=0;offset<added.Count;offset+=64) { cancellation.ThrowIfCancellationRequested();CmdBean.SealModels(added.Skip(offset).Take(64).ToArray()); }
  }
  /// <summary>Coalesces content publication with resident warmup, then resumes any deferred warm/search.</summary>
  internal Newtonsoft.Json.Linq.JObject PrepareContentRegistration(Func<Newtonsoft.Json.Linq.JObject> registration, CancellationToken cancellation) {
   cancellation.ThrowIfCancellationRequested();
   while (!Monitor.TryEnter(profileWarmGate, 100)) cancellation.ThrowIfCancellationRequested();
   try {
    cancellation.ThrowIfCancellationRequested();
    return AppUpdates.MeasureStartup("content-catalog-registration", registration);
   } finally {
    Monitor.Exit(profileWarmGate);
    if (Volatile.Read(ref profileWarmRequested) != 0) ScheduleIndexWarmup();
   }
  }

  internal ContentCandidate PrepareContentBatch(CmdBean[] removed,List<CmdBean> added,CancellationToken cancellation) {
   cancellation.ThrowIfCancellationRequested();
   var removedSet=new HashSet<CmdBean>(removed);
   var locale=Settings.Locale;var rule=SearchLocaleRules.CurrentVersion;
   Entry[] dirty; CmdBean[] commands; long revision; bool profileChanged;
   lock(gate) {
    dirty=dirtyEntries.ToArray();
    commands=catalog.Where(x=>!x.Command.isInvalid&&!x.ConfigurationDisabled&&!removedSet.Contains(x.Command)).Select(x=>x.Command).Concat(added).ToArray();
    revision=catalogRevision;
    profileChanged=indexedLocale!=locale||indexedRuleVersion!=rule;
   }
   foreach(var entry in dirty) { cancellation.ThrowIfCancellationRequested();entry.Command.SyncModelFacts(); }
   // As in SearchCore, retained members need profile derivation only after a profile change.
   // New members may have been parsed while the locale was changing, so always validate them.
   foreach(var command in profileChanged?commands:added.ToArray()) { cancellation.ThrowIfCancellationRequested();command.EnsureSearchProfile(locale,rule); }
   lock(gate) if(revision!=catalogRevision) return null;
   var config=new PinyinRequest { Action=PinyinAction.Indexes,Flag=true,HasSynonym=true,SearchLocale=locale,SearchRuleVersion=rule,WordsWithNum=F.WordsWithNum.ToArray(),Synonyms=F.synonym };
   var prepared=CoreClient.PrepareCatalog(commands.Select(x=>x.ModelToken).ToArray(),config,cancellation);
   if(prepared==null)return null;
   return new ContentCandidate { Revision=revision,Locale=locale,Rule=rule,Prepared=prepared,Removed=removed,RemovedSet=removedSet,Planned=commands,Added=added };
  }
  internal bool PublishContentBatch(ContentCandidate candidate,Action publishBindings) {
   CoreClient.PreparedCatalog retired;
   lock(gate) {
    if(candidate.Revision!=catalogRevision || candidate.Locale!=Settings.Locale || !candidate.Prepared.IsCurrent) return false;
    if(!catalog.Where(x=>!x.Command.isInvalid&&!x.ConfigurationDisabled&&!candidate.RemovedSet.Contains(x.Command)).Select(x=>x.Command).Concat(candidate.Added).SequenceEqual(candidate.Planned)) return false;
    // No parsing, model RPC, or index generation in the publication section.
    publishBindings();
    foreach(var command in candidate.Removed)command.isInvalid=true;
    foreach(var entry in catalog.Where(x=>x.Command.isInvalid))entry.Command.SearchMetadataChanged-=entry.Changed;
    catalog.RemoveAll(x=>x.Command.isInvalid);
    dirtyEntries.RemoveWhere(x=>!catalog.Contains(x));argumentEntries.RemoveWhere(x=>!catalog.Contains(x));
    foreach(var command in candidate.Added) {
     var entry=new Entry {Command=command};entry.Changed=(_,property)=>MarkDirty(entry,property);
     command.SearchMetadataChanged+=entry.Changed;catalog.Add(entry);
    }
    bindingSnapshot=catalog.Where(x=>!x.ConfigurationDisabled).ToDictionary(x=>x.Command.ModelToken,x=>x.Command);
    retired=preparedCatalog;preparedCatalog=candidate.Prepared;candidate.Prepared=null;
    indexedLocale=candidate.Locale;indexedRuleVersion=candidate.Rule;
    membershipDirty=indexesDirty=clearResults=false;dirtyEntries.Clear();argumentMatches.Clear();acceptedResults=acceptedResults.Where(item=>bindingSnapshot.ContainsKey(item.Token)).ToArray();
    catalogRevision++; contentPublication++;
    TraceContentSearch("publish");
   }
   if(retired!=null)ThreadPool.QueueUserWorkItem(_=>{try{retired.Dispose();}catch(Exception error){Log.Error(error);}});
   TaskThread.RequestStartupHealthConfirmation();
   return true;
  }
 }
}
