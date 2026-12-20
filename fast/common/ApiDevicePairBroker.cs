using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace fast {
    // The short code is visible only through the authenticated loopback owner session.
  internal static class ApiDevicePairBroker {
    private static readonly object Gate=new object();
    private static readonly Stopwatch Clock=Stopwatch.StartNew();
    private static readonly Queue<long> Attempts=new Queue<long>();
    private sealed class Pending {internal readonly object CommitGate=new object();internal string Id,Code,Owner,Url;internal JObject Request;internal long Until,ExpiresAt,NextAttempt;internal int Failures;internal bool AutoName,Link,Inline,CodeVerified,ZeroScope,RegisterOnly;internal Action Validate;internal Action<Action> Commit;internal string Binding,Token,ScanProof;internal bool ScanClaim;internal Opening Op;internal long Lease;internal Action Peer;internal volatile bool Cancelled,Approving;}
    // The operation fence exists before trust preparation, so a lost open response can
    // be reconciled without a pairing id. Entries are scoped to the admitted browser
    // owner AND generation. Never evict an unexpired fence to make room for a retry.
    private sealed class Opening {
      internal string Owner, Scope, OperationId, PairId;
      internal bool ScanCompleted;
      internal long Until, RetainUntil;
      internal volatile bool Closed;
      internal JObject Request;
      internal Action Validate;
      internal Pending Item;
    }
    private static readonly Dictionary<string,Opening> Openings=new Dictionary<string,Opening>(StringComparer.Ordinal);
    private static Opening opening;
    private static string OpeningKey(string owner,string scope,string operationId) { return owner+"\n"+scope+"\n"+operationId; }
    private static JObject ClosedState(string id=null,string status="closed") {
      return new JObject{["id"]=id??Guid.NewGuid().ToString("N"),["url"]="",["expiresAt"]=0,["status"]=status,["pairingCode"]="",["apis"]=new JArray(),["name"]="",["autoName"]=false};
    }
    private static void ExpireOpenings() {
      var now=Clock.ElapsedMilliseconds;
      if(opening!=null && (opening.Closed || now>=opening.Until)){opening.Closed=true;opening.Validate=null;opening=null;}
      foreach(var record in Openings.Values)if(record.Item?.Cancelled==true){record.Closed=true;record.Item=null;record.Request=null;}
      foreach(var entry in Openings.Where(x=>!ReferenceEquals(x.Value,opening) &&
        (x.Value.Item==null || x.Value.Item.Cancelled) && now>=x.Value.RetainUntil).Select(x=>x.Key).ToArray())Openings.Remove(entry);
    }
    /// <summary>Fences one exact admitted operation, never a device ledger record.</summary>
    internal static JObject ReconcileLink(string owner,string scope,string operationId,Action<Action> commit) {
      if(!Regex.IsMatch(owner??"","^[a-f0-9]{64}$") || string.IsNullOrEmpty(scope) ||
        !Guid.TryParseExact(operationId,"D",out _))throw new InvalidOperationException("API_PAIR_INVALID");
      lock(Gate){
        Expire();ExpireOpenings();
        commit(()=>{
        var key=OpeningKey(owner,scope,operationId);
        if(!Openings.TryGetValue(key,out var intent)) {
          if(Openings.Count>=256)throw new InvalidOperationException("API_PAIR_BUSY");
          intent=new Opening{Owner=owner,Scope=scope,OperationId=operationId};Openings.Add(key,intent);
        }
        intent.Closed=true;intent.Validate=null;intent.Request=null;intent.RetainUntil=Clock.ElapsedMilliseconds+300000;
        if(ReferenceEquals(opening,intent)){intent.Validate=null;opening=null;}
        var item=intent.Item;
        if(item!=null){
          // Complete holds Gate through its ledger commit. Reconcile either cancels
          // before that commit or observes it finished; it never undoes a grant.
          if(ReferenceEquals(pending,item)){Clear(item);pending=null;}
          if(ReferenceEquals(reserved,item)){Clear(item);reserved=null;}
          intent.Item=null;
        }
        });
        return new JObject{["operationId"]=operationId,["closed"]=true};
      }
    }
    private static volatile Pending pending;
    private static volatile Pending reserved;
    private static readonly System.Threading.Timer Sweep=new System.Threading.Timer(_=>SweepUnavailable(),null,1000,1000);
    /// <summary>Revokes closed native owners without depending on browser timers or retaining admission locks.</summary>
    private static void SweepUnavailable() {
      Pending[] items;Opening start;Action validateStart;
      lock(Gate){Expire();ExpireOpenings();start=opening;validateStart=start?.Validate;items=new[]{pending,reserved};}
      if(start!=null){
        var unavailable=start.Closed || Clock.ElapsedMilliseconds>=start.Until;
        if(!unavailable)try{if(validateStart==null)unavailable=true;else validateStart();}catch{unavailable=true;}
        if(unavailable)lock(Gate){if(ReferenceEquals(opening,start)){start.Closed=true;start.Validate=null;opening=null;}}
      }
      foreach(var item in items){
        if(item==null || !item.Inline || !Unavailable(item))continue;
        lock(Gate){
          if(!ReferenceEquals(pending,item) && !ReferenceEquals(reserved,item))continue;
          lock(item.CommitGate)item.Cancelled=true;
          Expire();
        }
      }
    }
    /// <summary>Rejects a pending or reserved grant and retains the broker before taking the ledger gate.</summary>
    internal static void WithIdleCaPairing(Action action) {
      if (!System.Threading.Monitor.TryEnter(Gate)) throw new InvalidOperationException("API_CA_PAIRING_BUSY");
      try {
        ExpireOpenings();
        if (opening != null || pending != null || reserved != null) throw new InvalidOperationException("API_CA_PAIRING_BUSY");
        ApiDeviceGrantLedger.Shared.WithEmptyCaLedger(action);
      } finally { System.Threading.Monitor.Exit(Gate); }
    }

    internal static JObject Begin(JObject request,long expiresAt,Action validate,Action retainedValidate,Action<Action> commit,string owner=null,string authorityScope=null) {
      validate();
      var inline=owner!=null;
      if(inline && !Regex.IsMatch(owner,"^[a-f0-9]{64}$"))throw new InvalidOperationException("API_PAIR_INVALID");
      ValidateSelection(request,inline);
      var link=(string)request["flow"]=="link";
      if(inline && !link)throw new InvalidOperationException("API_PAIR_INVALID");
      var registerOnly=(bool?)request["registerOnly"]==true;
      Opening intent=null;
      if(inline){
        if(string.IsNullOrEmpty(authorityScope))throw new InvalidOperationException("API_PAIR_INVALID");
        var operationId=(string)request["operationId"];
        lock(Gate){
          Expire();ExpireOpenings();
          var key=OpeningKey(owner,authorityScope,operationId);
          if(Openings.TryGetValue(key,out var previous)){
            if(previous.Closed)return ClosedState(previous.Item?.Id);
            if(!JToken.DeepEquals(previous.Request,request))throw new InvalidOperationException("API_PAIR_INVALID");
            if(previous.Item==null)throw new InvalidOperationException("API_PAIR_BUSY");
            if(Unavailable(previous.Item)){
              Clear(previous.Item);previous.Closed=true;Expire();return ClosedState(previous.Item.Id);
            }
            previous.Item.Validate();return State(previous.Item,true);
          }
          if(opening!=null || pending!=null || reserved!=null || Openings.Count>=256)throw new InvalidOperationException("API_PAIR_BUSY");
          var remaining=expiresAt-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
          if(remaining<=0)throw new InvalidOperationException("API_PAIR_EXPIRED");
          var now=Clock.ElapsedMilliseconds;
          intent=new Opening{Owner=owner,Scope=authorityScope,OperationId=operationId,
            Until=now+Math.Min(remaining,90000),RetainUntil=now+300000,Request=(JObject)request.DeepClone(),
            Validate=()=>{validate();retainedValidate();}};
          Openings.Add(key,intent);opening=intent;
        }
      }
      // A create from the authenticated native-owned browser is the explicit
      // one-device, zero-API registration intent. No second modal or ambient start.
      try {
      validate();
      var scan=(bool?)request["scan"]==true;
      var created=Clock.ElapsedMilliseconds;
      var autoName=(bool?)request["autoName"]==true;
      var approved=(JObject)request.DeepClone();approved.Remove("autoName");approved.Remove("flow");approved.Remove("zeroScope");approved.Remove("registerOnly");approved.Remove("scan");
      validate();
      var ttl=300000L; // Retries, scope edits and phone leases never renew this original deadline.
      if(ttl<1000)throw new InvalidOperationException("API_PAIR_EXPIRED");
      uint sample=0;var bytes=new byte[4];
      try {using(var rng=RandomNumberGenerator.Create()){do{rng.GetBytes(bytes);sample=BitConverter.ToUInt32(bytes,0);}while(sample>=4294960000U);}}
      finally {Array.Clear(bytes,0,bytes.Length);}
      string proof=null;
      if(scan){
        var secret=new byte[32];
        try {using(var rng=RandomNumberGenerator.Create())rng.GetBytes(secret);proof=Convert.ToBase64String(secret).TrimEnd('=').Replace('+','-').Replace('/','_');}
        finally {Array.Clear(secret,0,secret.Length);}
      }
      string endpoint = null, fingerprint = null;
      commit(()=>{
        var trust = ConfigurationRuntimeBridge.ReadApiTlsTrust();
        if (trust == null || !(bool)trust["enabled"] || (bool)trust["revoked"]) throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
        fingerprint = (string)trust["fingerprint"];
        var address = System.Net.IPAddress.Parse((string)trust["address"]);
        var uri = new UriBuilder(link?Uri.UriSchemeHttp:Uri.UriSchemeHttps, address.ToString(), NodeServiceSession.ConfigurationHttpPort(), link?"/connect":"/pair").Uri;
        if (uri.Query.Length != 0 || uri.Fragment.Length != 0) throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
        endpoint = uri.AbsoluteUri;
      });
      Action currentAuthority = ()=>{ retainedValidate(); commit(()=>{
        var trust = ConfigurationRuntimeBridge.ReadApiTlsTrust();
        if (trust == null || !(bool)trust["enabled"] || (bool)trust["revoked"] || (string)trust["fingerprint"] != fingerprint ||
          new UriBuilder(link?Uri.UriSchemeHttp:Uri.UriSchemeHttps, (string)trust["address"], NodeServiceSession.ConfigurationHttpPort(), link?"/connect":"/pair").Uri.AbsoluteUri != endpoint)
          throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
      }); };
      var item=new Pending{Id=Guid.NewGuid().ToString("N"),Code=(sample%10000).ToString("D4"),Request=approved,AutoName=autoName,Link=link,Inline=inline,ZeroScope=(bool?)request["zeroScope"]==true,RegisterOnly=registerOnly,Owner=owner,ScanProof=proof,Op=intent,Until=created+ttl,Validate=currentAuthority,Commit=commit};
      item.Url=link?endpoint+"?link="+item.Id:null;
      item.ExpiresAt=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+Math.Max(0,item.Until-Clock.ElapsedMilliseconds);
      JObject inlineState=null;
      lock(Gate){Expire();ExpireOpenings();
        if(inline && (intent.Closed || !ReferenceEquals(opening,intent) || Clock.ElapsedMilliseconds>=intent.Until))return ClosedState();
        if((!inline && opening!=null) || reserved!=null || pending!=null)throw new InvalidOperationException("API_PAIR_BUSY");currentAuthority();commit(()=>{
          if(inline){
            validate();
            if(intent.Closed || !ReferenceEquals(opening,intent) || Clock.ElapsedMilliseconds>=intent.Until)throw new InvalidOperationException("API_PAIR_EXPIRED");
            intent.Item=item;intent.PairId=item.Id;intent.Validate=null;opening=null;
          }
          Clear(pending);pending=item;
        });if(inline)inlineState=State(item,true);}
      try {
        if(inline)return inlineState;
        if(link)ApiDevicePairNative.ShowLink(item.Code,item.Url,fingerprint,(int)ttl,()=>Cancel(item.Id),()=>Unavailable(item));
        else ApiDevicePairNative.Show(item.Code,endpoint,(int)ttl,()=>Cancel(item.Id),()=>Unavailable(item));
      }
      catch {Cancel(item.Id);throw;}
      return new JObject{["pending"]=true,["expiresAt"]=item.ExpiresAt};
      } finally {
        if(intent!=null)lock(Gate){
          if(ReferenceEquals(opening,intent)){intent.Validate=null;opening=null;}
          if(intent.Item==null){intent.Closed=true;intent.Validate=null;intent.Request=null;}
        }
      }
    }
    /// <summary>Validates inline empty scopes and the explicitly opted-in, strictly powerless registration mode.</summary>
    private static void ValidateSelection(JObject request,bool allowEmpty) {
      var addToken=(string)request["action"]=="addToken";
      if(addToken && (!allowEmpty || !Guid.TryParseExact((string)request["deviceId"],"D",out _) || (bool?)request["scan"]!=true ||
        (string)request["flow"]!="link" || (bool?)request["zeroScope"]!=true || request["registerOnly"]!=null ||
        request["autoName"]!=null))throw new InvalidOperationException("API_PAIR_INVALID");
      if(!addToken && (string)request["action"]!="create" || !(request["apis"] is JArray) || string.IsNullOrWhiteSpace((string)request["name"]) ||
        request["autoName"]!=null && request["autoName"].Type!=JTokenType.Boolean ||
        request["flow"]!=null && (request["flow"].Type!=JTokenType.String || (string)request["flow"]!="link"))throw new InvalidOperationException("API_PAIR_INVALID");
      if(request["zeroScope"]!=null && (!allowEmpty || request["zeroScope"].Type!=JTokenType.Boolean || (bool)request["zeroScope"]!=true))throw new InvalidOperationException("API_PAIR_INVALID");
      if(request["registerOnly"]!=null && (!allowEmpty || request["registerOnly"].Type!=JTokenType.Boolean || (bool)request["registerOnly"]!=true || (bool?)request["zeroScope"]!=true || ((JArray)request["apis"]).Count!=0))throw new InvalidOperationException("API_PAIR_INVALID");
      if(request["scan"]!=null && (!allowEmpty || request["scan"].Type!=JTokenType.Boolean || (bool)request["scan"]!=true ||
        !addToken && (bool?)request["registerOnly"]!=true || (bool?)request["zeroScope"]!=true))throw new InvalidOperationException("API_PAIR_INVALID");
      var name=(string)request["name"];var scopes=(JArray)request["apis"];long revision;
      if(name.Length>80 || name.Any(char.IsControl) || !Guid.TryParseExact((string)request["operationId"],"D",out _) ||
        !long.TryParse((string)request["revision"],out revision) || revision<0 || (!allowEmpty && scopes.Count<1) || scopes.Count>100 ||
        scopes.Any(x=>x.Type!=JTokenType.String || !Guid.TryParseExact((string)x,"D",out _)) ||
        scopes.Select(x=>(string)x).Distinct(StringComparer.Ordinal).Count()!=scopes.Count)throw new InvalidOperationException("API_PAIR_INVALID");
    }
    /// <summary>Returns a short code only to its authenticated loopback owner, never the public guide.</summary>
    private static JObject State(Pending item,bool revealScan=false) {
      var result=new JObject{["id"]=item.Id,["url"]=item.Url,["expiresAt"]=item.ExpiresAt,
        ["status"]=ReferenceEquals(reserved,item)?"reserved":item.Approving?"approving":item.CodeVerified?"waiting":"pending",
        ["pairingCode"]=item.Code??"",
        ["apis"]=(string)item.Request["action"]=="addToken"?new JArray():item.Request["apis"].DeepClone(),
        ["name"]=item.Request["name"],["autoName"]=item.AutoName};
      if(revealScan && item.ScanProof!=null)result["scanProof"]=item.ScanProof;
      return result;
    }
    /// <summary>Cancels, leases or edits only the exact inline intent owned by this authenticated browser.</summary>
    internal static JObject ManageLink(string owner,string id,string action,JObject request=null,string authorityScope=null,Action<Action> observe=null) {
      if(!Regex.IsMatch(owner??"","^[a-f0-9]{64}$") || !Regex.IsMatch(id??"","^[a-f0-9]{32}$") ||
        action!="cancel" && action!="lease" && action!="update")throw new InvalidOperationException("API_PAIR_INVALID");
      if(action=="update"){
        ValidateSelection(request,true);
        if(request["scan"]!=null)throw new InvalidOperationException("API_PAIR_INVALID");
      }
      lock(Gate){
        Expire();ExpireOpenings();var item=pending?.Id==id?pending:reserved?.Id==id?reserved:null;
        if(item==null && action=="lease" && authorityScope!=null && observe!=null && Openings.Values.Any(record=>record.ScanCompleted &&
          record.PairId==id && record.Owner==owner && record.Scope==authorityScope)){
          JObject receipt=null;
          observe(()=>{receipt=ClosedState(id,"scanned");});
          return receipt;
        }
        if(item!=null && (!item.Inline || item.Owner!=owner))throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
        if(item!=null){
          // Never convert an existing intent into preapproved registration or add scopes to it.
          if(action=="update" && (item.RegisterOnly!=((bool?)request["registerOnly"]==true) ||
            (string)item.Request["action"]=="addToken"))throw new InvalidOperationException("API_PAIR_INVALID");
          if(action=="cancel"){lock(item.CommitGate)item.Cancelled=true;Expire();}
          else {
            if(Unavailable(item)){Clear(item);Expire();}
            else {
              if(action=="update" && !item.Approving && !ReferenceEquals(reserved,item)){
                item.Request=(JObject)request.DeepClone();item.Request.Remove("autoName");item.Request.Remove("flow");item.Request.Remove("zeroScope");item.Request.Remove("registerOnly");
                item.ZeroScope=(bool?)request["zeroScope"]==true;
                item.AutoName=(bool?)request["autoName"]==true;
              }
              return State(item);
            }
          }
        }
        return new JObject{["id"]=id,["url"]="",["expiresAt"]=0,["status"]="closed",["pairingCode"]="",["apis"]=new JArray(),["name"]="",["autoName"]=false};
      }
    }
    private static void Clear(Pending item){if(item!=null){item.Cancelled=true;item.Code=null;item.Token=null;item.ScanProof=null;item.Request=null;}}
    private static void Expire(){var now=Clock.ElapsedMilliseconds;if(reserved!=null && (reserved.Cancelled||now>=reserved.Until||now>=reserved.Lease)){Clear(reserved);reserved=null;}if(pending!=null && (pending.Cancelled||now>=pending.Until||pending.Binding!=null&&now>=pending.Lease)){Clear(pending);pending=null;}}
    /// <summary>Checks retained authority without retaining admission locks across native UI.</summary>
    private static bool Unavailable(Pending item) {
      try {
        if(item.Cancelled || Clock.ElapsedMilliseconds>=System.Threading.Interlocked.Read(ref item.Until) ||
          item.Binding!=null && Clock.ElapsedMilliseconds>=System.Threading.Interlocked.Read(ref item.Lease))return true;
        item.Validate();item.Peer?.Invoke();return false;
      } catch {return true;}
    }
    /// <summary>Orders native cancellation before any later commit, or waits for an already claimed commit to finish.</summary>
    internal static void Cancel(string id) {
      foreach (var item in new[] { pending, reserved }) {
        if (item?.Id == id) lock (item.CommitGate) item.Cancelled = true;
      }
    }
    internal static void CancelSession(string binding){lock(Gate){if(reserved?.Binding==binding){Clear(reserved);reserved=null;}if(pending?.Binding==binding){Clear(pending);pending=null;}}}
    internal static void Lease(string binding){lock(Gate){Expire();var item=reserved?.Binding==binding?reserved:pending?.Binding==binding?pending:null;if(item!=null){item.Peer();System.Threading.Interlocked.Exchange(ref item.Lease,Math.Min(item.Until,Clock.ElapsedMilliseconds+5000));}}}
    /// <summary>Checks the short code for one public intent before requesting final owner approval.</summary>
    internal static JObject ClaimLink(string linkId,string code,string category,string binding,Action validatePeer,string scanProof=null) {
      if(!Regex.IsMatch(linkId??"","^[a-f0-9]{32}$"))return new JObject{["status"]="denied"};
      return ClaimCode(linkId,code,category,binding,validatePeer,scanProof);
    }
    /// <summary>Bounds all short-code attempts by the original intent, independently of client IP or sessions.</summary>
    private static JObject ClaimCode(string linkId,string code,string category,string binding,Action validatePeer,string scanProof=null) {
      var scan=scanProof!=null;
      if((scan ? linkId==null || code!=null || !Regex.IsMatch(scanProof,"^[A-Za-z0-9_-]{43}$") : !Regex.IsMatch(code??"","^[0-9]{4}$")) || !Regex.IsMatch(binding??"","^[A-Za-z0-9_-]{43}:[A-Za-z0-9_-]{43}$") ||
        !Regex.IsMatch(category??"","^(iphone|ipad|android|windows|macos|linux|unknown)$"))return new JObject{["status"]="denied"};
      Pending item;JObject summary;string verification;
      lock(Gate){
        Expire();item=pending;
        if(item==null || item.Link!=(linkId!=null) || linkId!=null&&item.Id!=linkId || item.Approving || reserved!=null ||
          item.Binding!=null&&item.Binding!=binding)return new JObject{["status"]="denied"};
        // Invalid scan proofs have no side effect, including binding or consuming a
        // manual-code attempt. The generated proof is one-time across both modes.
        var addToken=(string)item.Request["action"]=="addToken";
        if(scan && (!item.RegisterOnly && !addToken || !item.Inline || !item.ZeroScope || item.ScanProof==null || item.CodeVerified ||
          item.ScanProof.Length!=scanProof.Length || !SameScanProof(item.ScanProof,scanProof)))return new JObject{["status"]="denied"};
        try {
          validatePeer();if(Unavailable(item))throw new InvalidOperationException("API_PAIR_CANCELLED");
          var now=Clock.ElapsedMilliseconds;
          item.Binding=binding;item.Peer=validatePeer;item.Lease=Math.Min(item.Until,now+5000);
          if(scan){
            item.ScanClaim=true;item.ScanProof=null;item.Code=null;item.CodeVerified=true;
          } else if(!item.CodeVerified){
            if(now<item.NextAttempt)return RetryCode(item,now);
            while(Attempts.Count>0 && now-Attempts.Peek()>=60000)Attempts.Dequeue();
            if(Attempts.Count>=10){Clear(item);pending=null;return new JObject{["status"]="denied"};}
            Attempts.Enqueue(now);item.NextAttempt=now+2000;
            var difference=0;for(var i=0;i<4;i++)difference|=item.Code[i]^code[i];
            if(difference!=0){
              if(++item.Failures>=3){Clear(item);pending=null;return new JObject{["status"]="denied"};}
              return RetryCode(item,now);
            }
            item.Code=null;item.ScanProof=null;item.CodeVerified=true;
          }
          if(item.Inline && !item.ZeroScope && ((JArray)item.Request["apis"]).Count==0)return new JObject{["status"]="waiting"};
          if(item.RegisterOnly && (!item.Inline || !item.ZeroScope || ((JArray)item.Request["apis"]).Count!=0))throw new InvalidOperationException("API_PAIR_INVALID");
          item.Approving=true;
          ApplyCategory(item,category);summary=(JObject)item.Request.DeepClone();
          verification=null;
          if(linkId!=null)using(var sha=SHA256.Create()) {
            var digest=sha.ComputeHash(Encoding.UTF8.GetBytes("FastGoTo.Link.v1\n"+linkId+"\n"+binding));
            verification=BitConverter.ToString(digest,0,6).Replace("-","");
            verification=verification.Substring(0,4)+"-"+verification.Substring(4,4)+"-"+verification.Substring(8,4);
          }
        } catch {Clear(item);pending=null;return new JObject{["status"]="denied"};}
      }
      var accepted=false;
      try {
        accepted=item.RegisterOnly
          ? item.Inline && item.ZeroScope && ((JArray)summary["apis"]).Count==0 && !Unavailable(item)
          : ApiDeviceAuthorizationNative.ConfirmLink(summary,verification,()=>Unavailable(item));
        lock(Gate){
          Expire();
          lock(item.CommitGate){
            if(!accepted || !ReferenceEquals(pending,item) || item.Binding!=binding || Unavailable(item))return new JObject{["status"]="denied"};
            validatePeer();item.Validate();return Reserve(item,category,binding,validatePeer);
          }
        }
      } finally {
        var rejected=false;
        lock(Gate){if(!ReferenceEquals(reserved,item)){if(ReferenceEquals(pending,item))pending=null;Clear(item);rejected=true;}}
        if(rejected && !item.Inline)ApiDevicePairNative.Rejected(item.Id);
      }
    }
    private static bool SameScanProof(string expected,string supplied) {
      var difference=0;
      for(var i=0;i<expected.Length;i++)difference|=expected[i]^supplied[i];
      return difference==0;
    }
    /// <summary>Reports only remaining attempts and bounded delay, never any code material.</summary>
    private static JObject RetryCode(Pending item,long now) {
      return new JObject{["status"]="retry",["retryAfterMs"]=(int)Math.Max(1,Math.Min(2000,item.NextAttempt-now)),["attemptsRemaining"]=3-item.Failures};
    }
    /// <summary>Retains custom names and derives automatic names only from the advisory whitelist.</summary>
    private static void ApplyCategory(Pending item,string category) {
      if(item.AutoName)item.Request["name"]=category=="iphone"?"iPhone":category=="ipad"?"iPad":category=="android"?"Android":category=="windows"?"Windows":category=="macos"?"macOS":category=="linux"?"Linux":"Device";
      item.Request["category"]=category;
    }
    /// <summary>Prepares a bearer for an exact live binding without creating a durable grant.</summary>
    private static JObject Reserve(Pending item,string category,string binding,Action validatePeer) {
      var bytes=new byte[32];
      try {using(var rng=RandomNumberGenerator.Create())rng.GetBytes(bytes);item.Token=Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');}
      finally {Array.Clear(bytes,0,bytes.Length);}
      ApplyCategory(item,category);item.Binding=binding;item.Peer=validatePeer;item.Lease=Math.Min(item.Until,Clock.ElapsedMilliseconds+5000);
      reserved=item;pending=null;if(!item.Inline)ApiDevicePairNative.Reserved();return new JObject{["status"]="ok",["token"]=item.Token};
    }
    internal static JObject Redeem(string code,string category,string binding,Action validatePeer) {
      return ClaimCode(null,code,category,binding,validatePeer);
    }
    internal static JObject Complete(string binding,Action validatePeer,Action<Action> commitPeer) {
      lock(Gate){
        Expire();var item=reserved;
        if(item==null || item.Binding!=binding)return new JObject{["status"]="denied"};
        var committed=false;var attempted=false;
        Action validate=()=>{validatePeer();item.Peer();item.Validate();if(item.RegisterOnly && (!item.Inline || !item.ZeroScope || ((JArray)item.Request["apis"]).Count!=0))throw new InvalidOperationException("API_PAIR_INVALID");if(item.Cancelled||Clock.ElapsedMilliseconds>=item.Until||Clock.ElapsedMilliseconds>=item.Lease||(!item.ZeroScope && ((JArray)item.Request["apis"]).Count==0))throw new InvalidOperationException("API_PAIR_EXPIRED");};
        try {
          validate();
          var request=item.Request;
          if((string)request["action"]=="addToken")request=new JObject {
            ["action"]="addToken",["id"]=request["deviceId"].DeepClone(),["revision"]=request["revision"].DeepClone(),
            ["operationId"]=request["operationId"].DeepClone()
          };
          var result=ApiDeviceGrantLedger.Shared.Change(request,_=>true,(_,secret)=>{},validate,
            action=>commitPeer(()=>item.Commit(()=>{lock(item.CommitGate){validate();attempted=true;action();committed=true;}})),item.Token,allowEmptyPairing:item.ZeroScope);
          if(!committed || !(bool)result["committed"] || (bool?)result["replayed"]==true)throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
          if((item.ScanClaim || (string)request["action"]=="addToken") && item.Op!=null){
            // Retain only a terminal signal for the same local owner. The
            // registration deadline and all proof material remain expired.
            item.Op.ScanCompleted=true;
            item.Op.RetainUntil=Math.Max(item.Op.RetainUntil,Clock.ElapsedMilliseconds+30000);
          }
          return new JObject{["status"]="ok"};
        } catch {return new JObject{["status"]=attempted?"unknown":"denied"};}
        finally {reserved=null;Clear(item);if(!item.Inline)ApiDevicePairNative.Finish(committed);}
      }
    }
  }
}
