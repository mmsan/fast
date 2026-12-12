using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace fast {
  // Native settings UI owns this intent; it is never accepted from Node/browser input.
  internal sealed class HexoRollbackPlan {
    internal readonly string Id, ConfigurationRoot;
    internal readonly long Revision, ProviderRevision;
    internal HexoRollbackPlan(string id, string root, long revision,long providerRevision) { Id=id; ConfigurationRoot=root; Revision=revision; ProviderRevision=providerRevision; }
  }
  internal static class HexoRollbackJournal {
    private const string Key="settings:hexo-rollback:v1";
    private static readonly byte[] Entropy=Encoding.UTF8.GetBytes("Fast.Hexo.Rollback.Journal.v1");
    internal sealed class Receipt {
      public int Version=1;
      public string Id, ValuesHash;
      public long BeforeRevision, CommittedRevision, CompletedRevision;
      public bool Complete;
    }
    internal static Receipt Read(SQLiteConnection db,SQLiteTransaction tx) {
      var cipher=SqliteStore.ReadProtectedBlob(db,tx,Key);if(cipher==null)return null;
      if(cipher.Length>16384)throw new InvalidDataException("HEXO_ROLLBACK_JOURNAL_INVALID");
      var plain=ProtectedData.Unprotect(cipher,Entropy,DataProtectionScope.CurrentUser);
      try {
        var value=JsonConvert.DeserializeObject<Receipt>(Encoding.UTF8.GetString(plain),new JsonSerializerSettings{MissingMemberHandling=MissingMemberHandling.Error,MaxDepth=4});
        if(value==null||value.Version!=1||!Guid.TryParseExact(value.Id,"N",out _)||value.BeforeRevision<0||value.CommittedRevision!=value.BeforeRevision+1||
          value.ValuesHash==null||value.ValuesHash.Length!=44||value.CompletedRevision<0||value.Complete&&value.CompletedRevision<value.CommittedRevision)
          throw new InvalidDataException("HEXO_ROLLBACK_JOURNAL_INVALID");
        return value;
      } finally {Array.Clear(plain,0,plain.Length);}
    }
    internal static Receipt Read()=>SqliteStore.ProtectedTransaction((db,tx)=>Read(db,tx));
    internal static void Write(SQLiteConnection db,SQLiteTransaction tx,Receipt receipt) {
      var plain=Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(receipt));
      try {SqliteStore.WriteProtectedBlob(db,tx,Key,ProtectedData.Protect(plain,Entropy,DataProtectionScope.CurrentUser));}
      finally {Array.Clear(plain,0,plain.Length);}
    }
    internal static string ValuesHash(ProjectSettings project) {
      var plain=Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new[]{project.HexoNote,project.HexoNoteLocalBaseUrl,project.HexoNoteBaseUrl}));
      try {using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(plain));}finally{Array.Clear(plain,0,plain.Length);}
    }
  }
  internal static partial class NodeContentSources {
    internal const string HexoProviderId="e748f0b9-ef17-4602-a03e-d687c12784da";
    private static bool HexoRollbackBlocked;
    private static bool IsHexoProvider(string id)=>string.Equals(id,HexoProviderId,StringComparison.OrdinalIgnoreCase);
    private sealed class HexoRollbackFence:IDisposable {
      public void Dispose(){lock(Gate)HexoRollbackBlocked=false;BuildSlot.Release();}
    }
    internal static IDisposable FenceHexoRollback(CancellationToken cancellation) {
      PendingContent[] pending;
      lock(Gate) {
        if(HexoRollbackBlocked)throw new InvalidOperationException("HEXO_ROLLBACK_BUSY");
        HexoRollbackBlocked=true;pending=Pending.Values.Where(x=>IsHexoProvider(x.Key.Split('\n')[0])).ToArray();
      }
      var held=false;
      try {
        foreach(var item in pending)item.Cancellation.Cancel();
        held=BuildSlot.Wait(TimeSpan.FromSeconds(30),cancellation);
        if(!held)throw new InvalidOperationException("HEXO_ROLLBACK_BUSY");
        lock(Gate) {
          if(Pending.Values.Any(x=>IsHexoProvider(x.Key.Split('\n')[0]))||Sources.Values.Any(x=>IsHexoProvider(x.ScriptId)&&!x.Withdrawn))
            throw new InvalidOperationException("HEXO_PROVIDER_MUST_BE_WITHDRAWN");
        }
        return new HexoRollbackFence();
      } catch {lock(Gate)HexoRollbackBlocked=false;if(held)BuildSlot.Release();throw;}
    }
  }
  internal static partial class ConfigurationRuntimeBridge {
    private static long HexoProviderRevision(SQLiteConnection db,SQLiteTransaction tx) {
      if(!HasTable(db,tx,"config_web_revision"))return 0;
      using(var command=db.CreateCommand()) {
        command.Transaction=tx;command.CommandText="SELECT revision,typeof(revision) FROM config_web_revision WHERE id=@id";
        command.Parameters.AddWithValue("@id",NodeContentSources.HexoProviderId);
        using(var reader=command.ExecuteReader()) {
          if(!reader.Read())return 0;
          if(reader.GetString(1)!="integer")throw new InvalidDataException("HEXO_ROLLBACK_CONFIG_REVISION_CONFLICT");
          var revision=reader.GetInt64(0);if(revision<0||revision>9007199254740991L||reader.Read())throw new InvalidDataException("HEXO_ROLLBACK_CONFIG_REVISION_CONFLICT");return revision;
        }
      }
    }
    private static string ValidateHexoRollback(SQLiteConnection db,SQLiteTransaction tx,string expected=null) {
      var protection=ConfigurationProtectedDigest.Read(db,tx);
      LicenseRuntime.VerifyScriptTrust(db,tx,protection.TrustedSetHash);
      if(protection.CopyRepairBarrier!=null)throw new InvalidOperationException("HEXO_ROLLBACK_CONFIG_REVISION_CONFLICT");
      var row=protection.Rows.SingleOrDefault(x=>x.Id==NodeContentSources.HexoProviderId);
      var identity=protection.IdentityObservations.OfType<Newtonsoft.Json.Linq.JObject>().SingleOrDefault(x=>(string)x["id"]==NodeContentSources.HexoProviderId);
      if(row==null||row.State!="disabled"||identity==null||row.LibraryId!=(string)identity["libraryId"]||
        (row.RelativePath!="host-init/hexo-content.js"&&row.RelativePath!="node-init/hexo-content.js")||(string)identity["relativePath"]!=row.RelativePath||
        !string.Equals((string)identity["canonicalRoot"],ScriptConfigurationService.PhysicalPath(Settings.NodeProjectRoot),StringComparison.OrdinalIgnoreCase)||
        string.Equals((string)identity["canonicalRoot"],ScriptConfigurationService.PhysicalPath(Settings.NodeRuntimeProjectRoot),StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("HEXO_PROVIDER_MUST_BE_DISABLED");
      if(expected!=null&&expected!=protection.TrustedSetHash)throw new InvalidOperationException("HEXO_ROLLBACK_CONFIG_REVISION_CONFLICT");
      return protection.TrustedSetHash;
    }
    internal static HexoRollbackPlan PrepareHexoRollback(long expectedRevision) {
      using(ScriptPackageHostBarrier.Read())lock(Gate)using(CredentialVault.AcquireExistingWriteLock()) {
        var model=SettingsService.Snapshot();if(model.Revision!=expectedRevision)throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
        if(SettingsService.StartupMessage!=null)throw new InvalidOperationException("HEXO_ROLLBACK_SETTINGS_REVIEW_REQUIRED");
        var snapshot=SqliteStore.ProtectedTransaction((db,tx)=>Tuple.Create(ValidateHexoRollback(db,tx),HexoProviderRevision(db,tx)));
        var receipt=HexoRollbackJournal.Read();
        var id=receipt!=null&&!receipt.Complete&&!model.Project.HexoContentSourceAdopted?receipt.Id:Guid.NewGuid().ToString("N");
        return new HexoRollbackPlan(id,snapshot.Item1,expectedRevision,snapshot.Item2);
      }
    }
    internal static void ExecuteHexoRollback(HexoRollbackPlan plan,CancellationToken cancellation=default(CancellationToken)) {
      if(plan==null)throw new ArgumentNullException(nameof(plan));
      using(ScriptPackageHostBarrier.Read())using(NodeContentSources.FenceHexoRollback(cancellation))lock(Gate)using(CredentialVault.AcquireExistingWriteLock()) {
        Action<SQLiteConnection,SQLiteTransaction> validate=(db,tx)=>{
          ValidateHexoRollback(db,tx,plan.ConfigurationRoot);
          if(HexoProviderRevision(db,tx)!=plan.ProviderRevision)throw new InvalidOperationException("HEXO_ROLLBACK_CONFIG_REVISION_CONFLICT");
        };
        var outcome=SettingsService.CommitHexoRollback(plan,validate);
        if(outcome==null||outcome.Complete)return;
        // All remaining effects are replayable; only the earlier atomic transaction changes settings.
        fast.loader.Notes.ResumeLegacyAfterRollback();
        SettingsService.CompleteHexoRollback(plan,outcome,validate);
      }
    }
  }
  internal static partial class SettingsService {
    private static void VerifyRollbackSettings(SQLiteConnection db,SQLiteTransaction tx) {
      var plain=ProtectedSettingsStore.ReadTransaction(db,tx);
      try {
        if(plain==null)throw new InvalidDataException("HEXO_ROLLBACK_READBACK_FAILED");
        var saved=JsonConvert.DeserializeObject<SettingsModel>(Encoding.UTF8.GetString(plain));
        if(saved.Revision!=current.Revision||saved.Project.HexoContentSourceAdopted!=current.Project.HexoContentSourceAdopted||HexoRollbackJournal.ValuesHash(saved.Project)!=HexoRollbackJournal.ValuesHash(current.Project))
          throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
      }finally{if(plain!=null)Array.Clear(plain,0,plain.Length);}
    }
    internal static HexoRollbackJournal.Receipt CommitHexoRollback(HexoRollbackPlan plan,Action<SQLiteConnection,SQLiteTransaction> validate) {
      lock(Sync) {
        EnsureLoaded();if(StartupMessage!=null)throw new InvalidOperationException("HEXO_ROLLBACK_SETTINGS_REVIEW_REQUIRED");var prior=HexoRollbackJournal.Read();
        if(prior?.Id==plan.Id&&prior.Complete)return prior;
        var resume=prior?.Id==plan.Id&&!prior.Complete;
        if(current.Revision!=plan.Revision&&(!resume||current.Revision!=prior.CommittedRevision||plan.Revision!=prior.BeforeRevision))
          throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
        if(resume) {
          if(current.Project.HexoContentSourceAdopted||current.Revision==prior.CommittedRevision&&HexoRollbackJournal.ValuesHash(current.Project)!=prior.ValuesHash)
            throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
          SqliteStore.ProtectedTransaction((db,tx)=>{validate(db,tx);VerifyRollbackSettings(db,tx);return true;});return prior;
        }
        if(!current.Project.HexoContentSourceAdopted&&!fast.loader.Notes.ContentSourceActive) {
          SqliteStore.ProtectedTransaction((db,tx)=>{validate(db,tx);VerifyRollbackSettings(db,tx);return true;});return null;
        }
        if(fast.loader.Notes.AcceptanceReceiptPending)throw new InvalidOperationException("HEXO_ROLLBACK_BUSY");
        if(current.Revision<0||current.Revision==long.MaxValue)throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
        var next=current.Clone();next.Project.HexoContentSourceAdopted=false;next.Revision++;
        var receipt=new HexoRollbackJournal.Receipt{Id=plan.Id,BeforeRevision=current.Revision,CommittedRevision=next.Revision,ValuesHash=HexoRollbackJournal.ValuesHash(next.Project)};
        var plain=Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(next));
        try {ProtectedSettingsStore.Write(plain,(db,tx)=>{validate(db,tx);VerifyRollbackSettings(db,tx);HexoRollbackJournal.Write(db,tx,receipt);});}
        finally {Array.Clear(plain,0,plain.Length);}
        current=next;Settings.ApplyRuntime(next);
        var saved=ProtectedSettingsStore.Read();
        try {var model=JsonConvert.DeserializeObject<SettingsModel>(Encoding.UTF8.GetString(saved));if(model.Revision!=next.Revision||model.Project.HexoContentSourceAdopted||HexoRollbackJournal.ValuesHash(model.Project)!=receipt.ValuesHash)throw new InvalidDataException("HEXO_ROLLBACK_READBACK_FAILED");}
        finally{if(saved!=null)Array.Clear(saved,0,saved.Length);}
        return receipt;
      }
    }
    internal static void CompleteHexoRollback(HexoRollbackPlan plan,HexoRollbackJournal.Receipt receipt,Action<SQLiteConnection,SQLiteTransaction> validate) {
      lock(Sync) {
        if(current.Project.HexoContentSourceAdopted||current.Revision!=receipt.CommittedRevision&&current.Revision!=plan.Revision)throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
        SqliteStore.ProtectedTransaction((db,tx)=>{
          validate(db,tx);VerifyRollbackSettings(db,tx);var stored=HexoRollbackJournal.Read(db,tx);
          if(stored?.Id!=receipt.Id)throw new InvalidOperationException("HEXO_ROLLBACK_REVISION_CONFLICT");
          stored.Complete=true;stored.CompletedRevision=current.Revision;HexoRollbackJournal.Write(db,tx,stored);return true;
        });
        var confirmed=HexoRollbackJournal.Read();
        if(confirmed?.Id!=receipt.Id||!confirmed.Complete||confirmed.CompletedRevision!=current.Revision)
          throw new InvalidDataException("HEXO_ROLLBACK_READBACK_FAILED");
      }
      try{HexoContentSourceAdopted?.Invoke();}catch(Exception error){Log.Error(error);}
    }
  }
}

