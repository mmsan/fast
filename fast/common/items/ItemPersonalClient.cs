using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>A single desktop window owns this opt-in, memory-only personal backup session.</summary>
  internal sealed class ItemPersonalClient : IDisposable {
    private const string Origin = "https://hq2j8poekf.execute-api.cn-north-1.amazonaws.com.cn/prod";
    private const int BlobLimit = 4 * 1024 * 1024;
    private const int JsonLimit = 6 * 1024 * 1024;
    private const string Mime = "application/octet-stream";
    private const string Id = "[0-9a-f]{32}";
    private const string Hash = "[0-9a-f]{64}";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly HttpClient http = new HttpClient(new HttpClientHandler {
      AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
      AutomaticDecompression = DecompressionMethods.None
    });
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private readonly Stopwatch clock = new Stopwatch();
    private string ticket, secret, user, token;

    internal static bool Configured => Regex.IsMatch(Origin, @"\Ahttps://[a-z0-9.-]+(?:/[a-zA-Z0-9_-]+)*\z")
      && Uri.TryCreate(Origin, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns;
    internal string Account => user?.Substring(56);
    internal bool Connected => token != null && clock.Elapsed < TimeSpan.FromHours(1);
    internal int Remaining => Math.Max(0, 120 - (int)clock.Elapsed.TotalSeconds);

    /// <summary>Only the current immutable backup can be selected for a desktop transfer.</summary>
    internal sealed class Backup {
      internal string Key, Digest;
      internal int Bytes, Items, Boxes;
      internal DateTime Time;
    }

    /// <summary>Reject malformed fields instead of accepting JSON token coercions.</summary>
    private static string Text(JToken value, string expression) {
      if (value?.Type != JTokenType.String || !Regex.IsMatch((string)value, @"\A" + expression + @"\z"))
        throw new InvalidDataException();
      return (string)value;
    }

    /// <summary>Bound exact integer manifest fields before converting to native types.</summary>
    private static long Number(JToken value, long min, long max) {
      if (value?.Type != JTokenType.Integer || !long.TryParse(value.ToString(), out var n) || n < min || n > max)
        throw new InvalidDataException();
      return n;
    }

    /// <summary>Decode one bounded JSON object without converting item names to timestamps.</summary>
    private static JObject Decode(byte[] bytes) {
      using var reader = new JsonTextReader(new StringReader(Utf8.GetString(bytes))) {
        DateParseHandling = DateParseHandling.None, MaxDepth = 14
      };
      var result = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
      if (reader.Read()) throw new InvalidDataException();
      return result;
    }

    /// <summary>Bound streams independently of an optional Content-Length, including decompressed data.</summary>
    private static async Task<byte[]> ReadAsync(Stream input, int limit, CancellationToken cancellation) {
      using var output = new MemoryStream();
      var buffer = new byte[32768];
      int n;
      while ((n = await input.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) > 0) {
        if (output.Length + n > limit) throw new InvalidOperationException("TOO_LARGE");
        output.Write(buffer, 0, n);
      }
      return output.ToArray();
    }

    /// <summary>Disable redirects and limit response bodies, deadlines and error disclosure for every request.</summary>
    private async Task<byte[]> SendAsync(HttpRequestMessage request, int limit, int seconds) {
      if (!Configured) throw new InvalidOperationException("DISABLED");
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
      timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
      using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
      if (response.StatusCode != HttpStatusCode.OK) {
        switch ((int)response.StatusCode) {
          case 401: throw new InvalidOperationException("EXPIRED");
          case 409: throw new InvalidOperationException("STALE_REVISION");
          case 413: throw new InvalidOperationException("TOO_LARGE");
          case 429: throw new InvalidOperationException("RATE_LIMIT");
          default: throw new InvalidOperationException("UNAVAILABLE");
        }
      }
      if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
      using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
      using var cancelRead = timeout.Token.Register(stream.Dispose);
      return await ReadAsync(stream, limit, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>Bearer credentials are attached only to personal service calls, never to S3.</summary>
    private async Task<JObject> PostAsync(string operation, object body, bool authenticated = true) {
      if (!Configured) throw new InvalidOperationException("DISABLED");
      using var request = new HttpRequestMessage(HttpMethod.Post, Origin + "/v1/personal/" + operation);
      if (authenticated) {
        if (!Connected) throw new InvalidOperationException("EXPIRED");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
      }
      request.Content = new StringContent(JsonConvert.SerializeObject(body), Utf8, "application/json");
      return Decode(await SendAsync(request, 32768, 15).ConfigureAwait(false));
    }

    /// <summary>Send only the random public ticket to the QR renderer and clipboard.</summary>
    internal async Task<string> StartAsync() {
      clock.Restart();
      var value = await PostAsync("pair-start", new { }, false).ConfigureAwait(false);
      secret = Text(value["secret"], Hash);
      return ticket = Text(value["ticket"], Id);
    }

    /// <summary>Exchange a single approved challenge for this window's short-lived session.</summary>
    internal async Task<bool> PollAsync() {
      if (ticket == null || secret == null || Remaining == 0) throw new InvalidOperationException("EXPIRED");
      var value = await PostAsync("pair-poll", new { ticket, secret }, false).ConfigureAwait(false);
      if (Remaining == 0) throw new InvalidOperationException("EXPIRED");
      if (value["pending"]?.Type == JTokenType.Boolean && (bool)value["pending"]) return false;
      user = Text(value["user"], Hash);
      token = Text(value["token"], "[a-zA-Z0-9_-]{43}");
      ticket = secret = null;
      clock.Restart();
      return true;
    }

    /// <summary>Validate newest-first metadata before showing counts or accepting a base revision.</summary>
    private static Backup Latest(JObject response) {
      if (!(response["backups"] is JArray list) || list.Count > 7) throw new InvalidDataException();
      Backup head = null;
      long previous = long.MaxValue;
      foreach (var row in list) {
        var stamp = Number(row["time"], 1, previous - 1);
        var backup = new Backup {
          Key = Text(row["id"], Id), Digest = Text(row["sha256"], Hash),
          Bytes = (int)Number(row["bytes"], 1, BlobLimit), Items = (int)Number(row["items"], 0, 1000000),
          Boxes = (int)Number(row["boxes"], 0, 256), Time = DateTimeOffset.FromUnixTimeMilliseconds(stamp).LocalDateTime
        };
        head = head ?? backup;
        previous = stamp;
      }
      return head;
    }

    /// <summary>Obtain a fresh server revision without reusing a stale pairing response.</summary>
    internal async Task<Backup> ListAsync() {
      return Latest(await PostAsync("list", new { }).ConfigureAwait(false));
    }

    /// <summary>Limit presigned transfers to the server-issued immutable object of this WeChat account.</summary>
    private Uri ObjectUri(JToken value, string key) {
      var url = Text(value, @"https://[a-z0-9-]+\.s3\.cn-north-1\.amazonaws\.com\.cn/snapshots/" +
        user + "/" + key + @"\.gz\?[^\s#\\]+");
      return new Uri(url, UriKind.Absolute);
    }

    /// <summary>Compare the compressed bytes against their server-published SHA-256 digest.</summary>
    private static string Hex(byte[] digest) {
      return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Check the frozen desktop revision immediately before each external write.</summary>
    private static void CheckDesktop(string revision) {
      if (ItemInventory.PersonalRevision() != revision) throw new InvalidOperationException("STALE_REVISION");
    }

    /// <summary>Upload a complete snapshot. Publish once with the confirmed cloud head as its base.</summary>
    internal async Task<Backup> PublishAsync(JObject inventory, string revision, Backup head) {
      var bytes = Utf8.GetBytes(new JObject {
        ["version"] = 1, ["user"] = user, ["inventory"] = inventory
      }.ToString(Formatting.None));
      if (bytes.Length > JsonLimit) throw new InvalidOperationException("TOO_LARGE");
      using var compressed = new MemoryStream();
      using (var gzip = new GZipStream(compressed, CompressionMode.Compress, true)) gzip.Write(bytes, 0, bytes.Length);
      var blob = compressed.ToArray();
      if (blob.Length > BlobLimit) throw new InvalidOperationException("TOO_LARGE");
      using var sha = SHA256.Create();
      var digest = sha.ComputeHash(blob);
      var hash = Hex(digest);
      var checksum = Convert.ToBase64String(digest);
      var items = ((JArray)inventory["items"]).Count;
      var boxes = ((JArray)inventory["devices"]).Count;
      CheckDesktop(revision);
      var plan = await PostAsync("prepare", new {
        @base = head?.Key ?? "", bytes = blob.Length, sha256 = hash, items, boxes
      }).ConfigureAwait(false);
      var key = Text(plan["id"], Id);
      var headers = plan["headers"] as JObject;
      if (headers?.Count != 3 || (string)headers["Content-Type"] != Mime ||
          (string)headers["If-None-Match"] != "*" || (string)headers["x-amz-checksum-sha256"] != checksum)
        throw new InvalidDataException();
      using var put = new HttpRequestMessage(HttpMethod.Put, ObjectUri(plan["url"], key));
      put.Content = new ByteArrayContent(blob);
      put.Content.Headers.ContentType = new MediaTypeHeaderValue(Mime);
      put.Content.Headers.ContentLength = blob.Length;
      put.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
      put.Headers.Add("x-amz-checksum-sha256", checksum);
      CheckDesktop(revision);
      await SendAsync(put, 4096, 45).ConfigureAwait(false);
      CheckDesktop(revision);
      var saved = Latest(await PostAsync("commit", new { id = key }).ConfigureAwait(false));
      if (saved?.Key != key || saved.Digest != hash || saved.Items != items || saved.Boxes != boxes || saved.Bytes != blob.Length)
        throw new InvalidDataException();
      return saved;
    }

    /// <summary>Read the confirmed cloud version, validate it offline and recheck the cloud head before desktop import.</summary>
    internal async Task<JObject> FetchAsync(Backup head) {
      var plan = await PostAsync("restore", new { id = head.Key }).ConfigureAwait(false);
      using var get = new HttpRequestMessage(HttpMethod.Get, ObjectUri(plan["url"], head.Key));
      var blob = await SendAsync(get, head.Bytes, 45).ConfigureAwait(false);
      using var sha = SHA256.Create();
      if (blob.Length != head.Bytes || Hex(sha.ComputeHash(blob)) != head.Digest) throw new InvalidDataException();
      using var gzip = new GZipStream(new MemoryStream(blob), CompressionMode.Decompress);
      var body = Decode(await ReadAsync(gzip, JsonLimit, lifetime.Token).ConfigureAwait(false));
      if (Number(body["version"], 1, 1) != 1 || Text(body["user"], Hash) != user ||
          !(body["inventory"] is JObject data) || (data["items"] as JArray)?.Count != head.Items ||
          (data["devices"] as JArray)?.Count != head.Boxes) throw new InvalidDataException();
      var fresh = await ListAsync().ConfigureAwait(false);
      if (fresh?.Key != head.Key || fresh.Digest != head.Digest) throw new InvalidOperationException("STALE_REVISION");
      return data;
    }

    /// <summary>Cancel in-flight transfers and discard access when the desktop window closes.</summary>
    public void Dispose() {
      lifetime.Cancel();
      http.Dispose();
      lifetime.Dispose();
      user = ticket = secret = token = null;
    }
  }
}
