using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace fast {
  /// <summary>A Host-discovered transport endpoint, never constructed from a web request.</summary>
  internal sealed class DeviceLink {
    internal readonly string Kind, Identity, Key;
    internal readonly int Priority;
    internal readonly Func<CancellationToken, IDeviceChannel> Open;

    /// <summary>Captures only the validated platform endpoint and optional preflight identity.</summary>
    internal DeviceLink(string kind, int priority, string endpoint, string identity, Func<CancellationToken, IDeviceChannel> open) {
      Kind = kind;
      Priority = priority;
      Key = kind + ":" + endpoint;
      Identity = identity;
      Open = open;
    }
  }

  /// <summary>Discovers signed local Wi-Fi endpoints and product-specific USB interfaces.</summary>
  internal static class DeviceLinks {
    private const int Port = 38947;

    /// <summary>Enumerates only dedicated ESP32 CDC descriptors carrying the product serial and fingerprint.</summary>
    internal static void Usb(Action<DeviceLink> found, CancellationToken cancellation) {
      var options = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(2), Rewindable = false };
      using var search = new ManagementObjectSearcher("root\\CIMV2",
        @"SELECT DeviceID,Caption FROM Win32_PnPEntity WHERE PNPClass='Ports' AND DeviceID LIKE 'USB\\VID_303A%'", options);
      using var devices = search.Get();
      int seen = 0;
      foreach (ManagementBaseObject device in devices) {
        using (device) {
          cancellation.ThrowIfCancellationRequested();
          if (++seen > 64) break;
          var id = Regex.Match(device["DeviceID"] as string ?? "",
            @"\AUSB\\VID_303A&PID_[0-9A-F]{4}\\FGT-([0-9A-F]{24})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
          var port = Regex.Match(device["Caption"] as string ?? "", @"\((COM[1-9][0-9]{0,3})\)\z");
          if (!id.Success || !port.Success) continue;
          string name = port.Groups[1].Value;
          found(new DeviceLink("USB", 0, name, "FGT-" + id.Groups[1].Value.ToLowerInvariant(), _ => new SerialChannel(name)));
        }
      }
    }

    /// <summary>Limits broadcasts to private IPv4 LANs with an actual broadcast range.</summary>
    private static bool Local(byte[] address) {
      return address.Length == 4 && (address[0] == 10 || address[0] == 172 && address[1] >= 16 && address[1] <= 31 ||
        address[0] == 192 && address[1] == 168);
    }

    /// <summary>Opens only solicited, local, signature-checked replies on the fixed product port.</summary>
    internal static void Wifi(Action<DeviceLink> found, CancellationToken cancellation) {
      int scanned = 0;
      foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
        if (adapter.OperationalStatus != OperationalStatus.Up ||
            (adapter.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 && adapter.NetworkInterfaceType != NetworkInterfaceType.Ethernet))
          continue;
        foreach (var local in adapter.GetIPProperties().UnicastAddresses) {
          cancellation.ThrowIfCancellationRequested();
          var own = local.Address.GetAddressBytes();
          if (!Local(own) || local.IPv4Mask == null) continue;
          var mask = local.IPv4Mask.GetAddressBytes();
          if (mask.Length != 4 || mask[3] >= 254) continue;
          if (++scanned > 6) return;
          try {
            var broadcast = own.Zip(mask, (b, m) => (byte)(b | (255 - m))).ToArray();
            using var udp = new UdpClient(new IPEndPoint(local.Address, 0)) { EnableBroadcast = true };
            udp.Client.ReceiveTimeout = 200;
            var nonce = DeviceProtocol.Nonce();
            var probe = DeviceProtocol.Discover(nonce);
            udp.Send(probe, probe.Length, new IPEndPoint(new IPAddress(broadcast), Port));
            var wait = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 48 && wait.ElapsedMilliseconds < 320; i++) {
              cancellation.ThrowIfCancellationRequested();
              var sender = new IPEndPoint(IPAddress.Any, 0);
              var reply = udp.Receive(ref sender);
              var peer = sender.Address.GetAddressBytes();
              if (sender.Port != Port || !Local(peer) || peer.SequenceEqual(own) || peer.SequenceEqual(broadcast) ||
                  !peer.Zip(mask, (b, m) => (byte)(b | (255 - m))).SequenceEqual(broadcast)) continue;
              try {
                var address = sender.Address.ToString();
                var (id, transport) = DeviceProtocol.VerifyAdvertisement(reply, nonce, address);
                var endpoint = address + ":" + Port.ToString(CultureInfo.InvariantCulture) + "/items/v1";
                if (transport == "ws")
                  found(new DeviceLink("Wi-Fi", 1, "ws:" + address, id,
                    token => new SocketChannel(new Uri("ws://" + endpoint), token)));
                else if (transport == "mqtt")
                  found(new DeviceLink("Wi-Fi", 2, "mqtt:" + address, id,
                    token => new DeviceMqtt(IPAddress.Parse(address), id, token)));
                else
                  found(new DeviceLink("Wi-Fi", 3, "http:" + address, id,
                    _ => new HttpChannel(new Uri("http://" + endpoint))));
              } catch (Exception error) when (!(error is OperationCanceledException)) {
                // Unsolicited or malformed advertisements carry no authority.
              }
            }
          } catch (SocketException) { /* No more replies on this adapter. */ }
        }
      }
    }

    /// <summary>Simplex JSON lines over the same duplex COM handle for a full challenge and reply.</summary>
    private sealed class SerialChannel : IDeviceChannel {
      private readonly SerialPort port;

      /// <summary>Do not toggle an attached controller's reset or boot lines.</summary>
      internal SerialChannel(string name) {
        port = new SerialPort(name, 115200, Parity.None, 8, StopBits.One) {
          ReadTimeout = 700, WriteTimeout = 500, DtrEnable = false, RtsEnable = false
        };
        try { port.Open(); }
        catch { port.Dispose(); throw; }
      }

      /// <summary>Read exactly one bounded newline-delimited frame without discarding unknown boot output.</summary>
      public byte[] Exchange(byte[] request, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        var frame = new byte[request.Length + 1];
        Buffer.BlockCopy(request, 0, frame, 0, request.Length);
        frame[request.Length] = 10;
        port.Write(frame, 0, frame.Length);
        using var reply = new MemoryStream();
        while (reply.Length <= DeviceProtocol.MaxFrame) {
          cancellation.ThrowIfCancellationRequested();
          int b = port.ReadByte();
          if (b == 10) return reply.ToArray();
          if (b < 0) throw new EndOfStreamException();
          reply.WriteByte((byte)b);
        }
        throw new InvalidDataException();
      }

      /// <summary>Release the port once the transaction ends.</summary>
      public void Dispose() {
        port.Dispose();
      }
    }

    /// <summary>Fixed-path JSON POST fallback. No redirects, authentication negotiation, cookies, or proxy.</summary>
    private sealed class HttpChannel : IDeviceChannel {
      private readonly HttpClient client;

      /// <summary>Connect only to the verified peer. Exclude all default ambient credentials.</summary>
      internal HttpChannel(Uri address) {
        client = new HttpClient(new HttpClientHandler {
          AllowAutoRedirect = false, UseProxy = false, UseCookies = false, UseDefaultCredentials = false,
          MaxResponseHeadersLength = 8
        }) { BaseAddress = address, MaxResponseContentBufferSize = DeviceProtocol.MaxFrame };
      }

      /// <summary>Send exactly one fixed-size request and require a complete signed response.</summary>
      public byte[] Exchange(byte[] request, CancellationToken cancellation) {
        using var content = new ByteArrayContent(request);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = client.PostAsync(client.BaseAddress, content, cancellation).GetAwaiter().GetResult();
        if (response.StatusCode != HttpStatusCode.OK) throw new IOException();
        return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
      }

      /// <summary>Release this transaction's HTTP handler.</summary>
      public void Dispose() {
        client.Dispose();
      }
    }

    /// <summary>Short-lived LAN WebSocket without user credentials or an application-supplied URL.</summary>
    private sealed class SocketChannel : IDeviceChannel {
      private readonly ClientWebSocket socket = new ClientWebSocket();

      /// <summary>Connect directly to the validated local address before admitting the identity handshake.</summary>
      internal SocketChannel(Uri address, CancellationToken cancellation) {
        socket.Options.Proxy = null;
        socket.Options.UseDefaultCredentials = false;
        try { socket.ConnectAsync(address, cancellation).GetAwaiter().GetResult(); }
        catch { socket.Dispose(); throw; }
      }

      /// <summary>Accept only a bounded, complete text message, including when fragmented.</summary>
      public byte[] Exchange(byte[] request, CancellationToken cancellation) {
        socket.SendAsync(new ArraySegment<byte>(request), WebSocketMessageType.Text, true, cancellation).GetAwaiter().GetResult();
        var data = new byte[DeviceProtocol.MaxFrame];
        int used = 0;
        for (int fragment = 0; fragment < 16 && used < data.Length; fragment++) {
          var reply = socket.ReceiveAsync(new ArraySegment<byte>(data, used, data.Length - used), cancellation).GetAwaiter().GetResult();
          if (reply.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
          used += reply.Count;
          if (reply.EndOfMessage) return data.Take(used).ToArray();
        }
        throw new InvalidDataException();
      }

      /// <summary>Never leave a transaction available for accidental reuse.</summary>
      public void Dispose() {
        socket.Dispose();
      }
    }
  }
}
