using System;
using System.IO;
using Grpc.Core;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
namespace fast {
  internal static partial class NodeServiceSession {
    private static readonly SemaphoreSlim PairApprovals=new SemaphoreSlim(1,1);
    private sealed class PairApprovalCancellation {
      internal volatile bool Cancelled;
    }
    // Captures admitted process identity, not a completed RPC cancellation token.
    internal static Action<Action> CapturePairAuthority(ServerCallContext context,string credential) {
      Session captured;
      using(AcquireConfigurationSession(context,credential)){captured=active;}
      return action=>{lock(Sync){if(!ReferenceEquals(active,captured)||!IsAlive(captured.Identity))throw new InvalidDataException("API_PAIR_SESSION_EXPIRED");action();}};
    }
    /// <summary>Validates the exact bounded pairing frame before scheduling any approval work.</summary>
    private static long ValidateApiPairRequest(Session session,JObject request) {
      var kind=(string)request["type"];var redeem=kind=="apiPairRedeem";var link=kind=="apiPairLinkRequest";var complete=kind=="apiPairCommit";
      var scan=link && request.Property("scanProof")!=null;
      var fields=redeem?new[]{"version","type","id","sessionId","challenge","code","category"}:link?
        new[]{"version","type","id","sessionId","challenge","linkId",scan?"scanProof":"code","category"}:new[]{"version","type","id","sessionId","challenge"};
      if((!redeem&&!link&&!complete&&kind!="apiPairLease"&&kind!="apiPairCancel") || request.Count!=fields.Length ||
        System.Linq.Enumerable.Any(request.Properties(),p=>!System.Linq.Enumerable.Contains(fields,p.Name)) ||
        request["version"]?.Type!=JTokenType.Integer || (int?)request["version"]!=1 || request["id"]?.Type!=JTokenType.Integer || (long)request["id"]<=0 || (long)request["id"]>1000000000 ||
        request["sessionId"]?.Type!=JTokenType.String || !Regex.IsMatch((string)request["sessionId"],"^[A-Za-z0-9_-]{43}$") ||
        request["challenge"]?.Type!=JTokenType.String || !Regex.IsMatch((string)request["challenge"],"^[A-Za-z0-9_-]{43}$") ||
        ((redeem||link) && !scan && (request["code"]?.Type!=JTokenType.String || !Regex.IsMatch((string)request["code"],"^[0-9]{4}$"))) ||
        (scan && (request["scanProof"]?.Type!=JTokenType.String || !Regex.IsMatch((string)request["scanProof"],"^[A-Za-z0-9_-]{43}$"))) ||
        (link && (request["linkId"]?.Type!=JTokenType.String || !Regex.IsMatch((string)request["linkId"],"^[a-f0-9]{32}$"))) ||
        ((redeem||link) && (request["category"]?.Type!=JTokenType.String || !Regex.IsMatch((string)request["category"],"^(iphone|ipad|android|windows|macos|linux|unknown)$"))))throw new InvalidDataException("API_PAIR_REQUEST_INVALID");
      lock(Sync){
        if(!ReferenceEquals(active,session)||session.Protocol<5||!IsAlive(session.Identity)||apiTlsIssuer==null)throw new InvalidDataException("API_PAIR_SESSION_EXPIRED");
        if(redeem||link||complete){if((long)request["id"]<=session.PairRequest)throw new InvalidDataException("API_PAIR_REQUEST_INVALID");session.PairRequest=(long)request["id"];}
        return apiTlsEpoch;
      }
    }
    /// <summary>Keeps the pipe reader free for lease, cancellation and disconnect while a bounded native approval waits.</summary>
    private static async Task DispatchApiPairLink(Session session,JObject request) {
      var epoch=ValidateApiPairRequest(session,request);
      var binding=(string)request["sessionId"]+":"+(string)request["challenge"];
      var started=false;
      lock(Sync){
        if(session.PairApprovalBinding==null && PairApprovals.Wait(0)){
          var cancellation=new PairApprovalCancellation();
          session.PairApprovalBinding=binding;session.PairCancellation=cancellation;started=true;
          session.PairApproval=Task.Run(async()=>{
            try {await SendApiPairResult(session,request,epoch,cancellation).ConfigureAwait(false);}
            catch(Exception error){
              ApiDevicePairBroker.CancelSession(binding);
              RecordFailure("API pair approval",error);
              try {session.Pipe.Dispose();}catch(Exception closeError){RecordFailure("API pair disconnect",closeError);}
            } finally {
              lock(Sync){session.PairApprovalBinding=null;session.PairApproval=null;session.PairCancellation=null;}
              PairApprovals.Release();
            }
          });
        }
      }
      if(!started){request.Remove("scanProof");await WriteSessionFrame(session,new JObject{["version"]=1,["type"]="apiPairResult",["id"]=request["id"],
        ["sessionId"]=request["sessionId"],["challenge"]=request["challenge"],["status"]="denied"}).ConfigureAwait(false);}
    }
    /// <summary>Replies only against the captured TLS epoch and admitted Node session.</summary>
    private static async Task SendApiPairResult(Session session,JObject request,long? capturedEpoch=null,PairApprovalCancellation cancellation=null) {
      var kind=(string)request["type"];var redeem=kind=="apiPairRedeem";var link=kind=="apiPairLinkRequest";
      var epoch=capturedEpoch??ValidateApiPairRequest(session,request);
      var binding=(string)request["sessionId"]+":"+(string)request["challenge"];
      Action validate=()=>{lock(Sync){if(!ReferenceEquals(active,session)||!IsAlive(session.Identity)||epoch!=apiTlsEpoch||apiTlsIssuer==null)throw new InvalidDataException("API_PAIR_SESSION_EXPIRED");}};
      Action validateApproval=()=>{validate();if(cancellation==null||cancellation.Cancelled)throw new InvalidDataException("API_PAIR_CANCELLED");};
      if(kind=="apiPairCancel"){
        lock(Sync){if(session.PairApprovalBinding==binding && session.PairCancellation!=null)session.PairCancellation.Cancelled=true;}
        ApiDevicePairBroker.CancelSession(binding);return;
      }
      if(kind=="apiPairLease"){ApiDevicePairBroker.Lease(binding);return;}
      JObject result=null;
      try {
        result=link?ApiDevicePairBroker.ClaimLink((string)request["linkId"],(string)request["code"],(string)request["category"],binding,validateApproval,(string)request["scanProof"]):
          redeem?ApiDevicePairBroker.Redeem((string)request["code"],(string)request["category"],binding,validateApproval):
          ApiDevicePairBroker.Complete(binding,validate,action=>{lock(Sync){validate();action();}});
        validate();result["version"]=1;result["type"]=redeem||link?"apiPairResult":"apiPairCommitted";result["id"]=request["id"];
        result["sessionId"]=request["sessionId"];result["challenge"]=request["challenge"];
        await WriteSessionFrame(session,result).ConfigureAwait(false);
      } catch {ApiDevicePairBroker.CancelSession(binding);throw;}
      finally {request.Remove("code");request.Remove("scanProof");result?.Remove("token");}
    }
  }
}
