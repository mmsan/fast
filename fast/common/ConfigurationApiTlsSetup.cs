using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private const string ApiTlsAdapterStorage = "api:tls-approved-adapter:v1";
    private static readonly byte[] ApiTlsAdapterEntropy = Encoding.UTF8.GetBytes("Fast.ApiTlsApprovedAdapter.v1");

    // Local to this Windows account; deliberately not added to portable CA backup data.
    internal static string ReadApprovedApiAdapter(string fingerprint, string address) {
      lock (Gate) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var bytes = SqliteStore.ReadProtectedBlob(db, tx, ApiTlsAdapterStorage);
        byte[] plain = null;
        try {
          if (bytes == null || bytes.Length > 4096) return null;
          plain = ProtectedData.Unprotect(bytes, ApiTlsAdapterEntropy, DataProtectionScope.CurrentUser);
          var data = JObject.Parse(new UTF8Encoding(false, true).GetString(plain));
          var adapter = (string)data["adapter"];
          return data.Count == 3 && (string)data["fingerprint"] == fingerprint && (string)data["address"] == address &&
            !string.IsNullOrWhiteSpace(adapter) && adapter.Length <= 128 ? adapter : null;
        } finally { HostDataProtection.Clear(bytes); HostDataProtection.Clear(plain); }
      }
    }

    private static void WriteApprovedApiAdapter(SQLiteConnection db, SQLiteTransaction tx, string fingerprint, string address, string adapter) {
      byte[] plain = null, cipher = null;
      try {
        var record = new JObject { ["fingerprint"] = fingerprint, ["address"] = address, ["adapter"] = adapter };
        plain = Encoding.UTF8.GetBytes(record.ToString(Formatting.None));
        cipher = ProtectedData.Protect(plain, ApiTlsAdapterEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db, tx, ApiTlsAdapterStorage, cipher);
      } finally { HostDataProtection.Clear(plain); HostDataProtection.Clear(cipher); }
    }

    private const string ApiTlsTrustStorage = "api:ca-local-trust:v1";
    private static readonly byte[] ApiTlsTrustEntropy = Encoding.UTF8.GetBytes("Fast.ApiCaLocalTrust.v1");
    // Included in authenticated encrypted configuration backup. Old backup restore can roll this state back.
    internal static void ValidateApiTlsTrust(JObject state) {
      Require(state != null, "API_TLS_TRUST_INVALID");
      Shape(state,"version","fingerprint","revoked","enabled","address");
      Require((int?)state["version"]==2 && state["revoked"]?.Type==JTokenType.Boolean &&
        state["enabled"]?.Type==JTokenType.Boolean && IsHash(Text(state,"fingerprint",64).ToLowerInvariant()),"API_TLS_TRUST_INVALID");
      IPAddress address;
      Require(state["address"]?.Type==JTokenType.String &&
        ((!(bool)state["enabled"] && (string)state["address"]=="") ||
        (IPAddress.TryParse((string)state["address"],out address) && !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast)) &&
        (!(bool)state["revoked"] || !(bool)state["enabled"]),"API_TLS_TRUST_INVALID");
    }
    internal static JObject ReadApiTlsTrust(SQLiteConnection db, SQLiteTransaction tx) {
      var bytes=SqliteStore.ReadProtectedBlob(db,tx,ApiTlsTrustStorage);
      if(bytes==null)return null;
      byte[] plain=null;
      try {
        Require(bytes.Length<=65536,"API_TLS_TRUST_INVALID");
        plain=ProtectedData.Unprotect(bytes,ApiTlsTrustEntropy,DataProtectionScope.CurrentUser);
        var state=JObject.Parse(new UTF8Encoding(false,true).GetString(plain));
        if ((int?)state["version"] == 3) {
          var journal = ReadCaReplacement(db, tx);
          var phase = (string)journal?["phase"];
          Require(phase == "newVerify" || phase == "oldVerify", "API_CA_REPLACEMENT_CONFLICT");
          var desired = (JObject)journal["original"].DeepClone();
          desired["fingerprint"] = journal[phase == "oldVerify" ? "old" : "next"];
          state["version"] = 2;
          Require(JToken.DeepEquals(desired, state), "API_CA_REPLACEMENT_CONFLICT");
        }
        ValidateApiTlsTrust(state);return state;
      } finally {HostDataProtection.Clear(bytes);HostDataProtection.Clear(plain);}
    }
    internal static JObject ReadApiTlsTrust() {
      lock(Gate) using(var db=OpenExisting(true)) using(var tx=ReadTransaction(db)) {
        var trust = ReadApiTlsTrust(db,tx);
        var phase = ReadCaReplacementPhase(db, tx, (string)trust?["fingerprint"]);
        if (CaReplacementPending(phase)) trust["enabled"] = false;
        return trust;
      }
    }
    internal static void WriteApiTlsTrust(SQLiteConnection db, SQLiteTransaction tx, JObject state) {
      WriteCaTrustRow(db, tx, state, false);
      MarkUniqueUnifiedBackupPending(db, tx);
    }

    /// <summary>Older Hosts refuse version three during final proof; the portable trust representation stays version two.</summary>
    private static void WriteCaTrustRow(SQLiteConnection db, SQLiteTransaction tx, JObject state, bool verifying) {
      ValidateApiTlsTrust(state);byte[] plain=null,cipher=null;
      try {
        var stored=(JObject)state.DeepClone();
        if (verifying) stored["version"]=3;
        plain=Encoding.UTF8.GetBytes(stored.ToString(Formatting.None));
        cipher=ProtectedData.Protect(plain,ApiTlsTrustEntropy,DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db,tx,ApiTlsTrustStorage,cipher);
        Require(JToken.DeepEquals(ReadApiTlsTrust(db,tx),state),"API_TLS_TRUST_WRITE_FAILED");
      } finally {HostDataProtection.Clear(plain);HostDataProtection.Clear(cipher);}
    }
    internal static void PersistApiTlsTrust(string fingerprint,bool revoke,bool enabled,string address,string adapter) {
      PersistApiTlsTrust(fingerprint, revoke, enabled, address, adapter, false);
    }
    /// <summary>Keeps first-use intent across publication failure without treating an explicit disable as pending setup.</summary>
    internal static void PersistApiTlsTrust(string fingerprint,bool revoke,bool enabled,string address,string adapter,bool preparing) {
      lock(Gate) using(CredentialVault.AcquireExistingWriteLock()) {
        var current=ReadApiTlsTrust();
        Require(current==null || ((string)current["fingerprint"]==fingerprint && !(bool)current["revoked"]),"API_TLS_TRUST_CONFLICT");
        var state=new JObject{["version"]=2,["fingerprint"]=fingerprint,["revoked"]=revoke,["enabled"]=enabled,["address"]=address};
        // Persist denial even when backup is unavailable. Publication failure is reported, not swallowed.
        SqliteStore.ProtectedTransaction((db,tx)=>{
          if (enabled && (!Guid.TryParse(adapter, out var selected) ||
              !WindowsApiTlsLan.ReadRoutes().Any(route => route.Adapter == selected && route.Address.ToString() == address)))
            throw new InvalidOperationException("API_TLS_ADDRESS_NOT_ASSIGNED");
          if (!preparing && !enabled) StopCaReplacement(db, tx, fingerprint);
          WriteApiTlsTrust(db,tx,state);
          WriteApprovedApiAdapter(db,tx,fingerprint,address,enabled ? adapter : null);
          if (!preparing || enabled || revoke) CompleteApiPreparation(db,tx,fingerprint);
          return true;
        });
      }
      PublishUnifiedBackupNow();
    }
    private static bool RestoreApiTlsFromLatest(Action validate, Action<Action> guardedChange) {
      int skipped=0;string approvedFingerprint=null;
      Action warnSkipped = () => {
        if (skipped > 0) App.Current.Dispatcher.Invoke(new Action(() => ConfirmDialog.ShowNotice(I18n.T("Configure HTTPS"),
          I18n.T("Some backup files could not be verified and were skipped."))));
      };
      Action<string> authorize=fingerprint=>{
        validate();if(approvedFingerprint==fingerprint)return;
        var accepted = App.Current.Dispatcher.Invoke(() => ConfirmDialog.ShowYesNo(I18n.T("Configure HTTPS"),
          I18n.T("Restore the newest verifiable backup? Restoring an older backup can restore previous authorization.") + "\n\n" + fingerprint));
        Require(accepted,"API_RECOVERY_CANCELLED");validate();approvedFingerprint=fingerprint;
      };
      if(RestoreLatestApiIdentity(null,authorize,out skipped,guardedChange)){warnSkipped();return true;}
      var restored=false;
      F.RunUI(()=>{restored=fast.tools.RecoveryPasswordDialog.ShowBackupMasterPassword(null,false,password=>{
        validate();Require(RestoreLatestApiIdentity(password,authorize,out skipped,guardedChange),"API_RECOVERY_PASSWORD_REQUIRED");
      },System.Threading.CancellationToken.None);});
      if(restored)warnSkipped();
      return restored;
    }
    internal static void ResumeApiTlsNative() {
      NodeServiceSession.ObserveApiTlsPowerChanges();
      ApiTlsNativeOwner.Resume(NativeApiCaFingerprint,ReadApiTlsTrust,RequireLocallyActiveApiCa);
    }
    internal static string NativeApiCaFingerprint() {
      var identity=ReadApiIdentityForNativeIssuer();
      if(identity==null)return null;
      try{return (string)identity["fingerprint"];}finally{identity.Remove("pfx");}
    }
    internal static void RequireLocallyActiveApiCa(string fingerprint) {
      var state=ReadApiTlsTrust();
      Require(!CaReplacementPending(CaReplacementPhase(fingerprint)) && state!=null && (bool)state["revoked"]==false && (string)state["fingerprint"]==fingerprint,"API_TLS_TRUST_UNCONFIRMED");
    }
    internal static JObject SetupApiTlsNative(Action validateSession, Action<Action> guardedChange, string action) {
      return ApiTlsNativeOwner.Setup(validateSession, NativeApiCaFingerprint, ReadApiTlsTrust,
        PersistApiTlsTrust, RequireLocallyActiveApiCa, guardedChange, () => RestoreApiTlsFromLatest(validateSession, guardedChange), action);
    }
  }

  internal static class ApiTlsNativeOwner {
    private static readonly object SetupGate=new object();
    private static ConfigurationApiCertificateLifecycle issuer;
    private static string preparation = "native-open-required";

    /// <summary>Returns only a bounded public preparation state; reading it never creates or enables TLS.</summary>
    internal static string PreparationStatus() {
      if (!System.Threading.Monitor.TryEnter(SetupGate)) return "preparing";
      try { return issuer != null ? "ready" : preparation == "ready" ? "disabled" : preparation; }
      finally { System.Threading.Monitor.Exit(SetupGate); }
    }

    /// <summary>Exports only the already enabled issuer's public CA under captured local-owner authority.</summary>
    internal static JObject CopyPublicCertificate(string format, Action<Action> guardedEffect, Action clipboardEffectStarting) {
      if (!System.Threading.Monitor.TryEnter(SetupGate)) throw new InvalidOperationException("API_TLS_SETUP_BUSY");
      try {
        var captured = issuer;
        byte[] der = null;
        Action<Action> healthyEffect = effect => guardedEffect(() => {
          if (captured == null || !ReferenceEquals(captured, issuer)) throw new InvalidOperationException("API_TLS_NOT_READY");
          var state = ConfigurationRuntimeBridge.ReadApiTlsTrust();
          if (state == null || !(bool)state["enabled"] || (bool)state["revoked"])
            throw new InvalidOperationException("API_TLS_NOT_READY");
          var current = captured.GetPublicCaDer();
          if (!string.Equals((string)state["fingerprint"], ConfigurationBackupFiles.Digest(current), StringComparison.OrdinalIgnoreCase) ||
              der != null && !der.SequenceEqual(current)) throw new InvalidOperationException("API_TLS_TRUST_UNCONFIRMED");
          der = current; effect();
        });
        healthyEffect(() => { });
        return ApiDeviceCertificateFiles.Copy(der, format, healthyEffect, clipboardEffectStarting);
      } finally { System.Threading.Monitor.Exit(SetupGate); }
    }
    /// <summary>Opening API device authorization resumes only an already enabled local installation.</summary>
    internal static void PrepareAutomatic(Action validate, Action<Action> guardedChange) {
      if (validate == null || guardedChange == null) throw new InvalidOperationException("API_TLS_NATIVE_ACTION_REQUIRED");
      if (!System.Threading.Monitor.TryEnter(SetupGate)) return;
      try {
        validate();
        guardedChange(() => {
          var trust = ConfigurationRuntimeBridge.ReadApiTlsTrust();
          if (!IsEnabled(trust)) {
            if (issuer != null) Stop();
            preparation = trust == null ? "native-open-required" : "disabled";
            return;
          }
          Resume(ConfigurationRuntimeBridge.NativeApiCaFingerprint, ConfigurationRuntimeBridge.ReadApiTlsTrust,
            ConfigurationRuntimeBridge.RequireLocallyActiveApiCa);
        });
      } finally { System.Threading.Monitor.Exit(SetupGate); }
    }

    /// <summary>Separates protected local enablement from the availability of an eligible route.</summary>
    private static bool IsEnabled(JObject state) {
      return (bool?)state?["enabled"] == true && (bool?)state?["revoked"] == false;
    }

    /// <summary>Requires the local protected selection record as evidence of a prior enable.</summary>
    private static Guid RequireApprovedAdapter(string fingerprint, string address) {
      if (!Guid.TryParse(ConfigurationRuntimeBridge.ReadApprovedApiAdapter(fingerprint, address), out var adapter) || adapter == Guid.Empty)
        throw new InvalidOperationException("API_TLS_ADAPTER_SELECTION_REQUIRED");
      return adapter;
    }

    /// <summary>Reuses the admitted runtime poll and withdraws the old route before issuing for a different one.</summary>
    private static Func<ConfigurationApiCertificateLifecycle.LeafMaterial> BindAdapter(
        ConfigurationApiCertificateLifecycle candidate, string fingerprint, Guid preferred, ApiTlsLanRoute current = null) {
      var gate = new object();
      var live = current != null;
      return () => {
        if (!System.Threading.Monitor.TryEnter(gate)) return null;
        try {
          var trust = ConfigurationRuntimeBridge.ReadApiTlsTrust();
          if (!IsEnabled(trust) || (string)trust["fingerprint"] != fingerprint) { live = false; return null; }
          var routes = WindowsApiTlsLan.ReadRoutes();
          if (live && !routes.Any(current.Matches)) { live = false; return null; }
          var selected = ApiTlsLanRoute.Select(routes, current, preferred);
          if (selected == null) return null;
          var leaf = candidate.GetLeaf(selected.Address.ToString());
          try {
            // Recheck after potentially slow crypto/backup access before handing out another lease.
            if (!WindowsApiTlsLan.ReadRoutes().Any(selected.Matches)) { live = false; return null; }
            current = selected; live = true;
            var admitted = leaf; leaf = null;
            return admitted;
          } finally { leaf?.Dispose(); }
        } catch { live = false; throw; }
        finally { System.Threading.Monitor.Exit(gate); }
      };
    }

    private static void Stop() {NodeServiceSession.SetApiTlsIssuer(null);issuer?.Dispose();issuer=null;}
    internal static JObject Setup(Action validate, Func<string> fingerprint, Func<JObject> readTrust,
      Action<string,bool,bool,string,string> writeTrust, Action<string> requireActive, Action<Action> guardedChange, Func<bool> restoreLatest, string action) {
      if(!System.Threading.Monitor.TryEnter(SetupGate))throw new InvalidOperationException("API_TLS_SETUP_BUSY");
      var replacement = false;
      try {
        validate(); string current = null; JObject trust = null; string phase = null;
        guardedChange(() => { current = fingerprint(); trust = (JObject)readTrust()?.DeepClone(); phase = ConfigurationRuntimeBridge.CaReplacementPhase(current); });
        var recovering = action == "recover" || (action == "enable" || action == "replaceCa") &&
          (ConfigurationRuntimeBridge.CaReplacementPending(phase) || current != null && trust == null);
        if (recovering) action = ChooseRecovery(current, trust, phase);
        if (action == null) return new JObject { ["cancelled"] = true };
        var choice=Choose(current,trust,phase,action);
        if(choice==null)return new JObject{["cancelled"]=true};
        validate();
        if (recovering) guardedChange(() => {
          if (fingerprint() != current || !JToken.DeepEquals(readTrust(), trust) || ConfigurationRuntimeBridge.CaReplacementPhase(current) != phase)
            throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
        });
        if(choice=="replaceCa" || choice=="retryCa" || choice=="rollbackCa") {
          replacement = true;
          return RunCaReplacement(choice,current,validate,guardedChange,requireActive);
        }
        if(ConfigurationRuntimeBridge.CaReplacementPending(phase) && choice!="disable" && choice!="revoke")
          throw new InvalidOperationException("API_CA_REPLACEMENT_PENDING");
        if(choice=="restore"){
          guardedChange(Stop);
          try {var restored=restoreLatest();validate();if(restored)guardedChange(()=>Resume(fingerprint,readTrust,requireActive));preparation=issuer!=null?"ready":"disabled";return new JObject{["restored"]=restored,["enabled"]=issuer!=null};}
          catch {
            if (fingerprint() != null) App.Current.Dispatcher.Invoke(new Action(() => ConfirmDialog.ShowNotice(I18n.T("Configure HTTPS"),
              I18n.T("The CA was restored, but HTTPS is not enabled. Review backup status and enable HTTPS again; do not repeat recovery."))));
            throw;
          }
        }
        if(choice=="retryBackup") {
          guardedChange(Stop);validate();
          if(current==null || trust!=null)throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
          guardedChange(()=>writeTrust(current,false,false,"",null));
          preparation="disabled";
          return new JObject{["enabled"]=false,["backupRetried"]=true};
        }
        if(choice=="disable"){guardedChange(Stop);if(trust!=null && !(bool)trust["revoked"])guardedChange(()=>writeTrust(current,false,false,(string)trust["address"],null));preparation="disabled";return new JObject{["enabled"]=false};}
        if(choice=="revoke"){
          guardedChange(Stop);validate();if(!ConfigurationRuntimeBridge.CaReplacementPending(phase))requireActive(current);guardedChange(()=>writeTrust(current,true,false,(string)trust["address"],null));preparation="recovery-required";return new JObject{["enabled"]=false,["revoked"]=true};
        }
        var verifyOnly = choice == "verifyBackup";
        Guid adapter = Guid.Empty;
        ApiTlsLanRoute route = null;
        if (verifyOnly) {
          validate(); requireActive(current);
          if (IsEnabled(trust)) adapter = RequireApprovedAdapter(current, (string)trust["address"]);
        } else {
          route = ApiTlsLanRoute.Select(WindowsApiTlsLan.ReadRoutes(), null,
            Guid.TryParse(ConfigurationRuntimeBridge.ReadApprovedApiAdapter(current, (string)trust?["address"]), out var saved)
              ? saved : Guid.Empty);
          if (route == null) throw new InvalidOperationException("API_TLS_ADDRESS_NOT_ASSIGNED");
          adapter = route.Adapter;
        }
        guardedChange(Stop);validate();
        // No existing/unknown CA is silently blessed. Recovery is a separate native fingerprint/revocation review.
        if(current==null && trust!=null)throw new InvalidOperationException("API_TLS_RECOVERY_REQUIRED");
        if(current!=null)requireActive(current);
        var candidate=new ConfigurationApiCertificateLifecycle(requireActive);
        try {
          if(current==null){
            candidate.CreateNewIdentity(()=>validate(), guardedChange);
            current=fingerprint();validate();
            if(current==null)throw new InvalidOperationException("API_TLS_CREATION_INCOMPLETE");
            guardedChange(()=>writeTrust(current,false,false,"",null));
          }
          guardedChange(candidate.VerifyProtectedBackup);validate();requireActive(current);
          if (adapter == Guid.Empty) {
            preparation = "disabled";
            return new JObject { ["enabled"] = false, ["verified"] = true };
          }
          if (route != null) {
            guardedChange(() => {
              using (var leaf = candidate.GetLeaf(route.Address.ToString())) { }
              if (!WindowsApiTlsLan.ReadRoutes().Any(route.Matches))
                throw new InvalidOperationException("API_TLS_ADDRESS_NOT_ASSIGNED");
              writeTrust(current, false, true, route.Address.ToString(), adapter.ToString("B"));
            });
          }
          validate();
          var next = BindAdapter(candidate, current, adapter, route);
          guardedChange(() => {
            issuer=candidate;candidate=null;
            NodeServiceSession.SetApiTlsIssuer(next);
          });
          preparation="ready";
          return new JObject { ["enabled"] = true, ["address"] = route?.Address.ToString(), ["fingerprint"] = current };
        } finally {candidate?.Dispose();}
      } catch (InvalidDataException error) when(error.Message=="API_RECOVERY_CUSTODY_REQUIRED") {
        guardedChange(Stop);
        App.Current.Dispatcher.Invoke(new Action(() => ConfirmDialog.ShowNotice(I18n.T("Configure HTTPS"),
          I18n.T("Restore local protection and backup settings using the main program's master-password recovery, then retry certificate recovery."))));
        throw;
      } catch {try{if (!replacement) guardedChange(Stop);}catch{/* A stale recovery cannot stop a replacement issuer. */}throw;} finally {System.Threading.Monitor.Exit(SetupGate);}
    }
    /// <summary>Restores the previously enabled issuer and reports failures through status and logs.</summary>
    internal static void Resume(Func<string> fingerprint,Func<JObject> readTrust,Action<string> requireActive) {
      lock(SetupGate) {
        ConfigurationApiCertificateLifecycle candidate=null;
        var stage = "trust";
        try {
          if(issuer!=null)return; // An explicit native enable already won the startup race.
          var state=readTrust();
          if (!IsEnabled(state)) { preparation = "disabled"; return; }
          stage = "identity";
          var current=fingerprint();requireActive(current);
          stage = "backup";
          candidate=new ConfigurationApiCertificateLifecycle(requireActive);
          candidate.VerifyProtectedBackup();
          stage = "adapter";
          var address=(string)state["address"];
          var next = BindAdapter(candidate, current, RequireApprovedAdapter(current, address));
          stage = "issuer";
          issuer=candidate;candidate=null;
          NodeServiceSession.SetApiTlsIssuer(next);
          preparation = "ready";
        } catch (Exception error) {
          Stop();
          preparation = ResumeFailureStatus(error);
          Log.ErrorOnlyLog("API_TLS_RESUME_FAILED stage=" + stage + ";status=" + preparation + ";type=" + error.GetType().Name);
        } finally {candidate?.Dispose();}
      }
    }

    /// <summary>Projects known failures to the existing device page statuses without exposing exception details.</summary>
    private static string ResumeFailureStatus(Exception error) {
      switch (error.Message) {
        case "BACKUP_NOT_CONFIGURED": return "backup-required";
        case "BACKUP_RESTORE_PENDING":
        case "BACKUP_RESTORE_RECOVERY_REQUIRED":
        case "API_CA_MISSING_RECOVERY_REQUIRED": return "recovery-required";
        case "BACKUP_UNLOCK_REQUIRED":
        case "BACKUP_PUBLICATION_INCOMPLETE: BACKUP_UNLOCK_REQUIRED": return "backup-unlock-required";
        case "API_TLS_TRUST_INVALID":
        case "API_TLS_TRUST_UNCONFIRMED": return "identity-invalid";
        default: return "unavailable";
      }
    }
    /// <summary>Holds the phone, broker, and ledger gates across the protected switch and both independent backup proofs.</summary>
    private static JObject RunCaReplacement(string choice, string current, Action validate, Action<Action> guard, Action<string> requireActive) {
      ConfigurationApiCertificateLifecycle candidate = null;
      try {
        NodeServiceSession.WithCaPairingHold(guard, assert => ApiDevicePairBroker.WithIdleCaPairing(() => {
          assert(); var state = ConfigurationRuntimeBridge.CaReplacementPhase(current);
          if (choice == "replaceCa" && state != null || choice == "retryCa" && !ConfigurationRuntimeBridge.CaReplacementPending(state) ||
              choice == "rollbackCa" && !(state == "ready" || state == "newDisabled" || state == "newVerify"))
            throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
          guard(Stop); candidate = new ConfigurationApiCertificateLifecycle(requireActive);
          if (choice == "replaceCa") ConfigurationRuntimeBridge.StartCaReplacement(current, candidate, assert, guard);
          if (choice == "rollbackCa") ConfigurationRuntimeBridge.StartCaRollback(current, assert, guard);
          assert(); var selected = ConfigurationRuntimeBridge.NativeApiCaFingerprint();
          Func<ConfigurationApiCertificateLifecycle.LeafMaterial> next = null;
          ConfigurationRuntimeBridge.CompleteCaReplacement(selected, assert, guard, (history, verified) => {
            assert();
            if (!(bool)verified["enabled"]) return;
            var address = (string)verified["address"];
            var adapter = ConfigurationRuntimeBridge.ReadApprovedApiAdapter(selected, address);
            if (adapter == null) return;
            if (!Guid.TryParse(adapter, out var preferred) || preferred == Guid.Empty)
              throw new InvalidOperationException("API_TLS_ADAPTER_SELECTION_REQUIRED");
            var route = ApiTlsLanRoute.Select(WindowsApiTlsLan.ReadRoutes(), null, preferred);
            if (route == null) throw new InvalidOperationException("API_TLS_ADDRESS_NOT_ASSIGNED");
            candidate.PrepareReplacementLeaf(history, route.Address.ToString());
            next = BindAdapter(candidate, selected, preferred, route);
          }, verified => {
            if (next == null) return;
            assert();
            issuer = candidate; candidate = null;
            NodeServiceSession.SetApiTlsIssuer(next);
          });
          preparation = issuer == null ? "disabled" : "ready";
        }));
        validate(); return new JObject { ["enabled"] = issuer != null, ["fingerprint"] = ConfigurationRuntimeBridge.NativeApiCaFingerprint() };
      } finally { candidate?.Dispose(); }
    }

    /// <summary>Selects identity-preserving recovery only from validated protected state, never from a prior exception.</summary>
    internal static string RecoveryAction(string fingerprint, JObject trust, string phase) {
      if (phase != null && !new[] { "newDisabled", "newVerify", "oldDisabled", "oldVerify", "ready", "stopped", "oldStopped" }.Contains(phase))
        throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
      if (fingerprint == null) {
        if (phase != null) throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
        return "restore";
      }
      if (trust == null) {
        if (phase != null) throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
        return "retryBackup";
      }
      if ((string)trust["fingerprint"] != fingerprint || (bool?)trust["revoked"] != false)
        throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
      if ((phase == "stopped" || phase == "oldStopped") && (bool?)trust["enabled"] != false)
        throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
      return ConfigurationRuntimeBridge.CaReplacementPending(phase) ? "retryCa" : "verifyBackup";
    }

    /// <summary>Offers one state-selected recovery plus explicitly chosen rollback and revocation when available.</summary>
    private static string ChooseRecovery(string fingerprint, JObject trust, string phase) {
      var primary = RecoveryAction(fingerprint, trust, phase);
      var known = fingerprint != null && trust != null;
      if (!known) return primary;
      return (string)App.Current.Dispatcher.Invoke(new Func<string>(() => {
        var window = new Window { Title = I18n.T("Recover connection"), Width = 520, SizeToContent = SizeToContent.Height,
          WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize };
        ApiDeviceAuthorizationNative.ApplyDialogTheme(window);
        InputHook.RequireManualInput(window);
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        var panel = new StackPanel { Margin = new Thickness(20) }; string result = null;
        panel.Children.Add(new TextBlock { Text = I18n.T("Recovery keeps this CA. Restoring the previous certificate or revoking it requires a separate choice and confirmation."), TextWrapping = TextWrapping.Wrap });
        Action<string,string> add = (label, selected) => {
          var button = new Button { Content = I18n.T(label), Margin = new Thickness(0,8,0,0) };
          button.Click += (_,__) => { result = selected; window.Close(); }; panel.Children.Add(button);
        };
        add("Recover connection", primary);
        if (phase == "ready" || phase == "newDisabled" || phase == "newVerify") add("Restore previous local CA", "rollbackCa");
        add("Revoke local CA", "revoke");
        window.Content = panel; window.ShowDialog(); return result;
      }));
    }

    /// <summary>Confirms the selected native maintenance action.</summary>
    private static string Choose(string fingerprint, JObject trust, string phase, string action) {
      var pending = ConfigurationRuntimeBridge.CaReplacementPending(phase);
      var known = fingerprint != null && trust != null && (bool?)trust["revoked"] == false && (string)trust["fingerprint"] == fingerprint;
      var fresh = fingerprint == null && trust == null;
      string prompt;
      switch (action) {
        case "enable":
          if (pending || !(fresh || known)) throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
          prompt = fresh ? "Create a local CA and enable HTTPS after encrypted backup." : "Enable HTTPS with this local CA."; break;
        case "disable": prompt = "Disable HTTPS"; break;
        case "restore":
          if (fingerprint != null) throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
          prompt = "Restore the newest verifiable backup? Restoring an older backup can restore previous authorization."; break;
        case "verifyBackup":
          if (!known || pending) throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
          prompt = "Verify this CA and its encrypted backup? HTTPS will keep its current enabled or disabled state."; break;
        case "retryBackup":
          if (fingerprint == null || trust != null) throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
          prompt = "Trust this retained CA and retry encrypted backup? Verify its fingerprint before continuing."; break;
        case "revoke":
          if (!known) throw new InvalidOperationException("API_TLS_TRUST_CONFLICT");
          prompt = "Revoke this CA and disable HTTPS?"; break;
        case "replaceCa":
          if (!known || phase != null) throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
          prompt = "Replace this CA? Devices will need to trust the new certificate."; break;
        case "retryCa":
          if (!known || !pending) throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
          prompt = "Verify the retained CA and finish the interrupted change?"; break;
        case "rollbackCa":
          if (!known || !(phase == "ready" || phase == "newDisabled" || phase == "newVerify")) throw new InvalidOperationException("API_CA_REPLACEMENT_CONFLICT");
          prompt = "Restore the previous CA and its verified HTTPS settings?"; break;
        default: throw new InvalidOperationException("API_TLS_NATIVE_ACTION_REQUIRED");
      }
      return App.Current.Dispatcher.Invoke(() =>
        ConfirmDialog.ShowYesNo(I18n.T("Configure HTTPS"), I18n.T(prompt) + "\n\n" + (fingerprint ?? "")) ? action : null);
    }
  }
}
